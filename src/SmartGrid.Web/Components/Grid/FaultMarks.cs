using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>A section or a station where faults happened in the period, the latest first.</summary>
public sealed record FaultPlace(GridElement Element, DiagramPoint At, IReadOnlyList<PastFault> Faults)
{
    public int Count => Faults.Count;
    public PastFault Last => Faults[0];
    /// <summary>1, 2 or 3 for three or more, for the colour on the map.</summary>
    public int Step => Math.Min(Count, 3);
}

/// <summary>
/// Where faults repeat. A fault belongs to the section found faulty, and a fault in the low-voltage network to the station
/// it was reported from. A trip whose section was never found has no place.
/// </summary>
/// <param name="Places">Most faults first.</param>
/// <param name="Unplaced">Faults without a place, or on an element that is no longer in the network.</param>
public sealed record FaultMarks(DateTime From, DateTime To, int Total, IReadOnlyList<FaultPlace> Places, int Unplaced)
{
    public static readonly FaultMarks None = new(default, default, 0, [], 0);

    /// <summary>Periods to choose from, in years.</summary>
    public static readonly int[] Years = [1, 3, 5];

    private readonly Dictionary<(ElementKind, int), FaultPlace> _of = Places.ToDictionary(p => (p.Element.Kind, p.Element.Index));

    public FaultPlace? Of(ElementKind kind, int index) => _of.GetValueOrDefault((kind, index));

    public static FaultMarks Create(GridModel model, IReadOnlyList<PastFault> faults, DateTime from, DateTime to)
    {
        var map = model.Map;
        var placed = new Dictionary<GridElement, List<PastFault>>();
        var unplaced = 0;
        foreach (var f in faults)
        {
            var element = f.Section is { } section ? GridElement.Find(model, section)
                : f.Origin == OutageOrigin.Reported && f.Station is { } station ? GridElement.Find(model, station) : null;
            if (element is null || map is null || element.Kind == ElementKind.Switch) { unplaced++; continue; }
            if (placed.TryGetValue(element, out var list)) list.Add(f);
            else placed.Add(element, [f]);
        }
        return new(from, to, faults.Count,
            [.. placed.Select(p => new FaultPlace(p.Key, map!.At(model, p.Key), [.. p.Value.OrderByDescending(f => f.StartedAt)]))
                .OrderByDescending(p => p.Count).ThenByDescending(p => p.Last.StartedAt).ThenBy(p => p.Element.Id, StringComparer.Ordinal)],
            unplaced);
    }
}
