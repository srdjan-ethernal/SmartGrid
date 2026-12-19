namespace SmartGrid.Core;

/// <summary>One place of a fault, where the current that the protection measured and the part the indicators left agree.</summary>
/// <param name="AlongKm">From <paramref name="FromBus"/>, the end nearer to the substation.</param>
/// <param name="Sure">The current fits this section exactly; otherwise only within the error of the calculation.</param>
/// <param name="Source">What the current came from: a recording of a relay or a value entered by hand.</param>
public sealed record PinnedFault(int FaultId, int Branch, string Section, string FromBus, string ToBus, double AlongKm, double LengthKm, bool Sure, string Source, DateTime At)
{
    public string Text => L($"deonica {Section}, oko {AlongKm.ToString("0.0#", System.Globalization.CultureInfo.GetCultureInfo("sr-Latn-RS"))} km od {FromBus}");
}

/// <summary>
/// The current tells how far from the substation the fault is, but on a feeder with branches that is one place per branch;
/// the indicators tell which branch it took, but not how far along. Together they usually leave one section.
/// </summary>
public static class FaultPinpoint
{
    /// <param name="zone">Nodes the fault may be in, after the indicators; empty when nothing narrowed it.</param>
    /// <returns>Null when the current fits several sections of the zone, or none.</returns>
    public static PinnedFault? Place(GridModel model, FaultLocation byCurrent, int faultId, IReadOnlySet<int> zone, string source, DateTime at)
    {
        bool InZone(FaultSpot s) => zone.Count == 0 || zone.Contains(model.BranchNode(s.Branch));
        var exact = byCurrent.Spots.Where(s => s.Exact && InZone(s)).ToList();
        // A section that the current only touches within its error counts when nothing fits exactly.
        var spots = exact.Count > 0 ? exact : byCurrent.Spots.Where(InZone).ToList();
        if (spots.Select(s => s.Branch).Distinct().Count() != 1) return null;
        var spot = spots[0];
        return new(faultId, spot.Branch, spot.Section, spot.FromBus, spot.ToBus, spot.AlongKm, spot.LengthKm, exact.Count > 0, source, at);
    }
}
