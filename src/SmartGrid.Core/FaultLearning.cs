namespace SmartGrid.Core;

/// <summary>Where a crew found a fault on a section, beside the calculated place, both from the same station.</summary>
public sealed record FoundFault(string Section, string FromBus, double ComputedKm, double FoundKm);

/// <summary>A section where the crews found faults far from where the calculation put them, beyond what the feeder explains.</summary>
/// <param name="ErrorPercent">On average, of the distance from the substation: positive when the faults were farther.</param>
public sealed record SuspectSection(string Section, int Findings, double ErrorPercent)
{
    public string Text => L($"Deonica {Section}: kvarovi su u {Findings} nalaza u proseku {Math.Abs(ErrorPercent):0}% {(ErrorPercent < 0 ? L("bliže") : L("dalje"))} nego po proračunu. Proveri dužinu i tip kabla u GIS-u.");
}

/// <param name="Factors">By feeder: found against calculated distance from the substation.</param>
public sealed record LearnedLocation(IReadOnlyDictionary<int, double> Factors, IReadOnlyList<SuspectSection> Suspects, int Used);

/// <summary>
/// What the system learns from where crews found faults. The calculation measures from the substation along the cables, so a
/// finding says how far the fault really was against how far it was calculated. The median of that ratio on a feeder corrects
/// the feeder; with too few findings on it, the whole network does. A section that is off much more than its feeder probably
/// has a wrong length or cable type.
/// </summary>
public static class FaultLearning
{
    public const int LeastFindings = 3, LeastForSection = 2;
    public const double MostCorrection = 0.3, SuspectPercent = 20;

    public static LearnedLocation Learn(GridModel model, IEnumerable<FoundFault> found)
    {
        var normal = Topology.Trace(model, model.NormalState());
        var km = DistanceFromSubstation(model, normal);
        var branches = model.Branches.ToDictionary(b => b.Id, StringComparer.OrdinalIgnoreCase);
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        var cases = new List<(int Feeder, string Section, double Ratio)>();
        foreach (var f in found)
        {
            if (!branches.TryGetValue(f.Section, out var branch) || !buses.TryGetValue(f.FromBus, out var from)) continue;
            var node = model.BranchNode(branch.Index);
            if (normal.NodeFeeder[node] is not (>= 0 and var feeder) || double.IsNaN(km[from])) continue;
            var computed = km[from] + f.ComputedKm;
            if (computed < 0.05) continue;
            cases.Add((feeder, branch.Id, (km[from] + f.FoundKm) / computed));
        }
        var all = cases.Count >= LeastFindings ? Clamp(Median(cases.Select(c => c.Ratio))) : 1;
        var factors = new Dictionary<int, double>();
        foreach (var g in cases.GroupBy(c => c.Feeder))
            factors[g.Key] = g.Count() >= LeastFindings ? Clamp(Median(g.Select(c => c.Ratio))) : all;
        if (Math.Abs(all - 1) > 1e-9)
            foreach (var f in model.Feeders.Where(f => !factors.ContainsKey(f.Index))) factors[f.Index] = all;
        var suspects = cases.GroupBy(c => c.Section).Where(g => g.Count() >= LeastForSection)
            .Select(g => (g.Key, Count: g.Count(), Error: (Median(g.Select(c => c.Ratio)) / factors.GetValueOrDefault(g.First().Feeder, 1) - 1) * 100))
            .Where(x => Math.Abs(x.Error) >= SuspectPercent).Select(x => new SuspectSection(x.Key, x.Count, x.Error)).OrderByDescending(s => Math.Abs(s.ErrorPercent)).ToList();
        return new(factors, suspects, cases.Count);
    }

    private static double Clamp(double ratio) => Math.Clamp(ratio, 1 - MostCorrection, 1 + MostCorrection);

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    /// <summary>Along the cables from the substation, in the normal state; NaN where there is no supply.</summary>
    public static double[] DistanceFromSubstation(GridModel model, Topology topology)
    {
        var km = Enumerable.Repeat(double.NaN, model.NodeCount).ToArray();
        foreach (var node in topology.Order)
        {
            if (topology.ParentSwitch[node] is not (>= 0 and var sw)) { if (topology.IsLive(node)) km[node] = 0; continue; }
            var parent = model.OtherNode(sw, node);
            km[node] = km[parent] + (model.IsBranchNode(node) ? model.Branches[model.BranchOfNode(node)].LengthKm : 0);
        }
        return km;
    }
}
