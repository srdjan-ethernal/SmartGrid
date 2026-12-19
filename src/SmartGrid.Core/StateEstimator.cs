namespace SmartGrid.Core;

public enum MeasurementKind { Current, Power, Voltage }

/// <param name="Element">A section for current in A, a feeder for power in kW at its head, a busbar for voltage in kV.</param>
public sealed record Measurement(MeasurementKind Kind, int Element, double Value);

public enum MeasurementFinding
{
    /// <summary>Agrees with the rest.</summary>
    Good,
    /// <summary>Does not agree with the rest, and the estimate is made without it.</summary>
    Suspect,
    /// <summary>The place has no supply, or the value cannot be used.</summary>
    Unused,
}

/// <param name="Estimated">Null when the place has no supply.</param>
/// <param name="Deviation">Measured minus estimated, in units of the accuracy expected of such a measurement.</param>
public sealed record MeasurementCheck(Measurement Measurement, string Place, double? Estimated, double Sigma, double Deviation, MeasurementFinding Finding, string? Why);

/// <summary>Stations whose demand one measurement decides: those behind it and not behind another measurement.</summary>
/// <param name="Point">The measured node: a section, or the head of a feeder.</param>
/// <param name="Scale">Estimated demand over the demand the model expects.</param>
public sealed record EstimationZone(int Feeder, int Point, string Place, IReadOnlyList<int> Buses, double ModelKw, double Scale);

/// <param name="DemandKw">Estimated demand of every station.</param>
/// <param name="Zone">Per station, the index of its zone, or -1 where nothing measures it.</param>
/// <param name="Covered">Share of the demand that some measurement decides.</param>
public sealed record StateEstimate(PowerFlowResult Flow, double[] DemandKw, double[] ModelKw, int[] Zone, IReadOnlyList<EstimationZone> Zones,
    IReadOnlyList<MeasurementCheck> Checks, double Covered, bool Converged);

/// <summary>
/// State estimation of a radial medium voltage network with few measurements. The model with its profiles, corrected by smart meters
/// where there are any, gives every station a demand. Each measurement of current or power then scales the stations behind it until the
/// calculation agrees with it. What is left over — voltages, a current and a power at the same place, a zone that would need an impossible
/// demand — shows a measurement that does not agree with the rest. The worst one is left out and the estimate made again.
/// </summary>
public static class StateEstimator
{
    /// <summary>A zone may use this much less or more than the model says. Beyond it the measurement is wrong, or the model badly is.</summary>
    public const double MinScale = 0.2, MaxScale = 5;
    /// <summary>Beyond this many sigmas a measurement is suspect.</summary>
    public const double Threshold = 3;
    /// <summary>
    /// Two neighbouring zones this far from the model in opposite directions point at the measurement between them. Real demand seldom
    /// errs like that, but it can, so such a measurement is left out only when the picture without it is much likelier.
    /// </summary>
    public const double Mirrored = 0.25;
    private const int Rounds = 12, MostLeftOut = 3;

    public static double Sigma(GridModel model, Measurement m) => m.Kind switch
    {
        MeasurementKind.Current => Math.Max(0.03 * Math.Abs(m.Value), 2),
        MeasurementKind.Power => Math.Max(0.03 * Math.Abs(m.Value), 10),
        _ => 0.01 * model.Kv(m.Element),
    };

    public static string PlaceOf(GridModel model, Measurement m) => m.Kind switch
    {
        MeasurementKind.Current => L($"deonica {model.Branches[m.Element].Id}"),
        MeasurementKind.Power => L($"izvod {model.Feeders[m.Element].Id}"),
        _ => $"{model.Buses[m.Element].Id} {model.Buses[m.Element].Name}".Trim(),
    };

