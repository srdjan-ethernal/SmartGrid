namespace SmartGrid.Core;

/// <summary>A switch opened for a moment to see whether the voltage of the zero sequence goes away.</summary>
/// <param name="Gone">The zero-sequence voltage disappeared while it was open: the earth fault is behind it.</param>
public sealed record EarthTrial(int Switch, bool Gone, DateTime At, string By);

/// <summary>What an earth fault indicator showed: whether the fault current passed it.</summary>
public sealed record EarthIndicator(int Switch, bool Saw);

/// <summary>
/// An earth fault in a network with an isolated or compensated neutral: no breaker trips, the network keeps working, and
/// the zero-sequence voltage on the busbars of the substation tells that somewhere one phase touches the earth.
/// </summary>
/// <param name="Branch">Where it really is. Known only in a simulation, and never shown before it is found.</param>
public sealed record EarthFaultCase(int Id, int Substation, DateTime Since, int? Branch, IReadOnlyList<EarthIndicator> Indicators,
    IReadOnlyList<EarthTrial> Trials, DateTime? ClosedAt = null, string? Note = null)
{
    public bool Open => ClosedAt is null;
}

/// <summary>A part of the network that can be cut off for a trial, or a feeder in the order to try them.</summary>
/// <param name="Probability">Share of what is still possible that lies behind the switch.</param>
public sealed record EarthStep(int Switch, string SwitchId, string Part, double Probability, int Customers, bool Remote);

/// <param name="CapacitiveA">Estimate of the earth fault current of the network of the substation, without compensation.</param>
/// <param name="Candidates">Sections where the earth fault still can be.</param>
/// <param name="Next">The trial that tells most for the fewest customers; null when nothing can split the candidates further.</param>
/// <param name="Isolate">Switches to open to cut off the found part, when it is found.</param>
/// <param name="Conflict">Set when the trials and indicators contradict each other.</param>
public sealed record EarthSearch(int Substation, string Name, double CapacitiveA, IReadOnlyList<int> Candidates, double CandidateKm,
    EarthStep? Next, IReadOnlyList<EarthStep> Feeders, IReadOnlyList<int> Isolate, string? Conflict)
{
    public bool Found => Conflict is null && Next is null && Candidates.Count > 0;
}

/// <summary>
/// Finds an earth fault step by step. Every trial or indicator says that the fault is behind a switch or that it is not;
/// what is left are the sections where it still can be, each as likely as its length, an overhead line four times more
/// than a cable. The next trial is the switch that halves what is left, with the fewest customers behind it, a remotely
/// operated one first.
/// </summary>
public static class EarthFaultLocator
{
    /// <summary>Capacitive earth fault current per kilometre at 10 kV. Typical values; the cable data decide.</summary>
    public const double CableAPerKm = 2.5, OverheadAPerKm = 0.03;
    public const double OverheadWeight = 4;

    public static bool IsOverhead(CableType cable) =>
        cable.Name.StartsWith("Al/", StringComparison.OrdinalIgnoreCase) || cable.Name.Contains("Fe", StringComparison.Ordinal) && !cable.Name.StartsWith("X", StringComparison.OrdinalIgnoreCase);

    public static double Weight(Branch b) => Math.Max(0.01, b.LengthKm) * (IsOverhead(b.Cable) ? OverheadWeight : 1);

