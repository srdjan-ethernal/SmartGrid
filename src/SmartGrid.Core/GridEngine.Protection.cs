using System.Numerics;

namespace SmartGrid.Core;

// Protection of the medium-voltage feeders. The system never changes a setting. It says when the switching has brought
// the network into a state for which the settings are not made.
public sealed partial class GridEngine
{
    private bool[]? _faultPositions;
    private Complex[]? _faultSources;
    /// <summary>What the breakers see in the present and in the normal state. Follows the positions, not the loads.</summary>
    private (Topology Topology, Complex[] Sources, Dictionary<int, (double Amps, int Node)> Now, Dictionary<int, double> Normal)? _guarded;

    private Complex[] FaultSources()
    {
        if (_faultSources is null || !_supplyClosed.AsSpan().SequenceEqual(_faultPositions))
            (_faultPositions, _faultSources) = ([.. _supplyClosed], ProtectionStudy.Sources(Model, Model.Supply is null ? null : _supplyClosed));
        return _faultSources;
    }

    private void ProtectionAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (Model.Protections.Count == 0) return;
        GroupAlarms(current);
        var sources = FaultSources();
        if (_guarded is not { } guarded || guarded.Topology != _topology || guarded.Sources != sources)
        {
            var normal = NormalCurrents();
            var currents = ProtectionStudy.Currents(Model, _topology, sources);
            // In a loop the current divides, so what is calculated along one path would be wrong.
            var weakest = ProtectionStudy.Weakest(_topology, currents, n => !_topology.Loops.Contains(_topology.NodeSubstation[n]));
            _guarded = guarded = (_topology, sources, weakest.ToDictionary(w => w.Key, w => (currents.MinA[w.Value], w.Value)), normal);
        }
        foreach (var p in Guarded.Protections)
        {
            if (!guarded.Now.TryGetValue(p.Switch, out var weakest)) continue;
            var id = Model.Switches[p.Switch].Id;
            var ratio = weakest.Amps / p.PickupA;
            // What is like that in the normal state is written on the page. An alarm that never ends teaches nobody anything.
            if (ratio < Math.Min(ProtectionStudy.NeededSensitivity, guarded.Normal.GetValueOrDefault(p.Switch, double.MaxValue) / p.PickupA * 0.999))
                current[$"blind:{id}"] = (ratio < 1 ? Severity.Critical : Severity.Warning, ratio < 1
                    ? L($"Zaštita {id} ne vidi kratak spoj kod {ProtectionStudy.NameOf(Model, weakest.Node)}: {weakest.Amps:0} A, a podešeno je {p.PickupA:0} A")
                    : L($"Zaštita {id} jedva vidi kratak spoj kod {ProtectionStudy.NameOf(Model, weakest.Node)}: {weakest.Amps:0} A, a podešeno je {p.PickupA:0} A"));
            var cable = Model.Switches[p.Switch].Branch;
            var load = (_field?.CurrentA[cable] ?? _flow.CurrentA[cable]) / p.PickupA * 100;
            if (load >= 100 / ProtectionStudy.LoadMargin - 3)
                LimitAlarm(current, $"pickup:{id}", load, 100 / ProtectionStudy.LoadMargin, 95, 3, L($"Opterećenje kroz {id} u odnosu na podešenje zaštite"));
        }

