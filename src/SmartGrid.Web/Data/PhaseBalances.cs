using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>A station with uneven phases, with the order already sent to even them out.</summary>
public sealed record PhaseStationView(Bus Station, PhaseStation Study, int? Sent);

/// <param name="Points">Metering points in the network, and those of them whose phase is known.</param>
/// <param name="Studied">Stations with enough points of known phase to be judged.</param>
public sealed record PhaseBalanceView(DateTime From, DateTime To, bool Probe, int Points, int WithPhase, int Studied, IReadOnlyList<PhaseStationView> Stations)
{
    /// <summary>When it was calculated, local time.</summary>
    public DateTime At { get; init; } = DateTime.Now;
}

/// <summary>Uneven phases of the 0.4 kV networks of the stations, from the daily energy of the meters and the phase of each point.</summary>
public static class PhaseBalances
{
    /// <summary>The period of the energy, in days before the present day of the grid.</summary>
    public const int Days = 30;
    /// <summary>A point with fewer days of energy in the period is left out.</summary>
    public const int LeastDays = 10;
    public const int MaxShown = 300;
    /// <summary>Title of an order to move points to other phases, followed by the station.</summary>
    public const string Title = "Prebacivanje faza";

    public static async Task<PhaseBalanceView> ViewAsync(DmsDb db, GridEngine engine)
    {
        var to = engine.Snapshot.Time.Date;
        var from = to.AddDays(-Days);
        var useProbe = engine.Scope != "live" && !await db.MeterDays.AnyAsync(d => d.Day >= from && d.Day < to && !d.Probe);
        var energy = await db.MeterDays.AsNoTracking().Where(d => d.Day >= from && d.Day < to && d.Probe == useProbe).GroupBy(d => d.Number)
            .Select(g => new { Number = g.Key, Station = g.Max(d => d.Station) ?? "", Kwh = g.Sum(d => d.Kwh), Days = g.Count() }).ToListAsync();
        var probe = useProbe && energy.Count > 0;
        var buses = engine.Model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);

        var points = new Dictionary<string, List<PhasePoint>>(StringComparer.OrdinalIgnoreCase);
        int total, withPhase;
        if (probe)
        {
            // In a simulation the made up points get made up phases: most stations fairly even, every fourth one leaning on a phase.
            foreach (var station in energy.Where(e => e.Days >= LeastDays).GroupBy(e => e.Station, StringComparer.OrdinalIgnoreCase))
            {
                var used = station.Select(e => (e.Number, Kwh: e.Kwh / e.Days * Days)).ToList();
                var phases = ProbePhases(station.Key, used);
                foreach (var (number, kwh) in used) Add(station.Key, new(number, "", phases[number], kwh));
            }
            (total, withPhase) = (points.Values.Sum(p => p.Count), points.Values.Sum(p => p.Count));
        }
        else
        {
            var used = energy.Where(e => e.Days >= LeastDays).ToDictionary(e => e.Number, e => e.Kwh / e.Days * Days, StringComparer.OrdinalIgnoreCase);
            var registered = await db.MeteringPoints.AsNoTracking().Select(p => new { p.Number, p.Station, p.LowFeeder, p.Phase }).ToListAsync();
            (total, withPhase) = (registered.Count, registered.Count(p => p.Phase != ""));
            foreach (var p in registered)
                if (used.TryGetValue(p.Number, out var kwh)) Add(p.Station, new(p.Number, p.LowFeeder, PhaseBalance.Parse(p.Phase), kwh));
        }

        var sent = await SentAsync(db, engine.Scope);
        var studied = 0;
        var shown = new List<PhaseStationView>();
        foreach (var (station, list) in points)
        {
            if (!buses.TryGetValue(station, out var bus) || PhaseBalance.Study(bus.Id, list, Days) is not { } study) continue;
            studied++;
            if (study.Unbalance >= PhaseBalance.Shown) shown.Add(new(bus, study, sent.TryGetValue(bus.Id, out var id) ? id : null));
        }
        return new(from, to, probe, total, withPhase, studied,
            [.. shown.OrderByDescending(s => s.Study.Unbalance * Math.Sqrt(s.Study.TotalKwhPerDay)).Take(MaxShown)]);

