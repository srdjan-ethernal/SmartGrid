using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Energy that one meter measured in one day.</summary>
/// <param name="Probe">Made up in a simulation, see <see cref="MeterChecks.ProbeAsync"/>.</param>
public sealed class MeterDayRow
{
    public string Number { get; set; } = "";
    /// <summary>The day, local time, at midnight.</summary>
    public DateTime Day { get; set; }
    public bool Probe { get; set; }
    public string Station { get; set; } = "";
    public double Kwh { get; set; }
}

/// <summary>A metering point worth a visit, with why.</summary>
/// <param name="Relative">Its use lately compared with before, divided by the same for its station, which takes the season out.</param>
/// <param name="Sent">An open order for a check of this point exists already.</param>
public sealed record MeterSuspect(string Number, Bus Station, string Feeder, double BeforeKwh, double RecentKwh, double Relative, int Tampers,
    double? FeederLoss, double Score, IReadOnlyList<string> Reasons, int? Sent)
{
    /// <summary>What the model sees in the ninety days, when it is on.</summary>
    public ModelAnswerRow? Opinion { get; init; }
}

/// <param name="Meters">Metering points with enough days in both periods.</param>
/// <param name="ExcessFeeders">Feeders whose losses by the meters are well above the calculated ones.</param>
public sealed record MeterCheckView(DateTime From, DateTime To, bool Probe, int Meters, IReadOnlyList<MeterSuspect> Suspects, IReadOnlyList<string> ExcessFeeders)
{
    /// <summary>When it was calculated, local time.</summary>
    public DateTime At { get; init; } = DateTime.Now;
    /// <summary>Points whose use went up at once, the largest first.</summary>
    public IReadOnlyList<MeterGrowth> Grown { get; init; } = [];
    /// <summary>Points only the model has found.</summary>
    public int ByModel { get; init; }
}

/// <summary>
/// Signs of unauthorised consumption in what the smart meters say: a use that has dropped much more than the rest of its station,
/// a meter that has been opened or had a magnet held to it, on a feeder whose losses are higher than the calculation explains. None of
/// it proves anything; it says where a check on site is worth the time.
/// </summary>
public static class MeterChecks
{
    /// <summary>The recent period and the one it is compared with, in days.</summary>
    public const int RecentDays = 30, BeforeDays = 60;
    /// <summary>A point needs so much of each period to be judged.</summary>
    public const double EnoughDays = 0.66;
    /// <summary>Below this on average before, nobody lived there or it is a garage: a drop says nothing.</summary>
    public const double LeastKwh = 2;
    /// <summary>A point whose use dropped below this share of its station's change.</summary>
    public const double Drop = 0.5;
    public const int MaxShown = 200;
    /// <summary>The model also looks at points whose use fell less, down to this share, at most so many, and must be this sure of them.</summary>
    public const double MildDrop = 0.85, SureEnough = 0.8;
    public const int MostAsked = 3000;
    /// <summary>Days of every meter are many: only so many are kept, a little more than the check needs.</summary>
    public const int KeptDays = 120;
    private static DateTime _cleaned;

    public static async Task AddDaysAsync(DmsDb db, Dictionary<(string Number, string Station, DateTime Day), double> daily, bool probe)
    {
        if (daily.Count == 0) return;
        var last = daily.Keys.Max(k => k.Day);
        // A meter moved to another station counts there from now on.
        await Upserts.RunAsync(db, "MeterDays", ["Number", "Day", "Probe", "Station", "Kwh"], ["Number", "Day", "Probe"],
            "\"Kwh\" = \"MeterDays\".\"Kwh\" + excluded.\"Kwh\", \"Station\" = excluded.\"Station\"",
            daily.Select(d => new object[] { d.Key.Number, d.Key.Day, probe, d.Key.Station, d.Value }));
        // Once a day what is older than needed goes.
        if (last > _cleaned)
        {
            _cleaned = last;
            var oldest = last.AddDays(-KeptDays);
            await db.MeterDays.Where(d => d.Day < oldest && d.Probe == probe).ExecuteDeleteAsync();
        }
    }