        Dictionary<int, double> NormalCurrents()
        {
            if (_guarded is { } known && known.Sources == sources) return known.Normal;
            _normal ??= Topology.Trace(Model, Model.NormalState());
            var currents = ProtectionStudy.Currents(Model, _normal, sources);
            return ProtectionStudy.Weakest(_normal, currents).ToDictionary(w => w.Key, w => currents.MinA[w.Value]);
        }
    }

    // ---- consequences of switching -----------------------------------------------------------------

    /// <summary>Breakers that guard the feeders at these nodes after a switching, with what is worse for them than before it.</summary>
    private static (List<BreakerCheck> Checks, List<string> Warnings) ProtectionAfter(GridModel model, Topology before, Topology after, IReadOnlyList<int> nodes, PlanLimits limits)
    {
        var feeders = nodes.Select(n => after.NodeFeeder[n]).Where(f => f >= 0).ToHashSet();
        var currents = ProtectionStudy.Currents(model, after, limits.Sources);
        var wanted = after.Order.Where(n => feeders.Contains(after.NodeFeeder[n])).Select(n => currents.Guard[n]).Where(g => g >= 0).ToHashSet();
        var load = ProtectionStudy.LoadBehind(model, after, limits.Loads);
        var checks = ProtectionStudy.Check(model, after, currents, sw => load.GetValueOrDefault(sw), wanted.Contains);
        var earlier = ProtectionStudy.LoadBehind(model, before, limits.Loads);
        var old = ProtectionStudy.Check(model, before, ProtectionStudy.Currents(model, before, limits.Sources), sw => earlier.GetValueOrDefault(sw), wanted.Contains)
            .ToDictionary(c => c.Switch, c => c.Issues.Select(i => i.Kind).ToHashSet());
        return (checks, [.. checks.SelectMany(c => c.Issues.Where(i => !old.TryGetValue(c.Switch, out var known) || !known.Contains(i.Kind)).Select(i => $"{c.Id}: {i.Text}"))]);
    }

    private static SwitchingPlan WithProtection(GridModel model, SwitchingPlan plan, bool[] closed, PlanLimits limits)
    {
        if (model.Protections.Count == 0 || plan.Steps.Count == 0 || plan.Kind == PlanKind.ReturnToNormal) return plan;
        var work = (bool[])closed.Clone();
        foreach (var step in plan.Steps) work[step.Switch] = step.Close;
        var (before, after) = (Topology.Trace(model, closed, plan.Substations), Topology.Trace(model, work, plan.Substations));
        int[] ends = [.. plan.Steps.SelectMany(s => new[] { model.Switches[s.Switch].Bus, model.BranchNode(model.Switches[s.Switch].Branch) }).Where(after.IsLive).Distinct()];
        if (ends.Length == 0) return plan;
        var (checks, warnings) = ProtectionAfter(model, before, after, ends, limits);
        var worst = checks.Where(c => c.Settings is not null).MinBy(c => c.Sensitivity);
        return plan with { Protection = new(worst?.Sensitivity, worst?.Id ?? "", worst?.MinAt ?? "", warnings, [.. checks.Where(c => c.Settings is null).Select(c => c.Id)]) };
    }

    /// <summary>What the dispatcher has to know about the protection before closing a switch by hand.</summary>
    private string? ProtectionWarning(Topology after, int sw, bool close)
    {
        if (!close || Model.Protections.Count == 0 || !after.IsRadial || !_topology.IsRadial) return null;
        int[] ends = [.. Ends(sw).Where(after.IsLive)];
        if (ends.Length == 0) return null;
        var (_, warnings) = ProtectionAfter(Guarded, _topology, after, ends, new PlanLimits(Model, _topology, Conditions()));
        return warnings.Count == 0 ? null : string.Join(". ", warnings) + ".";
    }

    // ---- studies ---------------------------------------------------------------------------------

    /// <param name="normal">The normal state instead of the present one.</param>
    private (Topology Topology, PlanLimits Limits, FaultCurrents Currents) ProtectionState(bool normal)
    {
        bool[] closed;
        int[]? sources;
        PlanConditions conditions;
        lock (_gate) (closed, sources, conditions) = (normal ? Model.NormalState() : (bool[])_closed.Clone(), normal ? null : _sources, Conditions(LongestForecast));
        if (normal) conditions = conditions with { SupplyClosed = Model.Supply?.NormalState() };
        var topology = Topology.Trace(Model, closed, sources);
        var limits = new PlanLimits(Model, topology, conditions);
        return (topology, limits, ProtectionStudy.Currents(Model, topology, limits.Sources));
    }

    /// <summary>
    /// Where on the feeder a fault gave the measured current, in the normal state of the network, with the part that the system
    /// isolated after a fault of this feeder marked. See <see cref="FaultLocator"/>.
    /// </summary>
    public FaultLocation? LocateFault(int feeder, double amps, FaultType type)
    {
        var topology = Topology.Trace(Model, Model.NormalState());
        var sources = FaultLocator.Sources(Model);
        var head = Model.Feeders[feeder].HeadSwitch;
        var zone = Snapshot.Faults.Where(f => f.TrippedBreaker == head).SelectMany(f => f.Nodes).ToHashSet();
        return FaultLocator.Locate(Model, topology, sources, feeder, amps, type, zone, LocationFactor(feeder));
    }

    private IReadOnlyDictionary<int, double> _locationFactors = new Dictionary<int, double>();

    /// <summary>By feeder, where the crews found the faults against the calculation; a feeder left out is calculated as it is.</summary>
    public void SetLocationFactors(IReadOnlyDictionary<int, double> byFeeder) => _locationFactors = new Dictionary<int, double>(byFeeder);

    public double LocationFactor(int feeder) => _locationFactors.TryGetValue(feeder, out var f) ? f : 1;

    private readonly Dictionary<int, PinnedFault> _faultPlaces = [];

    /// <summary>
    /// Where the fault of this feeder is, from the current measured by its protection and the zone that the indicators left.
    /// When that is one section, the place is kept with the fault, shown on the map and offered for a work order.
    /// </summary>
    /// <param name="occurredNear">When the protection saw the fault; the fault of the feeder nearest to it is taken. Null for the latest.</param>
    public PinnedFault? PinpointFault(int feeder, double amps, FaultType type, string source, DateTime? occurredNear = null)
    {
        var head = Model.Feeders[feeder].HeadSwitch;
        var faults = Snapshot.Faults.Where(f => f.TrippedBreaker == head).ToList();
        if (faults.Count == 0) return null;
        var fault = occurredNear is { } near ? faults.MinBy(f => Math.Abs((f.OccurredAt - near).TotalMinutes))! : faults[^1];
        if (LocateFault(feeder, amps, type) is not { } location) return null;
        if (FaultPinpoint.Place(Model, location, fault.Id, fault.Nodes, source, Snapshot.Time) is not { } place) return null;
        lock (_gate)
        {
            if (_faultPlaces.TryGetValue(fault.Id, out var old) && old.Branch == place.Branch) return old;
            _faultPlaces[fault.Id] = place;
            _revision++;
            Log("FLISR", L($"Mesto kvara po {source} i indikatorima: {place.Text}{(place.Sure ? "" : L(" (u opsegu greške proračuna)"))}."), Severity.Warning);
            UpdateAlarms();
            Snapshot = BuildSnapshot();
        }
        Publish();
        return place;
    }

    private Dictionary<int, PinnedFault> FaultPlaces()
    {
        foreach (var id in _faultPlaces.Keys.Where(id => _faults.All(f => f.Id != id)).ToList()) _faultPlaces.Remove(id);
        return new(_faultPlaces);
    }

    /// <summary>
    /// What the protection would have measured for a fault of the simulation, with an error of a few percent, so that the location
    /// can be tried. Null in real work, where the current comes from the protection.
    /// </summary>
    public double? SimulatedFaultCurrent(Fault fault, FaultType type)
    {
        if (IsLive) return null;
        var amps = FaultLocator.Current(Model, Topology.Trace(Model, Model.NormalState()), FaultLocator.Sources(Model), fault.Branch, type);
        return amps * (1 + 0.04 * Math.Sin(fault.Id * 7.3));
    }

    /// <summary>Which feeders to switch off for the power the transmission operator asked to lower. See <see cref="LoadShedding"/>.</summary>
    public ShedPlan PlanLoadShedding(double wantedKw, IReadOnlySet<string> keyStations, int hours, int slotMinutes)
    {
        var s = Snapshot;
        var busy = s.Faults.Select(f => Model.FeederOfHead(f.TrippedBreaker)).Where(f => f >= 0).ToHashSet();
        var from = s.Time.AddMinutes(15 - s.Time.Minute % 15).AddSeconds(-s.Time.Second);
        return LoadShedding.Plan(Model, s.Topology, s.Flow.FeederKw, wantedKw, keyStations, busy, from, hours, slotMinutes, s.IsRemote);
    }

    /// <summary>Every circuit breaker that guards something, with the load expected in the next 24 hours.</summary>
    public IReadOnlyList<BreakerCheck> StudyProtection(bool normal)
    {
        var (topology, limits, currents) = ProtectionState(normal);
        var load = ProtectionStudy.LoadBehind(Model, topology, limits.Loads);
        return ProtectionStudy.Check(normal ? Model : Guarded, topology, currents, sw => load.GetValueOrDefault(sw), n => true);
    }

    /// <summary>The breaker with other settings, followed by the breakers behind it, which have to open earlier than it.</summary>
    public IReadOnlyList<BreakerCheck> TryProtection(Protection settings, bool normal)
    {
        var (topology, limits, currents) = ProtectionState(normal);
        var load = ProtectionStudy.LoadBehind(Model, topology, limits.Loads);
        var behind = ProtectionStudy.Weakest(topology, currents).Keys.Where(sw => sw == settings.Switch || Ends(sw).Any(n => currents.Guard[n] == settings.Switch)).ToHashSet();
        return [.. ProtectionStudy.Check(normal ? Model : Guarded, topology, currents, sw => load.GetValueOrDefault(sw), behind.Contains, settings).OrderBy(c => c.Switch == settings.Switch ? 0 : 1)];
    }

    /// <summary>Short circuits at every station that the breaker guards, and at the open ends of its cables.</summary>
    public IReadOnlyList<FaultPoint> FaultPoints(int sw, bool normal)
    {
        var (topology, _, currents) = ProtectionState(normal);
        var parents = topology.Order.Where(n => topology.ParentSwitch[n] >= 0).Select(n => Model.OtherNode(topology.ParentSwitch[n], n)).ToHashSet();
        var settings = (normal ? Model : Guarded).ProtectionOf(sw);
        return [.. topology.Order.Where(n => currents.Guard[n] == sw && (!Model.IsBranchNode(n) || !parents.Contains(n))).Select(n =>
        {
            var (id, name) = Model.IsBranchNode(n) ? (Model.Branches[Model.BranchOfNode(n)].Id, L("otvoren kraj deonice")) : (Model.Buses[n].Id, Model.Buses[n].Name);
            return new FaultPoint(id, name, currents.MaxA[n], currents.MinA[n], settings?.TripTime(currents.MaxA[n]), settings?.TripTime(currents.MinA[n]));
        })];
    }

    /// <summary>
    /// Every open point between two feeders, used in both directions to supply the whole other feeder. A plan may split
    /// a feeder, so a reserve that does not fit here may still be good for a part of it.
    /// </summary>
    /// <returns>Only where the settings are known.</returns>
    public IReadOnlyList<ReserveCheck> StudyReserves()
    {
        if (Model.Protections.Count == 0) return [];
        var (normal, limits, _) = ProtectionState(normal: true);
        var baseline = new ProtectionStudy.Baseline(Model, limits.Loads, limits.Sources);
        var result = new List<ReserveCheck>();
        foreach (var tie in Model.Switches)
        {
            if (Model.NormalPositions[tie.Index] || !tie.IsOperable) continue;
            var (a, b) = (tie.Bus, Model.BranchNode(tie.Branch));
            var cable = Model.Branches[tie.Branch];
            if (Model.Kv(cable.From) != Model.Kv(cable.To)) continue;
            foreach (var (lost, giver) in new[] { (a, b), (b, a) })
                if (normal.NodeFeeder[lost] is >= 0 and var without && normal.NodeFeeder[giver] is >= 0 and var with && with != without
                    && Use(tie, without, with, normal.NodeSubstation[giver]) is { } check) result.Add(check);
        }
        return [.. result.OrderBy(r => r.Fits).ThenBy(r => Math.Min(r.Sensitivity / ProtectionStudy.NeededSensitivity, 1 / ProtectionStudy.LoadMargin / Math.Max(r.LoadShare, 1e-6)))];

        ReserveCheck? Use(Switch tie, int without, int with, int substation)
        {
            var closed = Model.NormalState();
            closed[Model.Feeders[without].HeadSwitch] = false;
            closed[tie.Index] = true;
            var topology = Topology.Trace(Model, closed, [substation]);
            if (!topology.IsRadial) return null;
            var currents = ProtectionStudy.Currents(Model, topology, limits.Sources);
            var load = ProtectionStudy.LoadBehind(Model, topology, limits.Loads);
            ReserveCheck? worst = null;
            var least = double.PositiveInfinity;
            foreach (var (sw, node) in ProtectionStudy.Weakest(topology, currents, n => topology.NodeFeeder[n] == with))
            {
                if (Model.ProtectionOf(sw) is not { } p) continue;
                var (sensitivity, share) = (currents.MinA[node] / p.PickupA, load.GetValueOrDefault(sw) / p.PickupA);
                var (needed, most) = baseline.Of(sw);
                var margin = Math.Min(sensitivity / needed, most / Math.Max(share, 1e-6));
                if (margin >= least) continue;
                least = margin;
                worst = new(tie.Id, Model.Feeders[without].Id, Model.Switches[sw].Id, currents.MinA[node], ProtectionStudy.NameOf(Model, node), sensitivity, share, margin >= 1);
            }
            return worst;
        }
    }
}
