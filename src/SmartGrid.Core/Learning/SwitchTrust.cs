namespace SmartGrid.Core.Learning;

/// <summary>A command sent to a switch, and whether the equipment has carried it out.</summary>
public sealed record SwitchTry(string Switch, DateTime At, bool Failed);

/// <param name="Last">The last command, null when there has been none.</param>
/// <param name="Usual">The share that fails on all other switches.</param>
/// <param name="Fails">It often does not obey. Otherwise it only has not been tried for long.</param>
public sealed record SwitchDoubt(string Switch, int Tries, int Failed, DateTime? Last, double Usual, bool Fails);

/// <summary>Finds remote switches that may not obey when they are needed: those that often failed, and those nobody has moved for a long time.</summary>
public static class SwitchTrust
{
    public const int UnusedDays = 365, LeastFailed = 2;

    /// <param name="switches">All that can be operated from the centre.</param>
    /// <param name="since">From when commands are written down.</param>
    public static IReadOnlyList<SwitchDoubt> Find(IReadOnlyList<SwitchTry> tries, IReadOnlyCollection<string> switches, DateTime since, DateTime now)
    {
        var bySwitch = tries.Where(t => t.At <= now).ToLookup(t => t.Switch, StringComparer.OrdinalIgnoreCase);
        var (all, failed) = (bySwitch.Sum(g => g.Count()), bySwitch.Sum(g => g.Count(t => t.Failed)));
        List<SwitchDoubt> found = [];
        foreach (var id in switches)
        {
            var own = bySwitch[id].OrderBy(t => t.At).ToList();
            var bad = own.Count(t => t.Failed);
            // One more of each, so that a few commands without a failure do not promise that there will never be one.
            var usual = (failed - bad + 1.0) / (all - own.Count + 20);
            // The last two in a row say it is so now, however many went well before.
            var now_ = own.Count >= 2 && own[^1].Failed && own[^2].Failed;
            if (bad >= LeastFailed && (now_ || FaultPatterns.Tail(own.Count, bad, usual) * bySwitch.Count < 0.05)) found.Add(new(id, own.Count, bad, own[^1].At, usual, true));
            else if ((now - since).TotalDays >= UnusedDays && (own.Count == 0 || (now - own[^1].At).TotalDays >= UnusedDays)) found.Add(new(id, own.Count, bad, own.Count == 0 ? null : own[^1].At, usual, false));
        }
        return [.. found.OrderByDescending(d => d.Fails).ThenByDescending(d => d.Failed).ThenBy(d => d.Last ?? DateTime.MinValue).ThenBy(d => d.Switch, StringComparer.Ordinal)];
    }
}
