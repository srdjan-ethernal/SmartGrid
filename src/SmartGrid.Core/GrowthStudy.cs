namespace SmartGrid.Core;

/// <param name="Years">How far ahead.</param>
/// <param name="GrowthPercent">Yearly growth of the demand that is there now.</param>
/// <param name="ChargersPer100">New chargers for cars at home, a year, for every 100 customers of a station.</param>
/// <param name="ChargerKw">What a home charger adds at the peak of the evening, with all of them not charging at once.</param>
/// <param name="SolarPer100">New solar plants on roofs, a year, for every 100 customers of a station.</param>
/// <param name="SolarKwp">Installed power of one plant on a roof.</param>
public sealed record GrowthOptions(int Years = 10, double GrowthPercent = 1.5, double ChargersPer100 = 0.5, double ChargerKw = 2,
    double SolarPer100 = 1, double SolarKwp = 6);

/// <summary>A known new load, such as an approved request for connection, from the given year on.</summary>
/// <param name="Solar">A solar plant of <paramref name="Kw"/> approved power, rather than a load.</param>
public sealed record GrowthLoad(int Bus, double Kw, int Year = 1, string Name = "", bool Solar = false);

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
    /// <summary>The voltage of a station above its upper limit, when the sun gives more than is used around.</summary>
    HighVoltage,
}

/// <summary>An element that gets over its limit within the period, with the first year when it does.</summary>
/// <param name="Year">Calendar year; the present one when it is over the limit already.</param>
/// <param name="ValueThen">Loading in percent, or voltage in percent of the nominal one, in <paramref name="Year"/>.</param>
/// <param name="ValueLast">The same in the last year of the period.</param>
/// <param name="Summer">At noon of a quiet summer day, when the sun gives most and little is used, rather than at the peak of a winter evening.</param>
public sealed record GrowthLimit(GrowthLimitKind Kind, string Element, string Name, string Feeder, int Year, double ValueThen, double ValueLast, string Proposal,
    bool Summer = false);

/// <param name="MaxLoading">The highest loading of a section or a transformer of the medium voltage network, at the winter peak.</param>
/// <param name="MinVoltage">The lowest voltage of a station, in percent.</param>
/// <param name="SolarKwp">Installed in solar plants, on roofs and other.</param>
/// <param name="NoonKw">What the network takes from the substations at summer noon; less than zero when it gives back.</param>
/// <param name="NoonLoading">The highest loading of a section or a transformer then.</param>
/// <param name="MaxVoltage">The highest voltage of a station then, in percent.</param>
public sealed record GrowthYear(int Year, double PeakKw, double MaxLoading, double MinVoltage, int Limits,
    double SolarKwp = 0, double NoonKw = 0, double NoonLoading = 0, double MaxVoltage = 100);

public sealed record GrowthResult(DateTime From, GrowthOptions Options, int Known, double KnownKw, IReadOnlyList<GrowthYear> Years, IReadOnlyList<GrowthLimit> Limits)
{
    /// <summary>Limits that the network gets over within the period, but not now.</summary>
    public IEnumerable<GrowthLimit> Future => Limits.Where(l => l.Year > From.Year);
    /// <summary>Approved power of known solar plants.</summary>
    public double KnownSolarKw { get; init; }
}

