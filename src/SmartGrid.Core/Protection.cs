using System.Numerics;
using System.Text.Json.Serialization;

namespace SmartGrid.Core;

/// <summary>Overcurrent protection of a circuit breaker, in primary amperes. Both stages wait a fixed time.</summary>
/// <param name="PickupA">I&gt;. Any current above it is a fault, also when it is only load.</param>
/// <param name="TimeS">t&gt;.</param>
/// <param name="HighA">I&gt;&gt;, null when the stage is not used.</param>
/// <param name="HighTimeS">t&gt;&gt;.</param>
/// <param name="BreakingKa">The largest current that the breaker can interrupt, null when it is not known.</param>
/// <param name="Group2">
/// The second settings group of the relay, usually made for the feeder supplied from its reserve. Its own
/// <see cref="BreakingKa"/> and <see cref="Group2"/> mean nothing. Null when the relay has only one.
/// </param>
public sealed record Protection(int Switch, double PickupA, double TimeS, double? HighA = null, double HighTimeS = 0, double? BreakingKa = null, Protection? Group2 = null)
{
    /// <summary>The settings that the relay works with when the other group is on.</summary>
    [JsonIgnore]
    public Protection Other => Group2 is { } g ? g with { Switch = Switch, BreakingKa = BreakingKa, Group2 = this with { Group2 = null } } : this;

    [JsonIgnore]
    public string Text => $"I> {PickupA:0} A, t> {TimeS:0.0#} s" + (HighA is { } h ? $", I>> {h:0} A, t>> {HighTimeS:0.0#} s" : "");

    /// <summary>When the protection orders the breaker to open, null when it does not notice this current.</summary>
    public double? TripTime(double amps) => HighA is { } high && amps >= high ? Math.Min(HighTimeS, TimeS) : amps >= PickupA ? TimeS : null;
}

public enum ProtectionIssueKind
{
    /// <summary>A short circuit at the end of the guarded part would last until somebody notices it.</summary>
    Blind,
    /// <summary>It is seen, but with less to spare than usual.</summary>
    Weak,
    /// <summary>Load alone may trip the breaker.</summary>
    Load,
    /// <summary>The breaker cannot interrupt the current that may come.</summary>
    Breaking,
    /// <summary>A cable gets too hot before the breaker opens.</summary>
    Heat,
    /// <summary>The breaker above may open too, so more customers lose supply than necessary.</summary>
    Selectivity,
}

public sealed record ProtectionIssue(ProtectionIssueKind Kind, string Text)
{
    public bool Serious => Kind is ProtectionIssueKind.Blind or ProtectionIssueKind.Load or ProtectionIssueKind.Breaking;
}

/// <summary>One circuit breaker with the part of the network that it guards: up to the next breakers and the open ends.</summary>
/// <param name="LoadA">Highest expected load, not a fault.</param>
/// <param name="MaxA">The largest short circuit right behind the breaker.</param>
/// <param name="MinA">The smallest short circuit in the guarded part.</param>
/// <param name="MinAt">Where it is the smallest.</param>
public sealed record BreakerCheck(int Switch, string Id, string Feeder, Protection? Settings, double LoadA, double MaxA, double MinA, string MinAt,
    IReadOnlyList<ProtectionIssue> Issues)
{
    /// <summary>How many times the smallest short circuit exceeds the pickup current.</summary>
    public double? Sensitivity => Settings is { } s ? MinA / s.PickupA : null;
    /// <summary>The pickup current has to be above this one because of the load, and below <see cref="HighestPickup"/> to see every fault.</summary>
    public double LowestPickup => LoadA * ProtectionStudy.LoadMargin;
    public double HighestPickup => MinA / ProtectionStudy.WantedSensitivity;
}

/// <summary>Short circuit at one place of the guarded part.</summary>
/// <param name="TripAtMax">When the breaker opens for the largest current there, null when never.</param>
public sealed record FaultPoint(string Id, string Name, double MaxA, double MinA, double? TripAtMax, double? TripAtMin);

