using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>Meters of one 0.4 kV feeder that lose supply with the same other place.</summary>
public sealed record MisplacedGroup(string Station, string LowFeeder, IReadOnlyList<string> Places, IReadOnlyList<MisplacedMeter> Meters)
{
    public string Key => OutageDesk.Clip($"place:{Station}:{LowFeeder}:{string.Join("+", Places)}:{Meters.Count}", 120);
    public string PlaceText => Places.Count == 1 ? Places[0] : L($"jedna od: {string.Join(", ", Places)}");
}

/// <param name="Moments">Outages the reports of the meters were compared with.</param>
public sealed record MisplacedView(int Moments, IReadOnlyList<MisplacedGroup> Groups, DateTime At);

/// <summary>The reading goes through many events, so it is kept for an hour.</summary>
public sealed class MisplacedMeterCache
{
    private static readonly TimeSpan Fresh = TimeSpan.FromHours(1);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (GridEngine Engine, DateTime Read, MisplacedView View)? _last;

    public async Task<MisplacedView> OfAsync(IDbContextFactory<DmsDb> factory, GridEngine engine, bool again = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (!again && _last is { } l && l.Engine == engine && DateTime.UtcNow - l.Read < Fresh) return l.View;
            await using var db = await factory.CreateDbContextAsync();
            var view = await MisplacedMeters.FindAsync(db, engine);
            _last = (engine, DateTime.UtcNow, view);
            return view;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>Compares when meters reported that their supply was gone with when the stations really lost it.</summary>
public static class MisplacedMeters
{
    public const int Days = 180;
    private const int MostMoments = 100, MostMeters = 5000;

    public static async Task<MisplacedView> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-Days);
        // An outage of a part of the low-voltage network does not take the whole station.
        var interruptions = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.Origin != OutageOrigin.Reported && o.StartedAt >= since)
            .SelectMany(o => o.Stations).Select(s => new { s.Station, s.From }).ToListAsync();
        var moments = MeterPlaces.Moments(interruptions.Select(i => (i.Station, i.From))).TakeLast(MostMoments).ToList();
        if (moments.Count < MeterPlaces.LeastAgree) return new(moments.Count, [], now);

        var suspect = new HashSet<string>();
        foreach (var m in moments)
        {
            var (from, to, dark) = (m.From - MeterPlaces.Before, m.To + MeterPlaces.After, m.Stations.ToList());
            var events = db.MeterEvents.AsNoTracking().Where(e => e.Signal == MeterSignal.PowerOff && e.At >= from && e.At <= to && !dark.Contains(e.Station));
            if (scope == "live")
            {
                // The table is searched by when the events arrived; a meter that was away for more than a day is left out.
                var (first, last) = (from.ToUniversalTime(), to.ToUniversalTime().AddDays(1));
                events = events.Where(e => e.ReceivedAt >= first && e.ReceivedAt <= last);
            }
            suspect.UnionWith(await events.Select(e => e.Number).Distinct().Take(MostMeters).ToListAsync());
            if (suspect.Count >= MostMeters) break;
        }
        var found = new List<MisplacedMeter>();
        var begin = moments[0].From - MeterPlaces.Before;
        foreach (var numbers in suspect.Chunk(500))
        {
            var points = await db.MeteringPoints.AsNoTracking().Where(p => numbers.Contains(p.Number)).Select(p => new { p.Number, p.Station, p.LowFeeder }).ToListAsync();
            var off = (await db.MeterEvents.AsNoTracking().Where(e => numbers.Contains(e.Number) && e.Signal == MeterSignal.PowerOff && e.At >= begin).Select(e => new { e.Number, e.At }).ToListAsync()).ToLookup(e => e.Number, e => e.At);
            found.AddRange(points.Select(p => MeterPlaces.Judge(p.Number, p.Station, p.LowFeeder, [.. off[p.Number]], moments)).OfType<MisplacedMeter>());
        }
        return new(moments.Count, [.. found.GroupBy(f => (f.Station, f.LowFeeder, Places: string.Join("+", f.Places))).Select(g => new MisplacedGroup(g.Key.Station, g.Key.LowFeeder, g.First().Places, [.. g.OrderBy(m => m.Number)]))
            .OrderByDescending(g => g.Meters.Count).ThenBy(g => g.Station)], now);
    }

    public static IReadOnlyList<string> Why(MisplacedGroup g)
    {
        var m = g.Meters[0];
        List<string> why = [L($"U spisku su pod stanicom {g.Station}{(g.LowFeeder == "" ? "" : L($", izvod 0,4 kV {g.LowFeeder}"))}: {string.Join(", ", g.Meters.Take(5).Select(x => x.Number))}{(g.Meters.Count > 5 ? "…" : "")}"),
            L($"Brojilo {m.Number} je {m.Strange} puta javilo nestanak dok je {g.Station} imala napon.")];
        if (m.Silent > 0) why.Add(L($"Kada je {g.Station} ostala bez napona, {m.Silent} puta nije javilo ništa."));
        why.Add(g.Places.Count == 1 ? L($"U {m.Agree} prekida javilo se zajedno sa stanicom {g.Places[0]}.") : L($"U {m.Agree} prekida javilo se zajedno sa stanicama {string.Join(", ", g.Places)}. Po prekidima se ne vidi koja je od njih."));
        return why;
    }

    public static OrderInput Draft(MisplacedGroup g) => new()
    {
        Kind = OrderKind.Inspection, Element = g.Places[0], Title = OutageDesk.Clip(L($"Proveri na kojoj su stanici brojila iz spiska za {g.Station}: {g.Meters.Count}"), 200),
        Description = OutageDesk.Clip(string.Join(" ", Why(g)) + " " + L($"Brojila: {string.Join(", ", g.Meters.Select(m => m.Number))}"), 2000),
    };
}
