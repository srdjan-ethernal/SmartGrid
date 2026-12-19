namespace SmartGrid.Core;

/// <summary>
/// What happens to the live state when the network model is replaced. Apparatus keep the position they
/// really have, even when the new model gives them another normal position.
/// </summary>
/// <param name="SameNetwork">The new model is a newer version of the same network.</param>
/// <param name="Blockers">Reasons why the replacement is not allowed now.</param>
public sealed record NetworkChange(bool SameNetwork, bool[] Closed, string?[] Tags, int[] TagOrders, int[] Taps, bool[] TapManual,
    DateTime?[] OutSince, int KeptTags, int OffNormal, IReadOnlyList<string> Blockers)
{
    /// <summary>Positions in the 110 and 35 kV network, null when the new model has none.</summary>
    public bool[]? SupplyClosed { get; init; }
    /// <summary>Bans in the 110 and 35 kV network, by switch of the new model.</summary>
    public string?[] SupplyTags { get; init; } = [];

    public static NetworkChange Plan(GridModel from, EngineState state, GridModel to)
    {
        var blockers = new List<string>();
        if (state.Faults.Count > 0) blockers.Add(L("U mreži postoji kvar koji nije otklonjen."));
        if (state.CrewJobs.Count > 0) blockers.Add(L("Ekipa je na putu ka rasklopnom aparatu."));
        if (state.Pending.Count > 0) blockers.Add(L("Čeka se potvrda komande sa opreme."));
        if (state.AllPlans.Any(p => p.Status == PlanStatus.Executing)) blockers.Add(L("Plan manipulacija se izvršava."));

        var switches = to.Switches.Where(s => s.IsOperable).ToDictionary(s => s.Id, s => s.Index);
        var known = from.Switches.Where(s => s.IsOperable).ToList();
        var matched = known.Count(s => switches.ContainsKey(s.Id));
        var same = matched * 2 >= known.Count;

        var closed = to.NormalState();
        var tags = new string?[to.Switches.Count];
        var orders = new int[to.Switches.Count];
        var lost = new List<string>();
        foreach (var s in known)
        {
            var found = switches.TryGetValue(s.Id, out var target);
            if (same && found) closed[target] = state.Closed[s.Index];
            if (state.Tags[s.Index] is not { } tag) continue;
            if (same && found) (tags[target], orders[target]) = (tag, state.TagOrders?[s.Index] ?? 0);
            else lost.Add(s.Id);
        }
        var supplyTags = new string?[to.Supply?.Switches.Count ?? 0];
        for (var i = 0; i < (state.SupplyTags?.Length ?? 0); i++)
        {
            if (state.SupplyTags![i] is not { } tag || from.Supply?.Switches[i].Id is not { } id) continue;
            if (same && to.Supply?.Switches.FirstOrDefault(s => s.Id == id && s.IsOperable) is { } target) supplyTags[target.Index] = tag;
            else lost.Add(id);
        }
        // A ban protects people. It may disappear only because somebody removed it, never because of a file.
        if (lost.Count > 0)
            blockers.Add(L($"Zabrana manipulacije postoji na aparatima kojih nema u novoj mreži: {string.Join(", ", lost)}. Prvo je ukloni na šemi."));

        var plants = to.Plants.Select(p => p.Id).ToHashSet();
        var limited = (state.Curtailments ?? []).Where(c => !plants.Contains(c.Plant)).Select(c => c.Plant).ToList();
        if (limited.Count > 0 && (same || state.Live))
            blockers.Add(L($"Ograničene ili isključene su elektrane kojih nema u novoj mreži: {string.Join(", ", limited)}. Prvo ukini ograničenje na stranici Elektrane."));

        var taps = new int[to.Substations.Count];
        var manual = new bool[to.Substations.Count];
        var outSince = new DateTime?[to.Buses.Count];
        if (same)
        {
            var buses = to.Buses.ToDictionary(b => b.Id, b => b.Index);
            foreach (var b in from.Buses)
                if (buses.TryGetValue(b.Id, out var i)) outSince[i] = state.OutSince[b.Index];
            foreach (var s in from.Substations)
            {
                if (to.Substations.FirstOrDefault(x => to.Buses[x.Bus].Id == from.Buses[s.Bus].Id) is not { } x) continue;
                taps[x.Index] = state.Taps[s.Index];
                manual[x.Index] = state.TapManual[s.Index];
            }
            // Real equipment may be in a loop for a while, and the picture has to show it.
            if (!state.Live && !Topology.Trace(to, closed, Sources(to, Supply(from, state, to))).IsRadial)
                blockers.Add(L("Sa sadašnjim položajima aparata nova mreža bi imala petlju. Vrati mrežu u osnovno stanje pa ponovi."));
        }

        return new NetworkChange(same, closed, tags, orders, taps, manual, outSince, tags.Concat(supplyTags).Count(t => t is not null),
            to.Switches.Count(s => closed[s.Index] != s.NormallyClosed), blockers) { SupplyClosed = same ? Supply(from, state, to) : to.Supply?.NormalState(), SupplyTags = supplyTags };
    }

    /// <summary>Positions of the supply network carried over by identifier. What the new model adds starts in its normal position.</summary>
    private static bool[]? Supply(GridModel from, EngineState state, GridModel to)
    {
        if (to.Supply is not { } next) return null;
        var closed = next.NormalState();
        if (from.Supply is not { } previous || state.SupplyClosed is not { } positions) return closed;
        var ids = next.Switches.ToDictionary(s => s.Id, s => s.Index);
        foreach (var s in previous.Switches) if (ids.TryGetValue(s.Id, out var i)) closed[i] = positions[s.Index];
        return closed;
    }

    private static IReadOnlyList<int>? Sources(GridModel model, bool[]? supply)
    {
        if (supply is null) return null;
        var available = SupplyTopology.Trace(model.Supply!, supply).Available(model);
        return [.. Enumerable.Range(0, available.Length).Where(s => available[s])];
    }
}
