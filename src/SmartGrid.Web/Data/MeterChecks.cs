using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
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
    double? FeederLoss, double Score, IReadOnlyList<string> Reasons, int? Sent);

/// <param name="Meters">Metering points with enough days in both periods.</param>
/// <param name="ExcessFeeders">Feeders whose losses by the meters are well above the calculated ones.</param>
public sealed record MeterCheckView(DateTime From, DateTime To, bool Probe, int Meters, IReadOnlyList<MeterSuspect> Suspects, IReadOnlyList<string> ExcessFeeders);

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
    /// <summary>Days of every meter are many: only so many are kept, a little more than the check needs.</summary>
    public const int KeptDays = 120;
    private static DateTime _cleaned;

    public static async Task AddDaysAsync(DmsDb db, Dictionary<(string Number, string Station, DateTime Day), double> daily, bool probe)
    {
        if (daily.Count == 0) return;
        var (first, last) = (daily.Keys.Min(k => k.Day), daily.Keys.Max(k => k.Day));
        var rows = new Dictionary<(string, DateTime), MeterDayRow>();
        foreach (var chunk in daily.Keys.Select(k => k.Number).Distinct().Chunk(500))
            foreach (var row in await db.MeterDays.Where(d => chunk.Contains(d.Number) && d.Probe == probe && d.Day >= first && d.Day <= last).ToListAsync())
                rows[(row.Number, row.Day)] = row;
        foreach (var ((number, station, day), kwh) in daily)
        {
            if (rows.TryGetValue((number, day), out var row)) (row.Kwh, row.Station) = (row.Kwh + kwh, station);
            else db.MeterDays.Add(rows[(number, day)] = new() { Number = number, Day = day, Probe = probe, Station = station, Kwh = kwh });
        }
        // Once a day what is older than needed goes.
        if (last > _cleaned)
        {
            _cleaned = last;
            var oldest = last.AddDays(-KeptDays);
            await db.MeterDays.Where(d => d.Day < oldest && d.Probe == probe).ExecuteDeleteAsync();
        }
    }

    public static async Task<MeterCheckView> ViewAsync(DmsDb db, GridEngine engine)
    {
        var model = engine.Model;
        var snapshot = engine.Snapshot;
        var to = snapshot.Time.Date;
        var (middle, from) = (to.AddDays(-RecentDays), to.AddDays(-RecentDays - BeforeDays));
        var probe = engine.Scope != "live";
        var rows = await db.MeterDays.AsNoTracking().Where(d => d.Day >= from && d.Day < to && (probe || !d.Probe)).ToListAsync();
        // Real reads first; probes only fill a simulation that has none.
        var probes = rows.Count > 0 && rows.All(d => d.Probe);
        if (!probes) rows = [.. rows.Where(d => !d.Probe)];
        var tampers = await db.MeterEvents.AsNoTracking().Where(e => e.Signal == MeterSignal.Tamper && e.At >= from && e.At < to.AddDays(1) && (probes ? e.SystemId == 0 : e.SystemId != 0))
            .GroupBy(e => e.Number).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);

        var buses = model.Buses.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        var stations = rows.GroupBy(d => d.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key,
            g => Ratio(g.Where(d => d.Day >= middle).Sum(d => d.Kwh) / RecentDays, g.Where(d => d.Day < middle).Sum(d => d.Kwh) / BeforeDays), StringComparer.OrdinalIgnoreCase);
        var losses = await FeederLossesAsync(db, engine);
        var open = await db.Orders.AsNoTracking().Where(o => o.Scope == engine.Scope && o.Kind == OrderKind.Inspection && o.Status != OrderStatus.Done
            && o.Status != OrderStatus.Cancelled && o.Title.StartsWith(Title)).Select(o => new { o.Id, o.Title }).ToListAsync();
        var sent = open.GroupBy(o => o.Title[Title.Length..].Trim()).ToDictionary(g => g.Key, g => g.Max(o => o.Id));

        var suspects = new List<MeterSuspect>();
        var judged = 0;
        foreach (var meter in rows.GroupBy(d => d.Number))
        {
            var station = meter.Last().Station;
            if (!buses.TryGetValue(station, out var bus)) continue;
            var recent = meter.Where(d => d.Day >= middle).ToList();
            var before = meter.Where(d => d.Day < middle).ToList();
            if (recent.Count < RecentDays * EnoughDays || before.Count < BeforeDays * EnoughDays) continue;
            judged++;
            var (r, b) = (recent.Average(d => d.Kwh), before.Average(d => d.Kwh));
            var relative = b > 0 ? r / b / Math.Max(0.05, stations.GetValueOrDefault(station, 1)) : 1;
            var count = tampers.GetValueOrDefault(meter.Key);
            var feeder = snapshot.Topology.NodeFeeder[bus.Index] is >= 0 and var f ? model.Feeders[f].Id : "";
            double? loss = losses.TryGetValue(feeder, out var l) ? l : null;
            var reasons = new List<string>();
            var score = 0.0;
            if (b >= LeastKwh && relative < Drop)
            {
                reasons.Add(r < 0.05 * b ? $"brojilo skoro stoji: {r:0.0} kWh na dan, ranije {b:0.0}" : $"potrošnja pala na {relative:0%} od ranije, više nego u ostatku stanice");
                score += 2 * (1 - relative);
            }
            if (count > 0)
            {
                reasons.Add(count == 1 ? "brojilo je jednom javilo otvaranje ili magnet" : $"brojilo je {count} puta javilo otvaranje ili magnet");
                score += 1.5 + Math.Min(count, 5) * 0.2;
            }
            if (score == 0) continue;
            if (loss is { } excess)
            {
                reasons.Add($"izvod {feeder} ima {excess:0.0} procentnih poena gubitaka više nego što proračun daje");
                score *= 1.5;
            }
            suspects.Add(new(meter.Key, bus, feeder, b, r, relative, count, loss, score, reasons, sent.TryGetValue(meter.Key, out var id) ? id : null));
        }
        return new(from, to, probes, judged, [.. suspects.OrderByDescending(s => s.Score).ThenBy(s => s.Number).Take(MaxShown)],
            [.. losses.OrderByDescending(l => l.Value).Select(l => $"{l.Key} ({l.Value:0.0} p.p.)")]);

        static double Ratio(double recent, double before) => before > 0 ? recent / before : 1;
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
                var number = $"PROBA-{bus.Id}-{i + 1:00}";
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
        await db.SaveChangesAsync();
        return count;
    }
}