    /// <param name="template">Everything except the demand: supply voltages, capacitors.</param>
    /// <param name="demandKw">What the model expects of every station now.</param>
    /// <param name="pvKw">Production of solar plants, which is not estimated.</param>
    public static StateEstimate Estimate(GridModel model, Topology topology, BusLoads template, double[] demandKw, double[] pvKw, int[] taps,
        IReadOnlyList<Measurement> measurements)
    {
        var left = new HashSet<Measurement>();
        var why = new Dictionary<Measurement, string>();
        while (true)
        {
            var (estimate, worst, reason, suspects, soft) = Once(model, topology, template, demandKw, pvKw, taps, measurements, left, why);
            if (worst is null || left.Count >= MostLeftOut) return estimate;
            // Which one is wrong is not known yet: the zone between them takes the blame of either. Each is left out in turn,
            // and the one whose absence leaves the rest in agreement is the wrong one.
            var (best, badness) = (worst, double.PositiveInfinity);
            foreach (var candidate in suspects)
            {
                var trial = Once(model, topology, template, demandKw, pvKw, taps, measurements, [.. left, candidate], why).Estimate;
                // Without redundancy a wrong value is taken in by the demand of its zone. Then the likelier picture is the one closer to the model.
                var score = trial.Converged ? 1000 * trial.Checks.Where(c => c.Finding == MeasurementFinding.Good && c.Why is not null).Sum(c => Math.Max(Math.Abs(c.Deviation), Threshold + 1))
                    + Implausible(trial) : double.MaxValue;
                if (score < badness - 1e-9) (best, badness) = (candidate, score);
            }
            if (soft && badness > 0.5 * Implausible(estimate)) return estimate; // a warning only
            left.Add(best);
            why[best] = best == worst ? reason! : L("kad se izostavi, sva ostala merenja se slažu; uz njega zona do susednog merenja ne bi imala smisla");
        }
    }

    /// <summary>How far the zones are from the model, weighted by their demand: 0 when every zone uses what the model says.</summary>
    private static double Implausible(StateEstimate e)
    {
        var total = e.Zones.Sum(z => z.ModelKw);
        return total <= 0 ? 0 : e.Zones.Sum(z => z.ModelKw * Math.Abs(Math.Log(Math.Max(z.Scale, 1e-6)))) / total;
    }

    private static (StateEstimate Estimate, Measurement? Worst, string? Why, IReadOnlyList<Measurement> Suspects, bool Soft) Once(GridModel model, Topology topology, BusLoads template, double[] demandKw,
        double[] pvKw, int[] taps, IReadOnlyList<Measurement> measurements, HashSet<Measurement> left, Dictionary<Measurement, string> why)
    {
        int PointOf(Measurement m) => m.Kind switch
        {
            MeasurementKind.Current => model.BranchNode(m.Element),
            MeasurementKind.Power => model.BranchNode(model.Switches[model.Feeders[m.Element].HeadSwitch].Branch),
            _ => m.Element,
        };
        bool Usable(Measurement m) => topology.IsLive(PointOf(m)) && double.IsFinite(m.Value)
            && (m.Kind != MeasurementKind.Current || m.Value >= 0) && (m.Kind != MeasurementKind.Voltage || m.Value > 0);

        // Power decides where both are at the head of a feeder; the current there only checks it.
        var fitting = new Dictionary<int, Measurement>();
        foreach (var m in measurements.Where(m => m.Kind != MeasurementKind.Voltage && !left.Contains(m) && Usable(m)).OrderBy(m => m.Kind == MeasurementKind.Power ? 0 : 1))
            fitting.TryAdd(PointOf(m), m);

        // Each station belongs to the nearest measured point above it.
        var owner = new int[model.NodeCount];
        Array.Fill(owner, -1);
        var depth = new int[model.NodeCount];
        foreach (var node in topology.Order)
        {
            var parent = topology.ParentSwitch[node] is >= 0 and var sw ? model.OtherNode(sw, node) : -1;
            if (parent >= 0) (owner[node], depth[node]) = (owner[parent], depth[parent] + 1);
            if (fitting.ContainsKey(node)) owner[node] = node;
        }
        var points = fitting.Keys.OrderByDescending(p => depth[p]).ToList();
        var zoneOf = points.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => x.i);
        var buses = points.Select(p => model.Buses.Where(b => owner[b.Index] == p && topology.IsLive(b.Index)).Select(b => b.Index).ToList()).ToList();
        var behind = points.Select(p => model.Buses.Where(b => topology.IsLive(b.Index) && Below(b.Index, p)).Select(b => b.Index).ToArray()).ToList();

        var scale = new double[points.Count];
        Array.Fill(scale, 1);
        var clamped = new bool[points.Count];
        PowerFlowResult flow = null!;
        double[] demand = null!;
        for (var round = 0; round < Rounds; round++)
        {
            demand = [.. demandKw.Select((d, b) => owner[b] >= 0 ? d * scale[zoneOf[owner[b]]] : d)];
            flow = PowerFlow.Solve(model, topology, Loads(demand), taps);
            if (!flow.Converged) break;
            var done = true;
            for (var i = 0; i < points.Count; i++)
            {
                var m = fitting[points[i]];
                var computed = Value(m);
                if (computed is not { } c || Math.Abs(m.Value - c) < 0.1 * Sigma(model, m)) continue;
                var free = buses[i].Sum(b => demand[b]);
                if (free < 0.1) continue;
                // A change of the load behind a point changes what is measured there nearly in proportion.
                var change = m.Kind == MeasurementKind.Power ? m.Value - c : c < 0.1 ? 0 : (m.Value / c - 1) * behind[i].Sum(b => demand[b]);
                var wanted = scale[i] * (1 + change / free);
                scale[i] = Math.Clamp(wanted, MinScale, MaxScale);
                clamped[i] = wanted < MinScale || wanted > MaxScale;
                done = false;
            }
            if (done) break;
        }

