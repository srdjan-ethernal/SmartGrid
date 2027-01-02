using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>The reading goes through many events, so it is kept for a quarter of an hour.</summary>
public sealed class UnseenLossCache
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (GridEngine Engine, DateTime Read, IReadOnlyList<UnseenOutage> Found, IReadOnlyList<ClockFix> Clocks)? _last;

    public async Task<IReadOnlyList<UnseenOutage>> OfAsync(IDbContextFactory<DmsDb> factory, GridEngine engine) => (await ReadAsync(factory, engine)).Found;
    /// <summary>Outages whose times the meters know better.</summary>
    public async Task<IReadOnlyList<ClockFix>> ClocksAsync(IDbContextFactory<DmsDb> factory, GridEngine engine) => (await ReadAsync(factory, engine)).Clocks;

    private async Task<(IReadOnlyList<UnseenOutage> Found, IReadOnlyList<ClockFix> Clocks)> ReadAsync(IDbContextFactory<DmsDb> factory, GridEngine engine)
    {
        await _gate.WaitAsync();
        try
        {
            if (_last is { } l && l.Engine == engine && DateTime.UtcNow - l.Read < Fresh) return (l.Found, l.Clocks);
            await using var db = await factory.CreateDbContextAsync();
            var found = await UnseenLosses.FindAsync(db, engine);
            _last = (engine, DateTime.UtcNow, found.Found, found.Clocks);
            return found;
        }
        finally { _gate.Release(); }
    }

    public void Forget() => _last = null;
}

/// <summary>Outages reported by the meters of several neighbours that are not in the records, so the reliability figures look better than they are.</summary>
public static class UnseenLosses
{
    /// <summary>An outage may be entered only so long afterwards.</summary>
    public const int Days = 7;
    private const int MostEvents = 200_000;

    public static async Task<(IReadOnlyList<UnseenOutage> Found, IReadOnlyList<ClockFix> Clocks)> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-Days);
        var events = db.MeterEvents.AsNoTracking().Where(e => e.At >= since && e.At <= now && (e.Signal == MeterSignal.PowerOff || e.Signal == MeterSignal.PowerOn));
        if (scope == "live")
        {
            // The table is searched by when the events arrived.
            var first = since.ToUniversalTime().AddHours(-1);
            events = events.Where(e => e.ReceivedAt >= first);
        }
        var rows = await events.OrderByDescending(e => e.Id).Take(MostEvents).Select(e => new { e.Number, e.Signal, e.At }).ToListAsync();
        if (rows.Count == 0) return ([], []);
        // Where the meter is now counts, and not where it was when the event came.
        var suspects = rows.Where(r => r.Signal == MeterSignal.PowerOff).Select(r => r.Number).Distinct().ToList();
        Dictionary<string, (string Station, string LowFeeder)> places = [];
        foreach (var numbers in suspects.Chunk(500))
            foreach (var p in await db.MeteringPoints.AsNoTracking().Where(p => numbers.Contains(p.Number)).Select(p => new { p.Number, p.Station, p.LowFeeder }).ToListAsync()) places[p.Number] = (p.Station, p.LowFeeder);
        List<MeterLoss> losses = [];
        foreach (var meter in rows.Where(r => places.ContainsKey(r.Number)).GroupBy(r => r.Number))
        {
            var (place, off) = (places[meter.Key], default(DateTime?));
            foreach (var e in meter.OrderBy(e => e.At))
            {
                if (e.Signal == MeterSignal.PowerOff) { if (off is { } open) losses.Add(new(meter.Key, place.Station, place.LowFeeder, open, null)); off = e.At; }
                else if (off is { } from) { losses.Add(new(meter.Key, place.Station, place.LowFeeder, from, e.At)); off = null; }
            }
            if (off is { } last) losses.Add(new(meter.Key, place.Station, place.LowFeeder, last, null));
        }
        var stations = losses.Select(l => l.Station).Distinct().ToList();
        Dictionary<(string, string), int> counts = [];
        List<KnownLoss> known = [];
        foreach (var some in stations.Chunk(500))
        {
            foreach (var c in await db.MeteringPoints.AsNoTracking().Where(p => some.Contains(p.Station)).GroupBy(p => new { p.Station, p.LowFeeder }).Select(g => new { g.Key.Station, g.Key.LowFeeder, Count = g.Count() }).ToListAsync())
                counts[(c.Station, c.LowFeeder)] = c.Count;
            known.AddRange((await db.Outages.AsNoTracking().Where(o => o.Scope == scope && (o.EndedAt == null || o.EndedAt >= since)).SelectMany(o => o.Stations, (o, s) => new { o.LowFeeder, s.Station, s.From, s.To })
                .Where(x => some.Contains(x.Station)).ToListAsync()).Select(x => new KnownLoss(x.Station, x.LowFeeder, x.From, x.To ?? now)));
        }
        var inModel = engine.Model.Buses.Where(b => !b.IsSource).Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // What people wrote down themselves, with the time they knew.
        var written = await db.Outages.AsNoTracking().Include(o => o.Stations).Where(o => o.Scope == scope && o.Origin == OutageOrigin.Reported && o.EndedAt != null && o.StartedAt >= since).ToListAsync();
        var byStation = losses.ToLookup(l => l.Station, StringComparer.OrdinalIgnoreCase);
        var clocks = written.Where(o => o.Stations.Count == 1).Select(o => OutageClock.Of(o.Id, o.Stations[0].Station, o.StartedAt, o.EndedAt!.Value,
            byStation[o.Stations[0].Station].Where(l => o.LowFeeder == "" || l.LowFeeder == o.LowFeeder))).OfType<ClockFix>().ToList();
        return ([.. UnseenOutages.Find(losses, counts, known).Where(u => inModel.Contains(u.Station))], clocks);
    }

    public static string Key(UnseenOutage u) => OutageDesk.Clip($"unseen:{u.Station}:{u.LowFeeder}:{u.From:yyyyMMddHHmm}", 120);
    public static string Key(ClockFix c) => $"clock:{c.Outage}:{c.From:yyyyMMddHHmm}-{c.To:yyyyMMddHHmm}";

    public static IReadOnlyList<string> Why(ClockFix c) =>
    [
        L($"Upisano je od {Labels.Time(c.From)} do {Labels.Time(c.To)}."),
        L($"Brojila koja su zajedno ostala bez napona ({c.Meters}) kažu od {Labels.Time(c.RealFrom)} do {Labels.Time(c.RealTo)}."),
        c.Change.Duration() < TimeSpan.FromMinutes(1) ? L("Trajanje ostaje isto.") : c.Change > TimeSpan.Zero ? L($"Prekid je trajao duže nego što piše, za {c.Change.Text()}.") : L($"Prekid je trajao kraće nego što piše, za {c.Change.Duration().Text()}."),
    ];

    public static string Place(UnseenOutage u) => u.LowFeeder == "" ? u.Station : L($"{u.Station}, izvod 0,4 kV {u.LowFeeder}");

    public static IReadOnlyList<string> Why(UnseenOutage u) =>
    [
        L($"Brojila koja su zajedno javila nestanak: {u.Meters} od {u.Known}."),
        L($"Trajalo je od {Labels.Time(u.From)} do {Labels.Time(u.To)} ({(u.To - u.From).Text()})."),
        L("U evidenciji za to vreme nema nijednog prekida na tom mestu."),
    ];
}