/// <summary>A feeder supplied as a whole from the other side of an open point, as after the loss of its own substation.</summary>
/// <param name="Lost">The feeder that has no supply of its own.</param>
/// <param name="Guard">The breaker for which the situation is the worst.</param>
/// <param name="LoadShare">Load against the pickup current.</param>
/// <param name="Fits">A plan may use it as far as the protection is concerned.</param>
public sealed record ReserveCheck(string Tie, string Lost, string Guard, double MinA, string MinAt, double Sensitivity, double LoadShare, bool Fits);

/// <summary>What a plan means for the protection of the feeders it touches.</summary>
/// <param name="Sensitivity">The worst one, null when no breaker there has known settings.</param>
/// <param name="Warnings">What is worse than it was before the plan.</param>
/// <param name="Unknown">Breakers whose settings nobody has entered.</param>
public sealed record ProtectionCheck(double? Sensitivity, string Breaker, string At, IReadOnlyList<string> Warnings, IReadOnlyList<string> Unknown);

/// <summary>Currents of a short circuit anywhere in the live network, and the breaker that has to interrupt it.</summary>
/// <param name="MaxA">Per node: three-phase, cold conductors. For a cable it is at its far end. Zero without supply.</param>
/// <param name="MinA">Per node: between two phases, conductors warm from the load.</param>
/// <param name="Guard">Per node: the nearest circuit breaker towards the substation, -1 when there is none.</param>
internal sealed record FaultCurrents(double[] MaxA, double[] MinA, int[] Guard);

/// <summary>
/// Short circuits in the medium-voltage network, after the method of IEC 60909 with the voltage factors 1.10 and 1.00.
/// Solar plants are left out: their inverters add little more than their rated current.
/// </summary>
public static class ProtectionStudy
{
    /// <summary>The smallest short circuit against the pickup current that is usually asked for. An assumption, the rules of the utility decide.</summary>
    public const double WantedSensitivity = 1.5;
    /// <summary>The same while a feeder is on its reserve. A plan never goes below it.</summary>
    public const double NeededSensitivity = 1.2;
    /// <summary>The pickup current against the highest load.</summary>
    public const double LoadMargin = 1.2;
    /// <summary>The breaker above waits this much longer.</summary>
    public const double SelectivityS = 0.3;

    private const double MaxFactor = 1.10, MinFactor = 1.00;
    /// <summary>Resistance of aluminium and copper at 90 °C against 20 °C, when the fault happens in a fully loaded cable.</summary>
    private const double WarmResistance = 1.28;
    /// <summary>The breaker itself needs this long after the order.</summary>
    private const double BreakerS = 0.1;
    private const double Tolerance = 1e-3;

    /// <summary>Per substation, everything in front of its medium-voltage busbar in ohms on the side of that busbar.</summary>
    /// <param name="supplyClosed">Positions in the 110 and 35 kV network, null for the normal ones.</param>
    internal static Complex[] Sources(GridModel model, bool[]? supplyClosed)
    {
        var above = model.Supply is null ? null : new SupplySolver(model).Impedances(supplyClosed ?? model.Supply.NormalState());
        return [.. model.Substations.Select(s =>
        {
            var kv = model.Kv(s.Bus);
            var source = above?[s.Index] is { } pu ? pu * (kv * kv / SupplySolver.BaseMva) : new Complex(0, s.SupplyMva > 0 ? kv * kv / s.SupplyMva : 0);
            return source + new Complex(0, s.ReactanceOhm(kv));
        })];
    }

    internal static FaultCurrents Currents(GridModel model, Topology topology, Complex[] sources)
    {
        var n = model.NodeCount;
        var (cold, warm, guard) = (new Complex[n], new Complex[n], new int[n]);
        var (max, min) = (new double[n], new double[n]);
        Array.Fill(guard, -1);
        foreach (var node in topology.Order)
        {
            var substation = topology.NodeSubstation[node];
            if (topology.ParentSwitch[node] is >= 0 and var sw)
            {
                var parent = model.OtherNode(sw, node);
                (cold[node], warm[node]) = (cold[parent], warm[parent]);
                guard[node] = model.Switches[sw].Kind == SwitchKind.CircuitBreaker ? sw : guard[parent];
                if (model.IsBranchNode(node))
                {
                    var b = model.Branches[model.BranchOfNode(node)];
                    var (r, x) = (b.Cable.ROhmPerKm * b.LengthKm, b.Cable.XOhmPerKm * b.LengthKm);
                    cold[node] += new Complex(r, x);
                    warm[node] += new Complex(r * WarmResistance, x);
                }
            }
            else cold[node] = warm[node] = sources[substation];
            var volts = model.Kv(model.Substations[substation].Bus) * 1000;
            max[node] = MaxFactor * volts / (Math.Sqrt(3) * cold[node].Magnitude);
            min[node] = MinFactor * volts / (2 * warm[node].Magnitude);
        }
        return new(max, min, guard);
    }

