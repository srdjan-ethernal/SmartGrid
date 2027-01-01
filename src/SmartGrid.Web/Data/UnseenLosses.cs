using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>The reading goes through many events, so it is kept for a quarter of an hour.</summary>
public sealed class UnseenLossCache
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (GridEngine Engine, DateTime Read, IReadOnlyList<UnseenOutage> Found)? _last;

    public async Task<IReadOnlyList<UnseenOutage>> OfAsync(IDbContextFactory<DmsDb> factory, GridEngine engine)
    {
        await _gate.WaitAsync();
        try
        {
            if (_last is { } l && l.Engine == engine && DateTime.UtcNow - l.Read < Fresh) return l.Found;
            await using var db = await factory.CreateDbContextAsync();
            var found = await UnseenLosses.FindAsync(db, engine);
            _last = (engine, DateTime.UtcNow, found);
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

    public static async Task<IReadOnlyList<UnseenOutage>> FindAsync(DmsDb db, GridEngine engine)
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
        if (rows.Count == 0) return [];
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
        return [.. UnseenOutages.Find(losses, counts, known).Where(u => inModel.Contains(u.Station))];
    }

    public static string Key(UnseenOutage u) => OutageDesk.Clip($"unseen:{u.Station}:{u.LowFeeder}:{u.From:yyyyMMddHHmm}", 120);
    public static string Place(UnseenOutage u) => u.LowFeeder == "" ? u.Station : L($"{u.Station}, izvod 0,4 kV {u.LowFeeder}");

    public static IReadOnlyList<string> Why(UnseenOutage u) =>
    [
        L($"Brojila koja su zajedno javila nestanak: {u.Meters} od {u.Known}."),
        L($"Trajalo je od {Labels.Time(u.From)} do {Labels.Time(u.To)} ({(u.To - u.From).Text()})."),
        L("U evidenciji za to vreme nema nijednog prekida na tom mestu."),
    ];
}