    /// <param name="book">Without it only the rules decide.</param>
    public static async Task<MeterCheckView> ViewAsync(DmsDb db, GridEngine engine, ModelBook? book = null)
    {
        var model = engine.Model;
        var snapshot = engine.Snapshot;
        var to = snapshot.Time.Date;
        var (middle, from) = (to.AddDays(-RecentDays), to.AddDays(-RecentDays - BeforeDays));
        // Real reads first; probes only fill a simulation that has none.
        var useProbe = engine.Scope != "live" && !await db.MeterDays.AnyAsync(d => d.Day >= from && d.Day < to && !d.Probe);
        // The database adds up the days: one row a meter, however many meters there are.
        var meters = await db.MeterDays.AsNoTracking().Where(d => d.Day >= from && d.Day < to && d.Probe == useProbe).GroupBy(d => d.Number)
            .Select(g => new
            {
                Number = g.Key, Station = g.Max(d => d.Station) ?? "",
                Recent = g.Sum(d => d.Day >= middle ? d.Kwh : 0), RecentDays = g.Count(d => d.Day >= middle),
                Before = g.Sum(d => d.Day < middle ? d.Kwh : 0), BeforeDays = g.Count(d => d.Day < middle),
            }).ToListAsync();
        var probes = useProbe && meters.Count > 0;
        var tampers = await db.MeterEvents.AsNoTracking().Where(e => e.Signal == MeterSignal.Tamper && e.At >= from && e.At < to.AddDays(1) && (probes ? e.SystemId == 0 : e.SystemId != 0))
            .GroupBy(e => e.Number).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);

        var buses = model.Buses.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        var stations = meters.GroupBy(m => m.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g =>
        {
            // One new charger must not make its neighbours look as if they used less. When most went up, it is the season.
            var calm = g.Where(m => !MeterGrowth.Jumped(m.Before / Math.Max(1, m.BeforeDays), m.Recent / Math.Max(1, m.RecentDays))).ToList();
            var usual = calm.Count * 2 > g.Count() ? calm : [.. g];
            return Ratio(usual.Sum(m => m.Recent) / RecentDays, usual.Sum(m => m.Before) / BeforeDays);
        }, StringComparer.OrdinalIgnoreCase);
        var losses = await FeederLossesAsync(db, engine);
        var sent = await SentAsync(db, engine.Scope);

        var suspects = new List<MeterSuspect>();
        var mild = new List<MeterSuspect>();
        var judged = 0;
        List<MeterGrowth> grown = [];
        foreach (var meter in meters)
        {
            var station = meter.Station;
            if (!buses.TryGetValue(station, out var bus)) continue;
            if (meter.RecentDays < RecentDays * EnoughDays || meter.BeforeDays < BeforeDays * EnoughDays) continue;
            judged++;
            var (r, b) = (meter.Recent / meter.RecentDays, meter.Before / meter.BeforeDays);
            var relative = b > 0 ? r / b / Math.Max(0.05, stations.GetValueOrDefault(station, 1)) : 1;
            if (MeterGrowth.Is(b, r, relative)) grown.Add(new(meter.Number, bus, b, r, relative));
            var count = tampers.GetValueOrDefault(meter.Number);
            var feeder = snapshot.Topology.NodeFeeder[bus.Index] is >= 0 and var f ? model.Feeders[f].Id : "";
            double? loss = losses.TryGetValue(feeder, out var l) ? l : null;
            var reasons = new List<string>();
            var score = 0.0;
            if (b >= LeastKwh && relative < Drop)
            {
                reasons.Add(r < 0.05 * b ? L($"brojilo skoro stoji: {r:0.0} kWh na dan, ranije {b:0.0}") : L($"potrošnja pala na {relative:0%} od ranije, više nego u ostatku stanice"));
                score += 2 * (1 - relative);
            }
            if (count > 0)
            {
                reasons.Add(count == 1 ? L("brojilo je jednom javilo otvaranje ili magnet") : L($"brojilo je {count} puta javilo otvaranje ili magnet"));
                score += 1.5 + Math.Min(count, 5) * 0.2;
            }
            if (score == 0)
            {
                if (b >= LeastKwh && relative < MildDrop) mild.Add(new(meter.Number, bus, feeder, b, r, relative, 0, loss, 1 - relative, [], sent.TryGetValue(meter.Number, out var open) ? open : null));
                continue;
            }
            if (loss is { } excess)
            {
                reasons.Add(L($"izvod {feeder} ima {excess:0.0} procentnih poena gubitaka više nego što proračun daje"));
                score *= 1.5;
            }
            suspects.Add(new(meter.Number, bus, feeder, b, r, relative, count, loss, score, reasons, sent.TryGetValue(meter.Number, out var id) ? id : null));
        }
        var found = 0;
        if (book?.Runs(MeterModel.Name) == true) (suspects, found) = await AskAsync(db, engine, book, suspects, mild, from, to, useProbe);
        return new(from, to, probes, judged, [.. suspects.OrderByDescending(s => s.Score).ThenBy(s => s.Number).Take(MaxShown)],
            [.. losses.OrderByDescending(l => l.Value).Select(l => L($"{l.Key} ({l.Value:0.0} p.p.)"))]) { ByModel = found, Grown = [.. grown.OrderByDescending(g => g.More).ThenBy(g => g.Number).Take(MaxShown)] };