    public static EarthSearch Search(GridModel model, bool[] closed, Topology topology, EarthFaultCase fault)
    {
        var s = model.Substations[fault.Substation];
        var nodes = Enumerable.Range(0, model.Buses.Count + model.Branches.Count)
            .Where(n => topology.IsLive(n) && topology.NodeSubstation[n] == s.Index).ToList();
        var below = new Dictionary<int, HashSet<int>>();      // switch → sections behind it
        var customers = new Dictionary<int, int>();           // switch → customers behind it
        var area = new HashSet<int>();
        foreach (var n in nodes)
        {
            var branch = n >= model.Buses.Count ? n - model.Buses.Count : -1;
            if (branch >= 0) area.Add(branch);
            foreach (var sw in topology.PathToSource(model, n))
            {
                if (branch >= 0) (below.TryGetValue(sw, out var set) ? set : below[sw] = []).Add(branch);
                else if (n < model.Buses.Count) customers[sw] = customers.GetValueOrDefault(sw) + model.Buses[n].Customers;
            }
        }
        var kv = model.Kv(s.Bus);
        var capacitive = area.Sum(b => model.Branches[b].LengthKm * (IsOverhead(model.Branches[b].Cable) ? OverheadAPerKm : CableAPerKm)) * kv / 10;

        var candidates = new HashSet<int>(area);
        string? conflict = null;
        IEnumerable<(int Switch, bool Behind, string What)> facts =
        [
            .. fault.Indicators.Select(i => (i.Switch, i.Saw, L($"indikator na {model.Switches[i.Switch].Id}"))),
            .. fault.Trials.Select(t => (t.Switch, t.Gone, L($"proba na {model.Switches[t.Switch].Id}"))),
        ];
        foreach (var (sw, behind, what) in facts)
        {
            if (sw < 0 || sw >= model.Switches.Count) continue;
            var part = below.GetValueOrDefault(sw) ?? [];
            if (behind) candidates.IntersectWith(part); else candidates.ExceptWith(part);
            if (candidates.Count == 0) { conflict = L($"Posle podatka „{what}“ ne ostaje nijedna deonica: zemljospoj je možda prolazan ili je u drugom delu mreže. Ponovi probe."); break; }
        }

        var total = candidates.Sum(b => Weight(model.Branches[b]));
        double P(IEnumerable<int> part) => total <= 0 ? 0 : part.Where(candidates.Contains).Sum(b => Weight(model.Branches[b])) / total;
        var areaCustomers = Math.Max(1, model.Buses.Where(b => !b.IsSource && topology.IsLive(b.Index) && topology.NodeSubstation[b.Index] == s.Index).Sum(b => b.Customers));
        string Part(int sw) => model.FeederOfHead(sw) is var f and >= 0 ? L($"izvod {model.Feeders[f].Id}")
            : L($"deo izvoda {(topology.NodeFeeder[model.BranchNode(model.Switches[sw].Branch)] is var nf and >= 0 && nf < model.Feeders.Count ? model.Feeders[nf].Id : "")} iza {model.Switches[sw].Id}");
        EarthStep Step(int sw) => new(sw, model.Switches[sw].Id, Part(sw), P(below[sw]), customers.GetValueOrDefault(sw), model.Switches[sw].Remote);

        // Feeders in the order of the search theory: the most likely per customer cut off first.
        List<EarthStep> feeders = conflict is not null ? [] :
        [
            .. below.Keys.Where(sw => model.FeederOfHead(sw) >= 0 && closed[sw]).Select(Step).Where(e => e.Probability > 0)
                .OrderByDescending(e => e.Probability / Math.Max(1, e.Customers)).ThenBy(e => e.SwitchId, StringComparer.Ordinal),
        ];

        EarthStep? next = null;
        if (conflict is null && candidates.Count > 1)
        {
            var splits = below.Where(kv => closed[kv.Key] && model.Switches[kv.Key].IsOperable && kv.Value.Overlaps(candidates) && !candidates.IsSubsetOf(kv.Value))
                .Select(kv => Step(kv.Key)).ToList();
            next = splits.OrderBy(e => e.Remote ? 0 : 1)
                .ThenBy(e => Math.Abs(e.Probability - 0.5) + 0.2 * e.Customers / areaCustomers)
                .ThenBy(e => e.SwitchId, StringComparer.Ordinal).FirstOrDefault();
        }

        // Found: the lowest switch above all of it, and the switches below that lead away from it.
        List<int> isolate = [];
        if (conflict is null && next is null && candidates.Count > 0)
        {
            var above = below.Where(kv => candidates.IsSubsetOf(kv.Value)).OrderBy(kv => kv.Value.Count).Select(kv => kv.Key).FirstOrDefault(-1);
            if (above >= 0)
            {
                isolate.Add(above);
                // Of the switches that lead away from it, only the first on each way: one behind another cuts nothing more.
                bool Away(int sw) => sw != above && closed[sw] && below[above].IsSupersetOf(below[sw]) && !below[sw].Overlaps(candidates);
                bool Covers(int o, int sw) => below[o].IsProperSupersetOf(below[sw])
                    || below[o].SetEquals(below[sw]) && (customers.GetValueOrDefault(o), -o).CompareTo((customers.GetValueOrDefault(sw), -sw)) > 0;
                isolate.AddRange(below.Keys.Where(Away).Where(sw => !below.Keys.Any(o => o != sw && Away(o) && Covers(o, sw))));
            }
        }
        return new(s.Index, s.Name, capacitive, [.. candidates.OrderBy(b => model.Branches[b].Id, StringComparer.Ordinal)],
            candidates.Sum(b => model.Branches[b].LengthKm), next, feeders, isolate, conflict);
    }
}
