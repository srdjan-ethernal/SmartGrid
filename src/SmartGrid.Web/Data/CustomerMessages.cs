using System.Globalization;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum MessageChannel { Sms, Email }
public enum MessageKind { Outage, Restored, Planned }

/// <param name="Held">Made in a simulation or a trial: it is kept, but never sent to a real customer.</param>
public enum MessageStatus { Waiting, Sent, Failed, Held }

/// <summary>A customer who asked to be told about outages at the place of a metering point.</summary>
public sealed class SubscriberRow
{
    public int Id { get; set; }
    /// <summary>The metering point, empty when the customer gave only the station.</summary>
    public string MeteringPoint { get; set; } = "";
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public MessageChannel Channel { get; set; }
    /// <summary>A phone number in the form +381..., or an e-mail address.</summary>
    public string Address { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>A message to a customer. Each one is made once, see <see cref="Key"/>.</summary>
public sealed class CustomerMessageRow
{
    public long Id { get; set; }
    public string Scope { get; set; } = "";
    public int SubscriberId { get; set; }
    /// <summary>What it is about, so that the same message is never made twice: o:outage:kind:subscriber or p:order:subscriber.</summary>
    public string Key { get; set; } = "";
    public MessageKind Kind { get; set; }
    public int? OutageId { get; set; }
    public int? OrderId { get; set; }
    public MessageChannel Channel { get; set; }
    public string Address { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Grid time.</summary>
    public DateTime CreatedAt { get; set; }
    public MessageStatus Status { get; set; }
    public DateTime? SentAt { get; set; }
    public int Attempts { get; set; }
    public string Error { get; set; } = "";
}

/// <summary>Where messages are handed over for sending. Without an address nothing is sent and they wait.</summary>
/// <param name="Url">Receives a POST with JSON {id, kanal, za, tekst}; any answer 2xx means it took the message.</param>
public sealed record MessagingOptions(string Url, string Key, bool Watch)
{
    public const int MaxAttempts = 5;

    public bool Configured => Url.Length > 0;

    public static MessagingOptions Read(IConfiguration configuration) => new(
        configuration["CustomerMessaging:Url"]?.Trim() ?? "", configuration["CustomerMessaging:Key"] ?? "", configuration["CustomerMessaging:Watch"] != "Off");
}

/// <summary>Hands one message to the service that sends SMS and e-mail.</summary>
public interface IMessageGateway
{
    /// <returns>Null when it was taken, otherwise why not.</returns>
    Task<string?> SendAsync(CustomerMessageRow message, CancellationToken cancel);
}

public sealed class HttpMessageGateway(MessagingOptions options) : IMessageGateway
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    public async Task<string?> SendAsync(CustomerMessageRow message, CancellationToken cancel)
    {
        if (!options.Configured) return L("Servis za slanje nije podešen");
        using var request = new HttpRequestMessage(HttpMethod.Post, options.Url)
        {
            Content = JsonContent.Create(new { id = message.Id, kanal = message.Channel == MessageChannel.Sms ? "sms" : "mejl", za = message.Address, tekst = message.Text }),
        };
        if (options.Key.Length > 0) request.Headers.Add("X-Kljuc", options.Key);
        try
        {
            using var response = await Client.SendAsync(request, cancel);
            return response.IsSuccessStatusCode ? null : L($"Servis je odgovorio {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
        {
            return L($"Servis ne odgovara: {ex.Message}");
        }
    }
}

/// <summary>An outage as the public may see it: places, not stations or customers.</summary>
public sealed record PublicOutage(string Places, DateTime Since, string Expected, bool Planned);
public sealed record PublicNotice(string Places, string When);
public sealed record PublicBoard(OperatingMode Mode, string ModeName, DateTime Now, IReadOnlyList<PublicOutage> Running, IReadOnlyList<PublicNotice> Planned)
{
    public bool Real => Mode == OperatingMode.Live;
}

public sealed record SubscriberView(SubscriberRow Row, string StationName, string Place);
public sealed record MessagesView(IReadOnlyList<SubscriberView> Subscribers, IReadOnlyList<CustomerMessageRow> Messages, int Waiting, int Failed, bool Configured, OperatingMode Mode);

/// <summary>
/// Tells customers who asked for it about an outage at their place, when the supply is back, and about planned work
/// that has been announced. Short breaks are not told, as they are over before a message would arrive.
/// </summary>
public sealed class CustomerNotices(IDbContextFactory<DmsDb> factory, GridHost host, OutageReports reports, IMessageGateway gateway, MessagingOptions options)
{
    /// <summary>An outage is told only once it lasts this long, see <see cref="OutageReport"/> for short breaks.</summary>
    public static readonly TimeSpan ToldAfter = TimeSpan.FromMinutes(3);
    /// <summary>The return is told for outages that ended this recently; older ones were missed while the service was down.</summary>
    public static readonly TimeSpan ReturnWindow = TimeSpan.FromHours(6);
    public const int MaxAddress = 120, MaxName = 100, MaxShown = 300;
    private static readonly CultureInfo Serbian = CultureInfo.GetCultureInfo("sr-Latn-RS");
    private static readonly Regex Phone = new(@"^\+?[0-9 /-]{6,20}$"), Mail = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$");

    // ---- making messages ----------------------------------------------------------------------

    /// <summary>Makes the messages that are due now. Returns how many were made.</summary>
    public async Task<int> ScanAsync(GridEngine engine, OperatingMode mode, CancellationToken cancel = default)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var subscribers = await db.Set<SubscriberRow>().AsNoTracking().ToListAsync(cancel);
        if (subscribers.Count == 0) return 0;
        var byStation = subscribers.GroupBy(s => s.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var areas = await db.StationAreas.AsNoTracking().ToDictionaryAsync(a => a.Station, StringComparer.OrdinalIgnoreCase, cancel);
        var made = new List<CustomerMessageRow>();
        var since = now - ReturnWindow;
        var outages = await db.Outages.AsNoTracking().Include(o => o.Stations)
            .Where(o => o.Scope == scope && (o.EndedAt == null || o.EndedAt >= since)).ToListAsync(cancel);
        var estimates = outages.Any(o => o.EndedAt is null && o.EstimatedAt is null) ? await reports.EstimatesAsync(scope, now) : new Dictionary<int, RestorationEstimate?>();
        var keys = await db.Set<CustomerMessageRow>().AsNoTracking().Where(m => m.Scope == scope && m.CreatedAt >= since.AddDays(-30))
            .Select(m => m.Key).ToListAsync(cancel);
        var known = keys.ToHashSet();

        foreach (var outage in outages)
        {
            var planned = StuckWork.IsPlanned(outage);
            foreach (var group in outage.Stations.GroupBy(s => s.Station, StringComparer.OrdinalIgnoreCase))
            {
                if (!byStation.TryGetValue(group.Key, out var mine)) continue;
                var dark = group.Any(s => s.To is null) && outage.EndedAt is null;
                var place = PlaceOf(group.Key, group.First().Name, areas);
                foreach (var s in mine)
                {
                    var told = $"o:{outage.Id}:{MessageKind.Outage}:{s.Id}";
                    if (dark && !planned && now - group.Min(r => r.From) >= ToldAfter && !known.Contains(told))
                    {
                        var expected = outage.EstimatedAt ?? estimates.GetValueOrDefault(outage.Id)?.Expected;
                        made.Add(Message(s, told, MessageKind.Outage, outage.Id, null,
                            L($"Bez napajanja je {place} od {group.Min(r => r.From):HH:mm}.") + (expected is { } at ? L($" Očekujemo povratak oko {Time(at, now)}.") : L(" Ekipa radi na otklanjanju kvara."))));
                        known.Add(told);
                    }
                    var back = $"o:{outage.Id}:{MessageKind.Restored}:{s.Id}";
                    if (!dark && (known.Contains(told) || planned) && !known.Contains(back) && group.Max(r => r.To) is { } returned)
                    {
                        if (planned && !known.Contains($"p:{outage.PlannedOrderId}:{s.Id}")) continue; // nobody was told of this work
                        made.Add(Message(s, back, MessageKind.Restored, outage.Id, null, L($"Napajanje je vraćeno: {place}, u {returned:HH:mm}.")));
                        known.Add(back);
                    }
                }
            }
        }

        // Planned work, once its announcement is published.
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.NoticeAt != null
            && (p.Status == WorkPlanStatus.Approved || p.Status == WorkPlanStatus.Active)).ToListAsync(cancel);
        var orderIds = plans.Select(p => p.OrderId).ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => orderIds.Contains(o.Id) && o.PlannedFrom > now).ToDictionaryAsync(o => o.Id, cancel);
        foreach (var plan in plans)
        {
            if (!orders.TryGetValue(plan.OrderId, out var order) || plan.Program is not { } program) continue;
            foreach (var station in program.Dark.Concat(program.Brief).DistinctBy(s => s.Id))
            {
                if (!byStation.TryGetValue(station.Id, out var mine)) continue;
                var brief = !program.Dark.Any(d => d.Id == station.Id);
                foreach (var s in mine)
                {
                    var key = $"p:{order.Id}:{s.Id}";
                    if (known.Contains(key)) continue;
                    var (start, place, kind) = (order.PlannedFrom!.Value, PlaceOf(station.Id, station.Name, areas), brief ? L("kratko će biti bez napajanja") : L("biće bez napajanja"));
                    var day = start.ToString("dddd d. MMMM", Lang.Culture);
                    var text = order.PlannedTo is { } to ? L($"Najava: zbog planiranih radova {kind} {place}, {day} od {start:HH:mm} do {to:HH:mm}.") : L($"Najava: zbog planiranih radova {kind} {place}, {day} od {start:HH:mm}.");
                    made.Add(Message(s, key, MessageKind.Planned, null, order.Id, text));
                    known.Add(key);
                }
            }
        }

        if (made.Count == 0) return 0;
        foreach (var m in made) (m.Scope, m.CreatedAt, m.Status) = (scope, now, mode == OperatingMode.Live ? MessageStatus.Waiting : MessageStatus.Held);
        db.Set<CustomerMessageRow>().AddRange(made);
        await db.SaveChangesAsync(cancel);
        return made.Count;
    }

    private static CustomerMessageRow Message(SubscriberRow s, string key, MessageKind kind, int? outage, int? order, string text) => new()
    {
        SubscriberId = s.Id, Key = key, Kind = kind, OutageId = outage, OrderId = order, Channel = s.Channel, Address = s.Address,
        Text = L($"Elektrodistribucija: {text}"),
    };

    private static string Time(DateTime at, DateTime now) => at.Date == now.Date ? $"{at:HH:mm}" : $"{at:HH:mm} ({ShowShort(at)})";

    /// <summary>The settlement and streets of a station, or the station when no area is written.</summary>
    public static string PlaceOf(string station, string name, IReadOnlyDictionary<string, StationAreaRow> areas) =>
        areas.TryGetValue(station, out var area) && area.Place.Length > 0
            ? area.Streets.Length > 0 ? $"{area.Place} ({area.Streets})" : area.Place
            : L($"područje trafostanice {(name.Length > 0 ? name : station)}");

    // ---- sending ------------------------------------------------------------------------------

    /// <summary>Hands waiting messages to the gateway. Nothing is sent in a simulation or a trial.</summary>
    public async Task<int> SendAsync(CancellationToken cancel = default)
    {
        if (!options.Configured || host.World.Mode != OperatingMode.Live) return 0;
        await using var db = await factory.CreateDbContextAsync(cancel);
        var waiting = await db.Set<CustomerMessageRow>().Where(m => m.Status == MessageStatus.Waiting).OrderBy(m => m.Id).Take(100).ToListAsync(cancel);
        var sent = 0;
        foreach (var m in waiting)
        {
            var error = await gateway.SendAsync(m, cancel);
            m.Attempts++;
            if (error is null) (m.Status, m.SentAt, m.Error, sent) = (MessageStatus.Sent, DateTime.UtcNow, "", sent + 1);
            else (m.Error, m.Status) = (error, m.Attempts >= MessagingOptions.MaxAttempts ? MessageStatus.Failed : MessageStatus.Waiting);
            await db.SaveChangesAsync(cancel);
        }
        return sent;
    }

    // ---- the screen ---------------------------------------------------------------------------

    public async Task<MessagesView> ViewAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        var subscribers = await db.Set<SubscriberRow>().AsNoTracking().OrderBy(s => s.Station).ThenBy(s => s.Name).Take(MaxShown).ToListAsync();
        var stations = subscribers.Select(s => s.Station).Distinct().ToList();
        var areas = await db.StationAreas.AsNoTracking().Where(a => stations.Contains(a.Station)).ToDictionaryAsync(a => a.Station, StringComparer.OrdinalIgnoreCase);
        var names = host.Current.Model.Buses.ToDictionary(b => b.Id, b => b.Name, StringComparer.OrdinalIgnoreCase);
        var messages = await db.Set<CustomerMessageRow>().AsNoTracking().Where(m => m.Scope == scope).OrderByDescending(m => m.Id).Take(MaxShown).ToListAsync();
        var waiting = await db.Set<CustomerMessageRow>().CountAsync(m => m.Scope == scope && m.Status == MessageStatus.Waiting);
        var failed = await db.Set<CustomerMessageRow>().CountAsync(m => m.Scope == scope && m.Status == MessageStatus.Failed);
        return new([.. subscribers.Select(s => new SubscriberView(s, names.GetValueOrDefault(s.Station, s.Station), PlaceOf(s.Station, names.GetValueOrDefault(s.Station, ""), areas)))],
            messages, waiting, failed, options.Configured, host.World.Mode);
    }

    /// <param name="point">A metering point number, or a station when the list of metering points is not imported.</param>
    public async Task<CommandResult> AddAsync(AccessGuard guard, string point, string name, MessageChannel channel, string address)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Pretplate na obaveštenja upisuje dispečer ili administrator."));
        (point, name, address) = (point.Trim(), name.Trim(), address.Trim());
        if (point.Length == 0) return new(false, L("Upiši broj mernog mesta ili trafostanicu."));
        if (channel == MessageChannel.Sms ? !Phone.IsMatch(address) : !Mail.IsMatch(address) || address.Length > MaxAddress)
            return new(false, channel == MessageChannel.Sms ? L("Broj telefona nije ispravan (npr. +381 64 123 4567).") : L("Adresa e-pošte nije ispravna."));
        if (name.Length > MaxName) return new(false, L($"Ime je duže od {MaxName} znakova."));
        if (channel == MessageChannel.Sms) address = Regex.Replace(address, "[ /-]", "");
        await using var db = await factory.CreateDbContextAsync();
        string station;
        var meter = await db.MeteringPoints.AsNoTracking().FirstOrDefaultAsync(m => m.Number == point);
        if (meter is not null) station = meter.Station;
        else if (host.Current.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, point, StringComparison.OrdinalIgnoreCase)) is { } bus) (station, point) = (bus.Id, "");
        else return new(false, L($"Nema mernog mesta ni trafostanice {point}."));
        if (await db.Set<SubscriberRow>().AnyAsync(s => s.Station == station && s.MeteringPoint == point && s.Address == address))
            return new(false, L("Ova adresa je već prijavljena za to mesto."));
        db.Set<SubscriberRow>().Add(new() { MeteringPoint = point, Station = station, Name = name, Channel = channel, Address = address, CreatedAt = DateTime.UtcNow, CreatedBy = user.UserName! });
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Prijava na obaveštenja o prekidima: {(point.Length > 0 ? L($"merno mesto {point}") : $"TS {station}")}, {(channel == MessageChannel.Sms ? "SMS" : L("e-pošta"))}"));
        return new(true, L("Prijava je upisana. Obaveštenja stižu za prekide od sada."));
    }

    public async Task<CommandResult> RemoveAsync(AccessGuard guard, int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Pretplate briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Set<SubscriberRow>().FindAsync(id) is not { } row) return new(false, L("Ta prijava više ne postoji."));
        db.Remove(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Odjava sa obaveštenja o prekidima: {(row.MeteringPoint.Length > 0 ? L($"merno mesto {row.MeteringPoint}") : $"TS {row.Station}")}"));
        return new(true, L("Prijava je obrisana. Poslate poruke ostaju u spisku."));
    }

    // ---- the public page ----------------------------------------------------------------------

    public async Task<PublicBoard> PublicAsync()
    {
        var engine = host.Current;
        var (scope, now, mode) = (engine.Scope, engine.Snapshot.Time, host.World.Mode);
        await using var db = await factory.CreateDbContextAsync();
        var running = await reports.RunningAsync(scope);
        var stations = running.SelectMany(o => o.Stations.Select(s => s.Station)).Distinct().ToList();
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.NoticeAt != null
            && (p.Status == WorkPlanStatus.Approved || p.Status == WorkPlanStatus.Active)).ToListAsync();
        var ids = plans.Select(p => p.OrderId).ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id) && (o.PlannedTo ?? o.PlannedFrom) >= now).ToDictionaryAsync(o => o.Id);
        var programs = plans.Where(p => orders.ContainsKey(p.OrderId)).Select(p => (Plan: p, Program: p.Program)).Where(p => p.Program is not null).ToList();
        stations.AddRange(programs.SelectMany(p => p.Program!.Dark.Concat(p.Program.Brief).Select(s => s.Id)));
        var areas = await db.StationAreas.AsNoTracking().Where(a => stations.Contains(a.Station)).ToDictionaryAsync(a => a.Station, StringComparer.OrdinalIgnoreCase);
        var estimates = running.Any(o => o.EstimatedAt is null) ? await reports.EstimatesAsync(scope, now) : new Dictionary<int, RestorationEstimate?>();

        string Places(IEnumerable<(string Id, string Name)> list) =>
            string.Join("; ", list.Select(s => PlaceOf(s.Id, s.Name, areas)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Create(Serbian, true)));

        var outages = running.Where(o => o.Stations.Any(s => s.To is null) && now - o.StartedAt >= ToldAfter)
            .Select(o =>
            {
                var expected = o.EstimatedAt ?? estimates.GetValueOrDefault(o.Id)?.Expected;
                return new PublicOutage(Places(o.Stations.Where(s => s.To is null).Select(s => (s.Station, s.Name))), o.StartedAt,
                    expected is { } at && at > now ? L($"oko {Time(at, now)}") : StuckWork.IsPlanned(o) ? L("po završetku radova") : L("procenjuje se"), StuckWork.IsPlanned(o));
            }).OrderBy(o => o.Since).ToList();
        var notices = programs.OrderBy(p => orders[p.Plan.OrderId].PlannedFrom).Select(p =>
        {
            var order = orders[p.Plan.OrderId];
            var when = $"{order.PlannedFrom!.Value.ToString("dddd d. MMMM", Lang.Culture)}, {order.PlannedFrom:HH:mm}" + (order.PlannedTo is { } to ? $" – {to:HH:mm}" : "");
            return new PublicNotice(Places(p.Program!.Dark.Concat(p.Program.Brief).DistinctBy(s => s.Id).Select(s => (s.Id, s.Name))), when);
        }).ToList();
        return new(mode, ScadaAdministration.Name(mode), now, outages, notices);
    }
}

/// <summary>Makes and sends the messages every half a minute.</summary>
public sealed class CustomerNoticeWatch(GridHost host, CustomerNotices notices, ILogger<CustomerNoticeWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await notices.ScanAsync(host.Current, host.World.Mode, stoppingToken);
                await notices.SendAsync(stoppingToken);
            }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                logger.LogWarning("Customer messages could not be made: {Reason}", ex.Message);
            }
        }
    }
}