        static double Ratio(double recent, double before) => before > 0 ? recent / before : 1;
    }

    /// <summary>
    /// The model looks at the ninety days of every suspect and of the points that fell less than the rules ask for. An empty home goes
    /// down the list, a use that looks led past the meter goes up. A meter that was opened stays where it was, whatever the model says.
    /// </summary>
    private static async Task<(List<MeterSuspect> Suspects, int Found)> AskAsync(DmsDb db, GridEngine engine, ModelBook book, List<MeterSuspect> suspects, List<MeterSuspect> mild, DateTime from, DateTime to, bool probe)
    {
        List<MeterSuspect> asked = [.. suspects.OrderByDescending(s => s.Score).Take(MostAsked / 2), .. mild.OrderBy(s => s.Relative).Take(MostAsked / 2)];
        if (asked.Count == 0) return (suspects, 0);
        var known = suspects.Select(s => s.Number).ToHashSet();
        var days = (to - from).Days;
        var own = new Dictionary<string, double[]>();
        foreach (var part in asked.Select(s => s.Number).Chunk(500))
            foreach (var d in await db.MeterDays.AsNoTracking().Where(d => part.Contains(d.Number) && d.Day >= from && d.Day < to && d.Probe == probe).Select(d => new { d.Number, d.Day, d.Kwh }).ToListAsync())
            {
                if (!own.TryGetValue(d.Number, out var series)) Array.Fill(own[d.Number] = series = new double[days], double.NaN);
                series[(d.Day - from).Days] = d.Kwh;
            }
        var stations = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in asked.Select(s => s.Station.Id).Distinct().Chunk(500))
            foreach (var d in await db.MeterDays.AsNoTracking().Where(d => part.Contains(d.Station) && d.Day >= from && d.Day < to && d.Probe == probe).GroupBy(d => new { d.Station, d.Day }).Select(g => new { g.Key.Station, g.Key.Day, Kwh = g.Average(d => d.Kwh) }).ToListAsync())
            {
                if (!stations.TryGetValue(d.Station, out var series)) Array.Fill(stations[d.Station] = series = new double[days], double.NaN);
                series[(d.Day - from).Days] = d.Kwh;
            }
        var net = book.Net(MeterModel.Name);
        var shown = book.Shown(MeterModel.Name);
        var result = suspects.ToDictionary(s => s.Number);
        var found = 0;
        foreach (var s in asked)
        {
            if (!own.TryGetValue(s.Number, out var use) || !stations.TryGetValue(s.Station.Id, out var station) || MeterModel.Input(use, station) is not { } input) continue;
            var answer = MeterModel.Ask(net, input);
            var isNew = !known.Contains(s.Number);
            // Hundreds of quiet points are not worth a line in the book.
            if (isNew && !(answer.Kind.WorthVisit() && answer.Confidence >= SureEnough)) continue;
            var row = await book.RecordAsync(new()
            {
                Scope = engine.Scope, Model = MeterModel.Name, Task = "meter", Subject = s.Number, Input = $"{s.Number}, {s.Station.Id} {s.Station.Name}", Features = ModelBook.Pack(input), Answer = answer.Kind.ToString(), Confidence = answer.Confidence,
            });
            if (!shown) continue;
            var kind = ModelBook.Meter(row) ?? answer.Kind;
            if (isNew)
            {
                if (!kind.WorthVisit()) continue;
                result[s.Number] = s with { Score = 1.2 * row.Confidence, Reasons = [L($"potrošnja pala na {s.Relative:0%} od ranije, a model u njoj vidi obrazac")], Opinion = row };
                found++;
            }
            else result[s.Number] = s with { Opinion = row, Score = kind.WorthVisit() ? s.Score * 1.25 : s.Tampers == 0 && (row.Verdict != ModelVerdict.None || row.Confidence >= 0.6) ? s.Score * 0.3 : s.Score };
        }
        return ([.. result.Values], found);
    }

    /// <summary>Open orders for a check, by the number of the point.</summary>
    public static async Task<Dictionary<string, int>> SentAsync(DmsDb db, string scope)
    {
        var open = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Kind == OrderKind.Inspection && o.Status != OrderStatus.Done
            && o.Status != OrderStatus.Cancelled && o.Title.StartsWith(Title)).Select(o => new { o.Id, o.Title }).ToListAsync();
        return open.GroupBy(o => o.Title[Title.Length..].Trim()).ToDictionary(g => g.Key, g => g.Max(o => o.Id));
    }

    /// <summary>Feeders whose losses by the meters of the last week are above the calculated ones by more than <see cref="MeterReadings.ExcessLoss"/> points.</summary>
    private static async Task<Dictionary<string, double>> FeederLossesAsync(DmsDb db, GridEngine engine)
    {
        var view = await MeterReadings.ViewAsync(db, engine, 7);
        if (view.TechnicalPercent is not { } technical) return [];
        return view.Feeders.Where(f => f.Complete && f.LossPercent is { } p && p - technical > MeterReadings.ExcessLoss)
            .ToDictionary(f => f.Feeder.Id, f => f.LossPercent!.Value - technical);
    }

    /// <summary>Title of an order for a check on site, followed by the number of the point.</summary>
    public const string Title = "Kontrola mernog mesta";

    /// <summary>
    /// In a simulation without meters: ninety days of a few made up points per station, most of them steady, a few that drop or stop
    /// in the last month, and one opened meter, so that the page can be tried. Stored apart and never shown for the real network.
    /// </summary>
    public static async Task<int> ProbeAsync(DmsDb db, GridEngine engine)
    {
        var to = engine.Snapshot.Time.Date;
        var from = to.AddDays(-RecentDays - BeforeDays);
        await db.MeterDays.Where(d => d.Probe).ExecuteDeleteAsync();
        await db.MeterEvents.Where(e => e.SystemId == 0).ExecuteDeleteAsync();
        var random = new Random(5);
        var count = 0;
        foreach (var bus in engine.Model.Buses.Where(b => !b.IsSource && b.Customers > 0))
        {
            var points = Math.Min(8, bus.Customers);
            for (var i = 0; i < points; i++)
            {
                var number = $"{L("PROBA")}-{bus.Id}-{i + 1:00}";
                var usual = 4 + random.NextDouble() * 12;
                // A few points in a hundred: about one in thirty drops, one in forty stops.
                var change = count % 41 == 5 ? 0.02 : count % 29 == 3 ? 0.3 : 1;
                for (var day = from; day < to; day = day.AddDays(1))
                {
                    var season = 1 + 0.15 * Math.Cos((day.DayOfYear - 15) / 365.0 * 2 * Math.PI);
                    var kwh = usual * season * (0.85 + random.NextDouble() * 0.3) * (day >= to.AddDays(-RecentDays) ? change : 1);
                    db.MeterDays.Add(new() { Number = number, Day = day, Probe = true, Station = bus.Id, Kwh = kwh });
                }
                if (count % 37 == 11)
                    db.MeterEvents.Add(new() { Number = number, Station = bus.Id, Signal = MeterSignal.Tamper, At = to.AddDays(-12).AddHours(3), ReceivedAt = DateTime.UtcNow, SystemId = 0 });
                count++;
            }
        }
        // A few more whose reason is honest or that only slowly go wrong, so that the difference can be seen.
        foreach (var (bus, i) in engine.Model.Buses.Where(b => !b.IsSource && b.Customers > 8).Select((b, i) => (b, i)))
        {
            if (i % 5 != 2 && i % 5 != 4) continue;
            var kind = i % 5 == 2 ? MeterKind.Empty : i % 2 == 0 ? MeterKind.Solar : MeterKind.Partial;
            var (own, _) = MeterSimulator.Make(kind, random);
            for (var d = 0; d < own.Length && from.AddDays(d) < to; d++)
                if (!double.IsNaN(own[d])) db.MeterDays.Add(new() { Number = $"{L("PROBA")}-{bus.Id}-{(kind == MeterKind.Partial ? 21 : 20)}", Day = from.AddDays(d), Probe = true, Station = bus.Id, Kwh = own[d] });
            count++;
        }
        await db.SaveChangesAsync();
        return count;
    }
}

