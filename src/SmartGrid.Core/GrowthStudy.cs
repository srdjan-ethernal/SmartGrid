namespace SmartGrid.Core;

/// <param name="Years">How far ahead.</param>
/// <param name="GrowthPercent">Yearly growth of the demand that is there now.</param>
/// <param name="ChargersPer100">New chargers for cars at home, a year, for every 100 customers of a station.</param>
/// <param name="ChargerKw">What a home charger adds at the peak of the evening, with all of them not charging at once.</param>
public sealed record GrowthOptions(int Years = 10, double GrowthPercent = 1.5, double ChargersPer100 = 0.5, double ChargerKw = 2);

/// <summary>A known new load, such as an approved request for connection, from the given year on.</summary>
public sealed record GrowthLoad(int Bus, double Kw, int Year = 1, string Name = "");

public enum GrowthLimitKind
{
    /// <summary>A cable or line section of the medium voltage network.</summary>
    Section,
    /// <summary>The transformer of a substation.</summary>
    Transformer,
    /// <summary>The voltage of a station.</summary>
    Voltage,
    /// <summary>A line or transformer of the 110 and 35 kV network.</summary>
    Supply,
}

/// <summary>An element that gets over its limit within the period, with the first year when it does.</summary>
/// <param name="Year">Calendar year; the present one when it is over the limit already.</param>
/// <param name="ValueThen">Loading in percent, or voltage in percent of the nominal one, in <paramref name="Year"/>.</param>
/// <param name="ValueLast">The same in the last year of the period.</param>
public sealed record GrowthLimit(GrowthLimitKind Kind, string Element, string Name, string Feeder, int Year, double ValueThen, double ValueLast, string Proposal);

/// <param name="MaxLoading">The highest loading of a section or a transformer of the medium voltage network.</param>
/// <param name="MinVoltage">The lowest voltage of a station, in percent.</param>
public sealed record GrowthYear(int Year, double PeakKw, double MaxLoading, double MinVoltage, int Limits);

public sealed record GrowthResult(DateTime From, GrowthOptions Options, int Known, double KnownKw, IReadOnlyList<GrowthYear> Years, IReadOnlyList<GrowthLimit> Limits)
{
    /// <summary>Limits that the network gets over within the period, but not now.</summary>
    public IEnumerable<GrowthLimit> Future => Limits.Where(l => l.Year > From.Year);
}