        var checks = new List<MeasurementCheck>();
        (Measurement M, double Score, string Why)? worst = null;
        var soft = false;
        var softWorst = false;
        foreach (var m in measurements)
        {
            var sigma = Sigma(model, m);
            var place = PlaceOf(model, m);
            if (left.Contains(m))
            {
                checks.Add(new(m, place, flow.Converged ? Value(m) : null, sigma, flow.Converged && Value(m) is { } e ? (m.Value - e) / sigma : 0, MeasurementFinding.Suspect, why.GetValueOrDefault(m)));
                continue;
            }
            if (!Usable(m))
            {
                checks.Add(new(m, place, null, sigma, 0, MeasurementFinding.Unused, topology.IsLive(PointOf(m)) ? L("vrednost nije moguća") : L("mesto je bez napona")));
                continue;
            }
            var estimated = flow.Converged ? Value(m) : null;
            var deviation = estimated is { } x ? (m.Value - x) / sigma : 0;
            string? problem = null;
            double score = Math.Abs(deviation);
            if (fitting.ContainsValue(m) && clamped[zoneOf[PointOf(m)]])
            {
                var i = zoneOf[PointOf(m)];
                problem = L($"stanice iza njega bi morale da troše {scale[i]:0.0#}× od modela, a ni to nije dovoljno");
                score = Math.Max(score, Threshold + 1);
            }
            else if (Math.Abs(deviation) > Threshold)
                problem = m.Kind == MeasurementKind.Voltage ? L("napon se ne slaže sa tokovima snaga koje daju ostala merenja") : L("ne slaže se sa ostalim merenjima na istom mestu");
            else if (fitting.ContainsValue(m) && zoneOf[PointOf(m)] is var own && Above(PointOf(m)) is { } up && zoneOf[up] is var upper
                && buses[own].Count > 0 && buses[upper].Count > 0 && Math.Abs(scale[own] - 1) > Mirrored && Math.Abs(scale[upper] - 1) > Mirrored
                && Math.Sign(scale[own] - 1) != Math.Sign(scale[upper] - 1))
            {
                problem = L($"stanice iza njega bi trošile {scale[own]:0.0#}×, a one ispred {scale[upper]:0.0#}× od modela: greška merenja češće izgleda tako nego stvarna potrošnja");
                score = Threshold + 0.5;
                soft = true;
            }
            checks.Add(new(m, place, estimated, sigma, deviation, MeasurementFinding.Good, problem));
            if (problem is not null && (worst is null || score > worst.Value.Score)) (worst, softWorst) = ((m, score, problem), soft);
            soft = false;
        }

        var zones = points.Select((p, i) => new EstimationZone(model.IsBranchNode(p) ? topology.NodeFeeder[p] : -1, p, PlaceOf(model, fitting[p]), buses[i],
            buses[i].Sum(b => demandKw[b]), scale[i])).ToList();
        var zone = model.Buses.Select(b => owner[b.Index] >= 0 && topology.IsLive(b.Index) ? zoneOf[owner[b.Index]] : -1).ToArray();
        var total = model.Buses.Where(b => topology.IsLive(b.Index)).Sum(b => demandKw[b.Index]);
        var covered = total <= 0 ? 0 : model.Buses.Where(b => zone[b.Index] >= 0).Sum(b => demandKw[b.Index]) / total;
        // A voltage that does not agree is reported, but it changes no demand, so leaving it out would change nothing.
        var drop = worst is { } w && w.M.Kind != MeasurementKind.Voltage ? w : ((Measurement, double, string)?)null;
        // The measurement itself, the one above its zone and those below it.
        var suspects = new List<Measurement>();
        if (drop is { } d)
        {
            suspects.Add(d.Item1);
            var point = PointOf(d.Item1);
            if (Above(point) is { } up) suspects.Add(fitting[up]);
            suspects.AddRange(points.Where(q => q != point && Above(q) == point).Select(q => fitting[q]));
            suspects.AddRange(measurements.Where(m => m != d.Item1 && m.Kind != MeasurementKind.Voltage && !left.Contains(m) && !fitting.ContainsValue(m) && PointOf(m) == point));
        }
        return (new(flow, demand, demandKw, zone, zones, checks, covered, flow.Converged), drop?.Item1, drop?.Item3, suspects.Distinct().ToList(), softWorst);