    /// <summary>Load of every breaker from the demand alone, without losses. Enough to compare with a protection setting.</summary>
    internal static Dictionary<int, double> LoadBehind(GridModel model, Topology topology, BusLoads loads)
    {
        var (kw, kvar) = (new double[model.NodeCount], new double[model.NodeCount]);
        var result = new Dictionary<int, double>();
        for (var i = topology.Order.Count - 1; i >= 0; i--)
        {
            var node = topology.Order[i];
            if (!model.IsBranchNode(node)) { kw[node] += loads.Kw[node]; kvar[node] += loads.Kvar[node]; }
            if (topology.ParentSwitch[node] is not (>= 0 and var sw)) continue;
            var parent = model.OtherNode(sw, node);
            kw[parent] += kw[node];
            kvar[parent] += kvar[node];
            if (model.Switches[sw].Kind == SwitchKind.CircuitBreaker)
                result[sw] = Math.Sqrt(kw[node] * kw[node] + kvar[node] * kvar[node]) / (Math.Sqrt(3) * model.Kv(model.Substations[topology.NodeSubstation[node]].Bus));
        }
        return result;
    }

    /// <summary>The node where the short circuit that the breaker has to see is the smallest. A station rather than the end of the cable that reaches it.</summary>
    internal static Dictionary<int, int> Weakest(Topology topology, FaultCurrents currents, Func<int, bool>? wanted = null)
    {
        var result = new Dictionary<int, int>();
        foreach (var n in topology.Order)
            if (currents.Guard[n] is >= 0 and var g && (wanted is null || wanted(n)) && (!result.TryGetValue(g, out var known) || currents.MinA[n] <= currents.MinA[known])) result[g] = n;
        return result;
    }

    /// <summary>What a plan may not make worse: the usual limits, or the normal state where that one is already past them.</summary>
    internal sealed class Baseline(GridModel model, BusLoads loads, Complex[] sources)
    {
        private Dictionary<int, (double Sensitivity, double Load)>? _normal;

        /// <returns>Least sensitivity, and most load against the pickup current.</returns>
        public (double Sensitivity, double Load) Of(int sw)
        {
            _normal ??= Create();
            return _normal.TryGetValue(sw, out var n) ? (Math.Min(NeededSensitivity, n.Sensitivity * (1 - Tolerance)), Math.Max(1 / LoadMargin, n.Load * 1.02))
                : (NeededSensitivity, 1 / LoadMargin);
        }

        private Dictionary<int, (double, double)> Create()
        {
            var normal = Topology.Trace(model, model.NormalState());
            var currents = Currents(model, normal, sources);
            var load = LoadBehind(model, normal, loads);
            return Weakest(normal, currents).Where(w => model.ProtectionOf(w.Key) is not null)
                .ToDictionary(w => w.Key, w => (currents.MinA[w.Value] / model.ProtectionOf(w.Key)!.PickupA, load.GetValueOrDefault(w.Key) / model.ProtectionOf(w.Key)!.PickupA));
        }
    }