/// <summary>
/// The network as it normally stands, at the peak of a winter working day, year after year: what is used now grows by a share,
/// homes add chargers for cars, and known new loads come on in their year. Regulators settle as they would. Each limit is reported
/// once, in the first year it is exceeded, with what would help. Solar plants give nothing at that hour.
/// </summary>
public static class GrowthStudy
{
    public const int MaxYears = 20;
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public static GrowthResult Run(GridModel model, PlanConditions conditions, DateTime from, GrowthOptions options, IReadOnlyList<GrowthLoad> known)
    {
        var topology = Topology.Trace(model, model.NormalState());
        // Every substation at the moment it is loaded most: that is when its limits are nearest.
        var day = Enumerable.Range(0, 96).Select(i => LoadStudy.Midwinter + i * Interval).ToList();
        var times = model.Substations.Select(s => day.MaxBy(t => model.Buses.Where(b => topology.NodeSubstation[b.Index] == s.Index).Sum(b => PlantStudy.UsualKw(b, t))))
            .Distinct().Order().ToList();
        var all = Enumerable.Range(0, model.Substations.Count).ToArray();
        var first = new Dictionary<(GrowthLimitKind, string), GrowthLimit>();
        var last = new Dictionary<(GrowthLimitKind, string), double>();
        var years = new List<GrowthYear>();
        var feederOf = model.Buses.Select(b => topology.NodeFeeder[b.Index]).ToArray();
        string Feeder(int node) => topology.NodeFeeder[node] is >= 0 and var f ? model.Feeders[f].Id : "";

        for (var y = 0; y <= options.Years; y++)
        {
            var year = from.Year + y;
            var growth = Math.Pow(1 + options.GrowthPercent / 100, y);
            double Extra(Bus b) => b.Customers / 100.0 * options.ChargersPer100 * y * options.ChargerKw + known.Where(k => k.Bus == b.Index && k.Year <= y).Sum(k => k.Kw);
            var worst = new Dictionary<(GrowthLimitKind, string), (double Value, string Name, string Feeder)>();
            var (peak, maxLoading, minVoltage) = (0.0, 0.0, double.MaxValue);
            foreach (var time in times)
            {
                var loads = PlantStudy.Loads(model, b => model.Buses[b].IsSource ? 0 : PlantStudy.UsualKw(model.Buses[b], time) * growth + Extra(model.Buses[b]), _ => 0);
                var limits = new PlanLimits(model, topology, conditions with { Loads = loads });
                var taps = limits.Settle(model, topology, limits.Loads, all);
                var flow = PowerFlow.Solve(model, topology, limits.Loads, taps);
                peak = Math.Max(peak, model.Buses.Where(b => !b.IsSource).Sum(b => loads.Kw[b.Index]));
                foreach (var br in model.Branches.Where(b => !b.Coupler && topology.IsLive(model.BranchNode(b.Index))))
                    Note(GrowthLimitKind.Section, br.Id, $"deonica {br.Id}", Feeder(model.BranchNode(br.Index)), flow.LoadingPercent[br.Index], above: true);
                foreach (var s in model.Substations.Where(s => flow.SubstationConverged[s.Index]))
                    Note(GrowthLimitKind.Transformer, model.Buses[s.Bus].Id, $"transformator {s.Name}", "", flow.SubstationLoadingPercent[s.Index], above: true);
                foreach (var b in model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && !double.IsNaN(flow.VoltagePu[b.Index])))
                    Note(GrowthLimitKind.Voltage, b.Id, $"{b.Id} {b.Name}", Feeder(b.Index), flow.VoltagePu[b.Index] * 100, above: false);
                if (model.Supply is { } net && conditions is { SupplyClosed: { } closed, SupplyTaps: { } supplyTaps })
                {
                    var (kw, kvar) = SupplyFlow.Demand(model, flow);
                    var supply = new SupplySolver(model).Solve(closed, supplyTaps, kw, kvar);
                    if (supply.Converged)
                        foreach (var e in net.Elements.Where(e => e.Kind is SupplyKind.Line or SupplyKind.Transformer))
                            Note(GrowthLimitKind.Supply, e.Id, e.Kind == SupplyKind.Line ? $"vod {e.Id}" : $"transformator {e.Id}", "", supply.LoadingPercent[e.Index], above: true);
                }
            }
            foreach (var ((kind, id), (value, name, feeder)) in worst)
            {
                if (kind == GrowthLimitKind.Voltage) minVoltage = Math.Min(minVoltage, value);
                else if (kind != GrowthLimitKind.Supply) maxLoading = Math.Max(maxLoading, value);
                last[(kind, id)] = value;
                if (!first.ContainsKey((kind, id)) && Over(kind, value)) first[(kind, id)] = new(kind, id, name, feeder, year, value, value, Proposal(kind));
            }
            years.Add(new(year, peak, maxLoading, minVoltage == double.MaxValue ? 100 : minVoltage, worst.Count(w => Over(w.Key.Item1, w.Value.Value))));

            void Note(GrowthLimitKind kind, string id, string name, string feeder, double value, bool above)
            {
                if (double.IsNaN(value)) return;
                if (!worst.TryGetValue((kind, id), out var old) || (above ? value > old.Value : value < old.Value)) worst[(kind, id)] = (value, name, feeder);
            }
        }
        var found = first.Values.Select(l => l with { ValueLast = last[(l.Kind, l.Element)] })
            .OrderBy(l => l.Year).ThenBy(l => l.Kind).ThenByDescending(l => l.Kind == GrowthLimitKind.Voltage ? -l.ValueLast : l.ValueLast).ToList();
        return new(from, options, known.Count, known.Sum(k => k.Kw), years, found);
    }

    public static bool Over(GrowthLimitKind kind, double value) =>
        kind == GrowthLimitKind.Voltage ? value < LoadStudy.MinVoltagePu * 100 : value > LoadStudy.MaxLoadingPercent;

    public static string Proposal(GrowthLimitKind kind) => kind switch
    {
        GrowthLimitKind.Section => "jači presek ili prebacivanje dela izvoda na susedni",
        GrowthLimitKind.Transformer => "veći transformator ili prebacivanje izvoda na susednu stanicu",
        GrowthLimitKind.Voltage => "regulator napona, kondenzator ili kraći put napajanja",
        _ => "pojačanje voda ili transformatora 110 ili 35 kV",
    };
}