        void Add(string station, PhasePoint point)
        {
            if (!points.TryGetValue(station, out var list)) points[station] = list = [];
            list.Add(point);
        }
    }

    /// <summary>
    /// Made up phases of a station's points: dealt from the largest use down as L1, L2, L3, L3, L2, L1, which comes out even,
    /// or, in every fourth station, every other point on the same phase, which leans on it.
    /// </summary>
    public static Dictionary<string, MeterPhase> ProbePhases(string station, IReadOnlyList<(string Number, double Kwh)> points)
    {
        var s = Hash(station);
        var (lean, favoured) = (s % 4 == 0, (int)(s / 4 % 3));
        var result = new Dictionary<string, MeterPhase>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        foreach (var (number, _) in points.OrderByDescending(p => p.Kwh).ThenBy(p => p.Number, StringComparer.Ordinal))
        {
            var even = i % 6 is var k && k < 3 ? k : 5 - k;
            var phase = lean ? (i % 2 == 0 ? favoured : (favoured + 1 + i / 2 % 2) % 3) : even;
            result[number] = (MeterPhase)(phase + 1);
            i++;
        }
        return result;
    }

    /// <summary>The same in every run, unlike <see cref="string.GetHashCode()"/>.</summary>
    private static uint Hash(string text)
    {
        var h = 2166136261u;
        foreach (var c in text) h = (h ^ c) * 16777619u;
        return h;
    }

    /// <summary>Open orders to move points to other phases, by station.</summary>
    public static async Task<Dictionary<string, int>> SentAsync(DmsDb db, string scope)
    {
        var titles = new[] { Title, L(Title) }.Distinct().ToArray();
        var open = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Kind == OrderKind.Maintenance && o.Status != OrderStatus.Done
            && o.Status != OrderStatus.Cancelled && (o.Title.StartsWith(titles[0]) || o.Title.StartsWith(titles[titles.Length - 1]))).Select(o => new { o.Id, o.Element }).ToListAsync();
        return open.GroupBy(o => o.Element, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(o => o.Id), StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Calculated once for the present day of the grid and kept, as the check of the meters.</summary>
public sealed class PhaseBalanceCache(IDbContextFactory<DmsDb> factory)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PhaseBalanceView> _views = new();
    private readonly SemaphoreSlim _one = new(1, 1);

    private static string Key(GridEngine engine) => $"{engine.Scope}|{MeterReadings.HistoryKey(engine)}";

    /// <summary>Calculated for the present day of the grid.</summary>
    public bool Fresh(GridEngine engine) => _views.TryGetValue(Key(engine), out var v) && v.To == engine.Snapshot.Time.Date;

    public async Task<PhaseBalanceView> GetAsync(GridEngine engine, bool again = false)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (again || !_views.TryGetValue(Key(engine), out var known) || known.To != engine.Snapshot.Time.Date)
        {
            await _one.WaitAsync();
            try { _views[Key(engine)] = await PhaseBalances.ViewAsync(db, engine); }
            finally { _one.Release(); }
        }
        var view = _views[Key(engine)];
        var sent = await PhaseBalances.SentAsync(db, engine.Scope);
        return view with { Stations = [.. view.Stations.Select(s => s with { Sent = sent.TryGetValue(s.Station.Id, out var id) ? id : null })] };
    }

    public void Forget(GridEngine engine) => _views.TryRemove(Key(engine), out _);
}

public sealed class PhaseBalanceDesk(AccessGuard guard, GridEngine engine, PhaseBalanceCache cache, WorkOrders orders)
{
    public async Task<PhaseBalanceView?> ViewAsync(bool again = false)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        return await cache.GetAsync(engine, again);
    }

    /// <summary>Opens an order for a crew to connect the proposed points to other phases, one per station.</summary>
    public async Task<CommandResult> SendAsync(PhaseStationView station)
    {
        if (station.Sent is { } id) return new(false, L($"Za ovu stanicu već postoji nalog {id}."));
        if (station.Study.Moves.Count == 0) return new(false, L("Za ovu stanicu nema predloga za prebacivanje."));
        var s = station.Study;
        var moves = string.Join("; ", s.Moves.Select(m => m.Feeder == ""
            ? L($"{m.Number}: {PhaseBalance.Text(m.From)} → {PhaseBalance.Text(m.To)}")
            : L($"{m.Number} (izvod {m.Feeder}): {PhaseBalance.Text(m.From)} → {PhaseBalance.Text(m.To)}")));
        var result = await orders.CreateAsync(new OrderInput
        {
            Kind = OrderKind.Maintenance, Priority = s.Unbalance >= PhaseBalance.High ? OrderPriority.Normal : OrderPriority.Low, Element = station.Station.Id,
            Title = $"{L(PhaseBalances.Title)} {station.Station.Id}",
            Description = L($"Faze niskog napona stanice {station.Station.Id} {station.Station.Name} su neravnomerno opterećene: L1 {s.KwhPerDay[0]:0} kWh/dan, L2 {s.KwhPerDay[1]:0}, L3 {s.KwhPerDay[2]:0}, neravnoteža {s.Unbalance:0}%. Prebaci merna mesta: {moves}. Posle toga neravnoteža treba da bude oko {s.After:0}%. Pre prebacivanja izmeri struje faza na stanici i upiši stvarnu fazu u spisak mernih mesta."),
        });
        cache.Forget(engine);
        return new(result.Ok, result.Ok ? L($"Otvoren je nalog {result.Id} za prebacivanje faza na stanici {station.Station.Id}.") : result.Message);
    }
}
