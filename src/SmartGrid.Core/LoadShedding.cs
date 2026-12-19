namespace SmartGrid.Core;

/// <param name="KeyStations">Stations of important customers that the feeder supplies: such a feeder is never switched off.</param>
/// <param name="Remote">Its breaker is operated from the control room; otherwise somebody has to be sent.</param>
public sealed record ShedFeeder(int Feeder, string Id, string Substation, int HeadSwitch, double Kw, int Customers, bool Remote, IReadOnlyList<string> KeyStations);

public sealed record ShedBlock(int Number, IReadOnlyList<ShedFeeder> Feeders)
{
    public double Kw => Feeders.Sum(f => f.Kw);
    public int Customers => Feeders.Sum(f => f.Customers);
}

/// <summary>A block is off from <see cref="From"/> until <see cref="To"/>.</summary>
public sealed record ShedSlot(DateTime From, DateTime To, int Block);

/// <param name="Protected">Feeders of important customers.</param>
/// <param name="Left">Feeders that are not offered: no supply, in an outage, without remote control or without load.</param>
/// <param name="Shortfall">Null when every block reaches the wanted power.</param>
public sealed record ShedPlan(double WantedKw, DateTime From, int SlotMinutes, IReadOnlyList<ShedBlock> Blocks, IReadOnlyList<ShedSlot> Slots,
    IReadOnlyList<ShedFeeder> Protected, IReadOnlyList<ShedFeeder> Left, string? Shortfall)
{
    public double ReachedKw => Blocks.Count == 0 ? 0 : Blocks.Min(b => b.Kw);
}

/// <summary>
/// When the transmission operator asks for less power: which feeders to switch off. The feeders are divided into blocks that each
/// give at least the asked power, as many blocks as there is power for, and the blocks take turns, so that nobody is without
/// supply all the time. Feeders of hospitals, water supply and other important customers are never in a block.
/// </summary>
public static class LoadShedding
{
    public static readonly int[] SlotChoices = [30, 60, 120];
    public const int MostSlots = 24;

    /// <param name="feederKw">Present load of every feeder.</param>
    /// <param name="busy">Feeders in an outage or under a plan; they are left alone.</param>
    public static ShedPlan Plan(GridModel model, Topology topology, IReadOnlyList<double> feederKw, double wantedKw, IReadOnlySet<string> keyStations,
        IReadOnlySet<int> busy, DateTime from, int hours, int slotMinutes, Func<Switch, bool> remote)
    {
        var feeders = model.Feeders.Select(f => Describe(model, topology, feederKw, f, keyStations, remote)).ToList();
        var protectedOnes = feeders.Where(f => f.KeyStations.Count > 0).OrderBy(f => f.Id).ToList();
        var candidates = feeders.Where(f => f.KeyStations.Count == 0 && !busy.Contains(f.Feeder) && f.Remote && f.Kw > 0)
            .OrderByDescending(f => f.Kw).ThenBy(f => f.Id).ToList();
        var left = feeders.Where(f => f.KeyStations.Count == 0 && !candidates.Contains(f)).OrderBy(f => f.Id).ToList();
        var total = candidates.Sum(f => f.Kw);
        var slots = Math.Clamp((int)Math.Ceiling(hours * 60.0 / slotMinutes), 1, MostSlots);

        List<ShedBlock> blocks = [];
        string? shortfall = null;
        if (!(wantedKw > 0)) shortfall = L("Upiši snagu koju treba smanjiti.");
        else if (total < wantedKw)
        {
            blocks = candidates.Count == 0 ? [] : [new(1, candidates)];
            shortfall = L($"Svi izvodi koji smeju da se isključe daju samo {total / 1000:0.00} MW od traženih {wantedKw / 1000:0.00} MW, i to bez smenjivanja. Ostatak traži izvode sa važnim potrošačima ili ručno isključenje na terenu.");
        }
        else
        {
            // More blocks mean a shorter time without supply for each customer; never more than there are slots.
            for (var count = Math.Min(slots, (int)(total / wantedKw)); count >= 1 && blocks.Count == 0; count--)
                if (Divide(candidates, count, wantedKw) is { } found) blocks = found;
            if (blocks.Count == 0) blocks = [new(1, Smallest(candidates, wantedKw))];
            if (blocks.Count == 1 && slots > 1) shortfall = L("Snage ima samo za jedan blok, pa isti izvodi ostaju isključeni celo vreme.");
        }
        var schedule = blocks.Count == 0 ? [] : Enumerable.Range(0, slots)
            .Select(i => new ShedSlot(from.AddMinutes(i * slotMinutes), from.AddMinutes((i + 1) * slotMinutes), blocks[i % blocks.Count].Number)).ToList();
        return new(wantedKw, from, slotMinutes, blocks, schedule, protectedOnes, left, shortfall);
    }

    private static ShedFeeder Describe(GridModel model, Topology topology, IReadOnlyList<double> feederKw, Feeder f, IReadOnlySet<string> keyStations, Func<Switch, bool> remote)
    {
        var head = model.Switches[f.HeadSwitch];
        var buses = model.Buses.Where(b => !b.IsSource && topology.NodeFeeder[b.Index] == f.Index).ToList();
        var energized = topology.NodeSubstation[head.Bus] >= 0 && topology.NodeFeeder[model.BranchNode(head.Branch)] == f.Index;
        return new(f.Index, f.Id, model.Substations[f.Substation].Name, f.HeadSwitch, energized ? Math.Max(0, feederKw[f.Index]) : 0,
            buses.Sum(b => b.Customers), remote(head), [.. buses.Where(b => keyStations.Contains(b.Id)).Select(b => b.Id).Order()]);
    }

    /// <summary>
    /// Divides into the given number of blocks, the largest feeder first into the block that has the least, so that the blocks come out
    /// alike. Then every block gives back what it does not need, smallest first, so that no more customers are off than necessary.
    /// </summary>
    private static List<ShedBlock>? Divide(List<ShedFeeder> feeders, int count, double wantedKw)
    {
        var parts = Enumerable.Range(0, count).Select(_ => new List<ShedFeeder>()).ToList();
        foreach (var f in feeders) parts.MinBy(p => p.Sum(x => x.Kw))!.Add(f);
        if (parts.Any(p => p.Sum(x => x.Kw) < wantedKw)) return null;
        return [.. parts.Select((p, i) => new ShedBlock(i + 1, Smallest(p, wantedKw)))];
    }

    private static List<ShedFeeder> Smallest(List<ShedFeeder> feeders, double wantedKw)
    {
        var kept = feeders.OrderByDescending(f => f.Kw).ToList();
        foreach (var f in feeders.OrderBy(f => f.Kw).ToList())
            if (kept.Sum(x => x.Kw) - f.Kw >= wantedKw) kept.Remove(f);
        return [.. kept.OrderBy(f => f.Id)];
    }
}
