using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

/// <summary>
/// Routes drawn on the map and not saved yet, as turning points in the units of the picture. Branch is the section
/// being drawn now, -1 when none is.
/// </summary>
public sealed record RouteDraft(int Branch, IReadOnlyDictionary<int, IReadOnlyList<DiagramPoint>> Turns)
{
    public static RouteDraft Start(MapLayout map, int branch, RouteDraft? before) =>
        new(branch, new Dictionary<int, IReadOnlyList<DiagramPoint>>(before?.Turns ?? new Dictionary<int, IReadOnlyList<DiagramPoint>>())
        {
            [branch] = before?.Turns.GetValueOrDefault(branch) ?? map.Turns(branch),
        });

    public IReadOnlyList<DiagramPoint> Current => Turns.GetValueOrDefault(Branch) ?? [];

    public RouteDraft With(IReadOnlyList<DiagramPoint> turns) =>
        this with { Turns = new Dictionary<int, IReadOnlyList<DiagramPoint>>(Turns) { [Branch] = turns } };

    /// <summary>The line of a drawn section, from one station through the turns to the other.</summary>
    public static DiagramPoint[] Line(MapLayout map, Branch b, IReadOnlyList<DiagramPoint> turns) => [map.Buses[b.From], .. turns, map.Buses[b.To]];

    /// <summary>Sections whose route differs from the one in use.</summary>
    public IReadOnlyList<int> Changed(MapLayout map) => [.. Turns.Where(t => !t.Value.SequenceEqual(map.Turns(t.Key))).Select(t => t.Key).Order()];
}