/// <summary>For pages: who may see it, send a point for a check, or make probes.</summary>
/// <summary>
/// The check of the meters goes through every day of every meter, which on the network of a utility takes a while: it is done once a
/// day, at night by <see cref="MeterCheckWatch"/> or by the first one who asks, and kept. Only the orders already sent are read anew.
/// </summary>
public sealed class MeterCheckCache(IDbContextFactory<DmsDb> factory, ModelBook? models = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, MeterCheckView> _views = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    private string Key(GridEngine engine) => $"{engine.Scope}|{MeterReadings.HistoryKey(engine)}|{models?.State(MeterModel.Name)}|{models?.Net(MeterModel.Name).Info.Version}";

    /// <summary>Calculated for the present day of the grid.</summary>
    public bool Fresh(GridEngine engine) => _views.TryGetValue(Key(engine), out var v) && v.To == engine.Snapshot.Time.Date;

    public async Task<MeterCheckView> GetAsync(GridEngine engine, bool again = false)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (again || !Fresh(engine))
        {
            await _one.WaitAsync();
            try
            {
                if (again || !Fresh(engine)) _views[Key(engine)] = await MeterChecks.ViewAsync(db, engine, models);
            }
            finally { _one.Release(); }
        }
        var view = _views[Key(engine)];
        var sent = await MeterChecks.SentAsync(db, engine.Scope);
        return view with { Suspects = [.. view.Suspects.Select(s => s with { Sent = sent.TryGetValue(s.Number, out var id) ? id : null })] };
    }

    public void Forget(GridEngine engine) => _views.TryRemove(Key(engine), out _);
}