/// <summary>For pages: who may see it, send a point for a check, or make probes.</summary>
public sealed class MeterCheckDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkOrders orders)
{
    public async Task<MeterCheckView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await MeterChecks.ViewAsync(db, engine);
    }

    /// <summary>Opens an order for a check on site, one per point.</summary>
    public async Task<CommandResult> SendAsync(MeterSuspect suspect)
    {
        if (suspect.Sent is { } id) return new(false, $"Za ovo merno mesto već postoji nalog {id}.");
        var result = await orders.CreateAsync(new OrderInput
        {
            Kind = OrderKind.Inspection, Priority = OrderPriority.Normal, Element = suspect.Station.Id,
            Title = $"{MeterChecks.Title} {suspect.Number}",
            Description = $"Moguća neovlašćena potrošnja na mernom mestu {suspect.Number}, stanica {suspect.Station.Id} {suspect.Station.Name}: "
                + string.Join("; ", suspect.Reasons) + ". Proveri plombe, priključak i brojilo.",
        });
        return new(result.Ok, result.Ok ? $"Otvoren je nalog {result.Id} za kontrolu mernog mesta {suspect.Number}." : result.Message);
    }

    public async Task<CommandResult> ProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Probna merenja pravi dispečer ili administrator.");
        if (engine.Scope == "live") return new(false, "Probna merenja postoje samo u simulaciji.");
        await using var db = await factory.CreateDbContextAsync();
        var count = await MeterChecks.ProbeAsync(db, engine);
        host.Audit(user.UserName!, $"Napravljena probna dnevna potrošnja za {count} mernih mesta (simulacija)");
        return new(true, $"Napravljena je probna potrošnja za {count} mernih mesta, za poslednjih {MeterChecks.RecentDays + MeterChecks.BeforeDays} dana.");
    }

    public async Task<CommandResult> ClearProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Probna merenja briše dispečer ili administrator.");
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.MeterDays.Where(d => d.Probe).ExecuteDeleteAsync() + await db.MeterEvents.Where(e => e.SystemId == 0).ExecuteDeleteAsync();
        host.Audit(user.UserName!, "Obrisana probna dnevna potrošnja brojila");
        return new(true, count == 0 ? "Probnih merenja nije bilo." : "Probna merenja su obrisana.");
    }
}