    /// <summary>Everything that can be said about a breaker and the part it guards.</summary>
    /// <param name="load">Highest expected current of the breaker.</param>
    /// <param name="settings">Instead of the settings from the network, for trying something out.</param>
    internal static List<BreakerCheck> Check(GridModel model, Topology topology, FaultCurrents currents, Func<int, double> load, Func<int, bool>? wanted = null, Protection? settings = null)
    {
        Protection? Of(int sw) => settings?.Switch == sw ? settings : model.ProtectionOf(sw);
        var hottest = new Dictionary<int, (string Id, double Share)>();
        foreach (var node in topology.Order)
        {
            if (!model.IsBranchNode(node) || currents.Guard[node] is not (>= 0 and var g) || Of(g) is not { } p) continue;
            var b = model.Branches[model.BranchOfNode(node)];
            if (b.Cable.ShortTimeKa <= 0 || (wanted is not null && !wanted(g))) continue;
            var limit = Math.Pow(b.Cable.ShortTimeKa * 1000, 2);
            var most = currents.MaxA[model.OtherNode(topology.ParentSwitch[node], node)];
            // A current just below the fast stage lasts much longer, so it may heat the cable more than the largest one.
            foreach (var amps in p.HighA is { } high && high < most ? new[] { most, high * 0.999 } : [most])
                if (p.TripTime(amps) is { } time && amps * amps * (time + BreakerS) / limit is var share && share > 1 && share > hottest.GetValueOrDefault(g).Share) hottest[g] = (b.Id, share);
        }

        var result = new List<BreakerCheck>();
        foreach (var (sw, at) in Weakest(topology, currents).OrderBy(w => topology.NodeSubstation[w.Value]).ThenBy(w => w.Key))
        {
            if (wanted is not null && !wanted(sw)) continue;
            var s = model.Switches[sw];
            // The side that the supply comes from.
            var before = topology.ParentSwitch[s.Bus] == sw ? model.BranchNode(s.Branch) : s.Bus;
            var feeder = topology.NodeFeeder[model.OtherNode(sw, before)] is >= 0 and var f ? model.Feeders[f].Id : "";
            var (min, max, amps) = (currents.MinA[at], currents.MaxA[before], load(sw));
            var issues = new List<ProtectionIssue>();
            if (Of(sw) is { } p)
            {
                var place = NameOf(model, at);
                if (p.TripTime(min) is null) Add(ProtectionIssueKind.Blind, L($"Ne vidi najslabiji kratak spoj, kod {place}: struja je {min:0} A, a podešeno je {p.PickupA:0} A"));
                else if (min < WantedSensitivity * p.PickupA) Add(ProtectionIssueKind.Weak, L($"Mala rezerva za kratak spoj kod {place}: struja je samo {min / p.PickupA:0.00} puta veća od podešene"));
                if (amps > p.PickupA / LoadMargin) Add(ProtectionIssueKind.Load, L($"Očekivano opterećenje od {amps:0} A je {(amps >= p.PickupA ? L("iznad") : L("preblizu"))} podešenih {p.PickupA:0} A, pa prekidač može da ispadne bez kvara"));
                if (p.BreakingKa is { } breaking && max > breaking * 1000) Add(ProtectionIssueKind.Breaking, L($"Struja kratkog spoja može da bude {max / 1000:0.0} kA, a prekidač prekida do {breaking:0.0} kA"));
                if (hottest.TryGetValue(sw, out var hot)) Add(ProtectionIssueKind.Heat, L($"Vod deonice {hot.Id} bi se pri kratkom spoju zagrejao više nego što sme, {hot.Share:0.0} puta po energiji"));
                if (currents.Guard[before] is >= 0 and var above && Of(above) is { } u
                    && new[] { max, min }.Any(i => p.TripTime(i) is { } own && u.TripTime(i) is { } other && other < own + SelectivityS - Tolerance))
                    Add(ProtectionIssueKind.Selectivity, L($"Prekidač {model.Switches[above].Id} ispred njega ne čeka bar {SelectivityS:0.0} s duže, pa mogu da ispadnu oba"));
            }
            result.Add(new(sw, s.Id, feeder, Of(sw), amps, max, min, NameOf(model, at), issues));

            void Add(ProtectionIssueKind kind, string text) => issues.Add(new(kind, text));
        }
        return result;
    }

    /// <summary>Every breaker in the normal state of a network that does not work yet.</summary>
    public static IReadOnlyList<BreakerCheck> Normal(GridModel model, BusLoads loads)
    {
        var topology = Topology.Trace(model, model.NormalState());
        var load = LoadBehind(model, topology, loads);
        return Check(model, topology, Currents(model, topology, Sources(model, null)), sw => load.GetValueOrDefault(sw));
    }

    internal static string NameOf(GridModel model, int node) => model.IsBranchNode(node) ? L($"{model.Branches[model.BranchOfNode(node)].Id} (kraj deonice)") : model.Buses[node].Id;
}