/// <summary>
/// The network as it normally stands, year after year, at two moments. At the peak of a winter working day what is used now grows
/// by a share, homes add chargers for cars, and known new loads come on in their year; solar plants give nothing then. At noon of a
/// quiet summer day under a clear sky, roofs get solar plants, known plants come on, and little is used: the current may go back
/// to the substation and the voltage up. Regulators settle as they would. Each limit is reported once, in the first year it is
/// exceeded, with what would help.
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
        var years = new List<GrowthYear>();
        var feederOf = model.Buses.Select(b => topology.NodeFeeder[b.Index]).ToArray();
        string Feeder(int node) => topology.NodeFeeder[node] is >= 0 and var f ? model.Feeders[f].Id : "";

        // The longest day, at the hour the sun is highest.
        var noon = new DateTime(from.Year, 6, 21).AddHours(Demand.SolarNoonHour);
        var sun = Demand.SolarFactor(noon);
        var first = new Dictionary<(GrowthLimitKind, string, bool), GrowthLimit>();
        var last = new Dictionary<(GrowthLimitKind, string, bool), double>();

        for (var y = 0; y <= options.Years; y++)
        {
            var year = from.Year + y;
            var growth = Math.Pow(1 + options.GrowthPercent / 100, y);
            double Extra(Bus b) => b.Customers / 100.0 * options.ChargersPer100 * y * options.ChargerKw + known.Where(k => !k.Solar && k.Bus == b.Index && k.Year <= y).Sum(k => k.Kw);
            double Roofs(Bus b) => b.Customers / 100.0 * options.SolarPer100 * y * options.SolarKwp;
            double Plants(Bus b) => known.Where(k => k.Solar && k.Bus == b.Index && k.Year <= y).Sum(k => k.Kw);
            var worst = new Dictionary<(GrowthLimitKind, string, bool), (double Value, string Name, string Feeder)>();
            var peak = 0.0;
            foreach (var time in times)
            {
                var loads = PlantStudy.Loads(model, b => model.Buses[b].IsSource ? 0 : PlantStudy.UsualKw(model.Buses[b], time) * growth + Extra(model.Buses[b]), _ => 0);
                peak = Math.Max(peak, model.Buses.Where(b => !b.IsSource).Sum(b => loads.Kw[b.Index]));
                Check(loads, summer: false);
            }
            // Cars are not charged at home at noon. Plants give what the sun allows, no more than they are approved for.
            var used = PlantStudy.Loads(model, b => model.Buses[b].IsSource ? 0 : PlantStudy.UsualKw(model.Buses[b], noon) * PlantStudy.QuietDay * growth,
                b => (model.Buses[b].PvKwp + Roofs(model.Buses[b])) * sun + model.PlantsAt(b).Sum(p => p.PossibleKw(sun)) + Math.Min(Plants(model.Buses[b]), Plants(model.Buses[b]) * sun / 0.85));
            var noonKw = model.Buses.Where(b => !b.IsSource).Sum(b => used.Kw[b.Index]);
            Check(used, summer: true);

            foreach (var ((kind, id, summer), (value, name, feeder)) in worst)
            {
                last[(kind, id, summer)] = value;
                if (!first.ContainsKey((kind, id, summer)) && Over(kind, value)) first[(kind, id, summer)] = new(kind, id, name, feeder, year, value, value, Proposal(kind, summer), summer);
            }
            double Most(bool summer, params GrowthLimitKind[] kinds) => worst.Where(w => w.Key.Item3 == summer && kinds.Contains(w.Key.Item1)).Select(w => w.Value.Value).DefaultIfEmpty(0).Max();
            var low = worst.Where(w => w.Key.Item1 == GrowthLimitKind.Voltage).Select(w => w.Value.Value).DefaultIfEmpty(100).Min();
            var solarKwp = model.Buses.Sum(b => b.PvKwp + Roofs(b) + Plants(b)) + model.Plants.Sum(p => p.Kwp);
            years.Add(new(year, peak, Most(false, GrowthLimitKind.Section, GrowthLimitKind.Transformer), low, worst.Count(w => Over(w.Key.Item1, w.Value.Value)),
                solarKwp, noonKw, Most(true, GrowthLimitKind.Section, GrowthLimitKind.Transformer), Most(true, GrowthLimitKind.HighVoltage) is > 0 and var high ? high : 100));

            void Check(BusLoads loads, bool summer)
            {
                var limits = new PlanLimits(model, topology, conditions with { Loads = loads });
                var taps = limits.Settle(model, topology, limits.Loads, all);
                var flow = PowerFlow.Solve(model, topology, limits.Loads, taps);
                foreach (var br in model.Branches.Where(b => !b.Coupler && topology.IsLive(model.BranchNode(b.Index))))
                    Note(GrowthLimitKind.Section, br.Id, L($"deonica {br.Id}"), Feeder(model.BranchNode(br.Index)), flow.LoadingPercent[br.Index], above: true);
                foreach (var s in model.Substations.Where(s => flow.SubstationConverged[s.Index]))
                    Note(GrowthLimitKind.Transformer, model.Buses[s.Bus].Id, L($"transformator {s.Name}"), "", flow.SubstationLoadingPercent[s.Index], above: true);
                foreach (var b in model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && !double.IsNaN(flow.VoltagePu[b.Index])))
                    if (summer) Note(GrowthLimitKind.HighVoltage, b.Id, $"{b.Id} {b.Name}", Feeder(b.Index), flow.VoltagePu[b.Index] * 100, above: true);
                    else Note(GrowthLimitKind.Voltage, b.Id, $"{b.Id} {b.Name}", Feeder(b.Index), flow.VoltagePu[b.Index] * 100, above: false);
                if (model.Supply is { } net && conditions is { SupplyClosed: { } closed, SupplyTaps: { } supplyTaps })
                {
                    var (kw, kvar) = SupplyFlow.Demand(model, flow);
                    var supply = new SupplySolver(model).Solve(closed, supplyTaps, kw, kvar);
                    if (supply.Converged)
                        foreach (var e in net.Elements.Where(e => e.Kind is SupplyKind.Line or SupplyKind.Transformer))
                            Note(GrowthLimitKind.Supply, e.Id, e.Kind == SupplyKind.Line ? L($"vod {e.Id}") : L($"transformator {e.Id}"), "", supply.LoadingPercent[e.Index], above: true);
                }

                void Note(GrowthLimitKind kind, string id, string name, string feeder, double value, bool above)
                {
                    if (double.IsNaN(value)) return;
                    if (!worst.TryGetValue((kind, id, summer), out var old) || (above ? value > old.Value : value < old.Value)) worst[(kind, id, summer)] = (value, name, feeder);
                }
            }
        }
        var found = first.Values.Select(l => l with { ValueLast = last[(l.Kind, l.Element, l.Summer)] })
            .OrderBy(l => l.Year).ThenBy(l => l.Summer).ThenBy(l => l.Kind).ThenByDescending(l => l.Kind == GrowthLimitKind.Voltage ? -l.ValueLast : l.ValueLast).ToList();
        return new(from, options, known.Count, known.Where(k => !k.Solar).Sum(k => k.Kw), years, found) { KnownSolarKw = known.Where(k => k.Solar).Sum(k => k.Kw) };
    }

    public static bool Over(GrowthLimitKind kind, double value) => kind switch
    {
        GrowthLimitKind.Voltage => value < LoadStudy.MinVoltagePu * 100,
        GrowthLimitKind.HighVoltage => value > PlantStudy.MaxVoltagePu * 100,
        _ => value > LoadStudy.MaxLoadingPercent,
    };

    public static string Proposal(GrowthLimitKind kind, bool summer = false) => (kind, summer) switch
    {
        (GrowthLimitKind.Section, false) => L("jači presek ili prebacivanje dela izvoda na susedni"),
        (GrowthLimitKind.Section, true) => L("ograničenje snage solara u podne, jači presek ili prebacivanje dela izvoda na susedni"),
        (GrowthLimitKind.Transformer, false) => L("veći transformator ili prebacivanje izvoda na susednu stanicu"),
        (GrowthLimitKind.Transformer, true) => L("ograničenje snage solara u podne ili veći transformator"),
        (GrowthLimitKind.Voltage, _) => L("regulator napona, kondenzator ili kraći put napajanja"),
        (GrowthLimitKind.HighVoltage, _) => L("invertori koji drže napon jalovom snagom, ograničenje snage solara ili regulator napona"),
        (_, false) => L("pojačanje voda ili transformatora 110 ili 35 kV"),
        _ => L("ograničenje snage solara u podne ili pojačanje voda ili transformatora 110 ili 35 kV"),
    };
}