        int? Above(int point) => topology.ParentSwitch[point] is >= 0 and var sw && owner[model.OtherNode(sw, point)] is >= 0 and var o ? o : null;

        BusLoads Loads(double[] d) => template with
        {
            Kw = [.. d.Select((x, b) => x - pvKw[b])],
            Kvar = [.. d.Select((x, b) => x * Math.Tan(Math.Acos(model.Buses[b].PowerFactor)))],
        };

        double? Value(Measurement m) => m.Kind switch
        {
            MeasurementKind.Current => flow.CurrentA[m.Element],
            MeasurementKind.Power => flow.FeederKw[m.Element],
            _ => double.IsNaN(flow.VoltagePu[m.Element]) ? null : flow.VoltagePu[m.Element] * model.Kv(m.Element),
        };

        bool Below(int node, int point)
        {
            for (; node >= 0; node = topology.ParentSwitch[node] is >= 0 and var sw ? model.OtherNode(sw, node) : -1)
                if (node == point) return true;
            return false;
        }
    }

    /// <summary>
    /// In a simulation there is no equipment: measurements as it would have them, taken from the simulated network with a little noise.
    /// One current is wrong, as with a current transformer of another ratio, so that the finding of bad data can be seen.
    /// </summary>
    public static IReadOnlyList<Measurement> Probe(GridModel model, Topology topology, PowerFlowResult flow)
    {
        var random = new Random(11);
        double Noise(double v, double share) => v * (1 + (random.NextDouble() * 2 - 1) * share);
        var list = new List<Measurement>();
        foreach (var f in model.Feeders)
        {
            var head = model.Switches[f.HeadSwitch].Branch;
            if (!topology.IsLive(model.BranchNode(head))) continue;
            list.Add(new(MeasurementKind.Power, f.Index, Noise(flow.FeederKw[f.Index], 0.01)));
            list.Add(new(MeasurementKind.Current, head, Noise(flow.CurrentA[head], 0.01)));
        }
        var heads = model.Feeders.Select(f => model.Switches[f.HeadSwitch].Branch).ToHashSet();
        var measured = model.Branches.Where(b => !b.Coupler && !heads.Contains(b.Index) && topology.IsLive(model.BranchNode(b.Index))
            && model.Switches.Any(s => s.Branch == b.Index && s.Remote)).ToList();
        for (var i = 0; i < measured.Count; i++)
        {
            var b = measured[i];
            var value = Noise(flow.CurrentA[b.Index], 0.01);
            list.Add(new(MeasurementKind.Current, b.Index, i == 1 ? value * 1.6 : value));
        }
        foreach (var s in model.Substations.Where(s => topology.IsLive(s.Bus)))
            list.Add(new(MeasurementKind.Voltage, s.Bus, Noise(flow.VoltagePu[s.Bus] * model.Kv(s.Bus), 0.002)));
        foreach (var b in model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && model.Switches.Any(s => s.Bus == b.Index && s.Remote)))
            list.Add(new(MeasurementKind.Voltage, b.Index, Noise(flow.VoltagePu[b.Index] * model.Kv(b.Index), 0.002)));
        return list;
    }

    /// <summary>What the equipment reports now. Values that are missing or doubtful are left out.</summary>
    public static IReadOnlyList<Measurement> FromField(GridModel model, LiveStatus live)
    {
        var list = new List<Measurement>();
        for (var b = 0; b < Math.Min(model.Branches.Count, live.CurrentA.Length); b++)
            if (live.CurrentA[b] is { } a) list.Add(new(MeasurementKind.Current, b, a));
        for (var f = 0; f < Math.Min(model.Feeders.Count, live.FeederKw.Length); f++)
            if (live.FeederKw[f] is { } kw) list.Add(new(MeasurementKind.Power, f, kw));
        for (var n = 0; n < Math.Min(model.Buses.Count, live.BusKv.Length); n++)
            if (live.BusKv[n] is { } kv) list.Add(new(MeasurementKind.Voltage, n, kv));
        return list;
    }
}