/// <summary>Calculates the check of the meters after midnight, so that nobody waits for it in the morning.</summary>
public sealed class MeterCheckWatch(GridHost host, MeterCheckCache cache, IDbContextFactory<DmsDb> factory, ILogger<MeterCheckWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var engine = host.Current;
                if (cache.Fresh(engine)) continue;
                await using (var db = await factory.CreateDbContextAsync(stoppingToken))
                    if (!await db.MeterDays.AnyAsync(stoppingToken)) continue;
                await cache.GetAsync(engine);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The check of the meters could not be calculated");
            }
        }
    }
}

public sealed class MeterCheckDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkOrders orders,
    MeterCheckCache? shared = null)
{
    private readonly MeterCheckCache cache = shared ?? new(factory);

    /// <param name="again">Calculate it now, with what came in since the morning.</param>
    public async Task<MeterCheckView?> ViewAsync(bool again = false)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        return await cache.GetAsync(engine, again);
    }

    /// <summary>Opens an order for a check on site, one per point.</summary>
    public async Task<CommandResult> SendAsync(MeterSuspect suspect)
    {
        if (suspect.Sent is { } id) return new(false, L($"Za ovo merno mesto već postoji nalog {id}."));
        var result = await orders.CreateAsync(new OrderInput
        {
            Kind = OrderKind.Inspection, Priority = OrderPriority.Normal, Element = suspect.Station.Id,
            Title = $"{MeterChecks.Title} {suspect.Number}",
            Description = L($"Moguća neovlašćena potrošnja na mernom mestu {suspect.Number}, stanica {suspect.Station.Id} {suspect.Station.Name}: {string.Join("; ", suspect.Reasons)}. Proveri plombe, priključak i brojilo."),
        });
        return new(result.Ok, result.Ok ? L($"Otvoren je nalog {result.Id} za kontrolu mernog mesta {suspect.Number}.") : result.Message);
    }

    public async Task<CommandResult> ProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Probna merenja pravi dispečer ili administrator."));
        if (engine.Scope == "live") return new(false, L("Probna merenja postoje samo u simulaciji."));
        await using var db = await factory.CreateDbContextAsync();
        var count = await MeterChecks.ProbeAsync(db, engine);
        cache.Forget(engine);
        host.Audit(user.UserName!, L($"Napravljena probna dnevna potrošnja za {count} mernih mesta (simulacija)"));
        return new(true, L($"Napravljena je probna potrošnja za {count} mernih mesta, za poslednjih {MeterChecks.RecentDays + MeterChecks.BeforeDays} dana."));
    }

    public async Task<CommandResult> ClearProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Probna merenja briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.MeterDays.Where(d => d.Probe).ExecuteDeleteAsync() + await db.MeterEvents.Where(e => e.SystemId == 0).ExecuteDeleteAsync();
        cache.Forget(engine);
        host.Audit(user.UserName!, L("Obrisana probna dnevna potrošnja brojila"));
        return new(true, count == 0 ? L("Probnih merenja nije bilo.") : L("Probna merenja su obrisana."));
    }
}
