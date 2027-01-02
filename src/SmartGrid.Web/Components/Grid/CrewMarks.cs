using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>Where a crew is, as far as its orders tell. Nothing follows the crew itself.</summary>
public enum CrewWhere
{
    /// <summary>At the place of the order it works on.</summary>
    Working,
    /// <summary>On the way to the place of its order.</summary>
    EnRoute,
    /// <summary>Not on the way anywhere; it was at the place of the order it finished last.</summary>
    LastPlace,
    /// <summary>Nothing recent says where it is.</summary>
    Unknown,
}

/// <param name="At">Point on the map, see <see cref="MapLayout.At"/>.</param>
public sealed record MarkedOrder(OrderRow Row, GridElement Element, DiagramPoint At);

/// <param name="Order">The order it works on or travels to; otherwise the one waiting for it, if any.</param>
/// <param name="Element">The place the crew is at or travels to, null when not known.</param>
/// <param name="Since">For the last place: when that order was finished.</param>
public sealed record MarkedCrew(CrewRow Crew, CrewWhere Where, OrderRow? Order, GridElement? Element, DiagramPoint? At, DateTime? Since)
{
    /// <summary>Has no order that is not finished.</summary>
    public bool Free => Order is null;
    /// <summary>At work in the last 24 hours, only when it is close to too much. See <see cref="CrewRest"/>.</summary>
    public double? Tired { get; init; }
}

/// <param name="Distance">Metres as the crow flies.</param>
public sealed record NearCrew(MarkedCrew Crew, double Distance);

/// <summary>Active orders and crews placed on the map from their orders.</summary>
/// <param name="Unplaced">Active orders for work outside the network or for an element that is no longer in it.</param>
public sealed record CrewMarks(IReadOnlyList<MarkedOrder> Orders, IReadOnlyList<MarkedCrew> Crews, int Unplaced)
{
    public static readonly CrewMarks None = new([], [], 0);

    /// <summary>An older last place says too little about where a crew is now.</summary>
    public static readonly TimeSpan LastPlaceFor = TimeSpan.FromHours(12);

    public static CrewMarks Create(GridModel model, DateTime now, IEnumerable<OrderRow> active, IEnumerable<CrewRow> crews, IEnumerable<OrderRow> lastFinished)
    {
        if (model.Map is not { } map) return None;
        var elements = GridElement.ByIdentifier(model);
        GridElement? Find(OrderRow o) => elements.GetValueOrDefault(o.Element.Trim());

        var orders = active.Where(o => o.IsActive).ToList();
        var placed = new List<MarkedOrder>();
        foreach (var o in orders)
            if (Find(o) is { } e) placed.Add(new(o, e, map.At(model, e)));

        var last = lastFinished.Where(o => o is { Status: OrderStatus.Done, CrewId: not null, FinishedAt: not null } && now - o.FinishedAt <= LastPlaceFor)
            .GroupBy(o => o.CrewId!.Value).ToDictionary(g => g.Key, g => g.MaxBy(o => o.FinishedAt)!);
        var marked = new List<MarkedCrew>();
        foreach (var crew in crews.Where(c => c.Active))
        {
            // What a crew does now comes first: work, then the way there, then work that waits for it.
            var mine = orders.Where(o => o.CrewId == crew.Id).OrderBy(o => o.Status switch { OrderStatus.Working => 0, OrderStatus.EnRoute => 1, _ => 2 })
                .ThenByDescending(o => o.Priority).ThenBy(o => o.PlannedFrom ?? o.CreatedAt).FirstOrDefault();
            if (mine is { Status: OrderStatus.Working or OrderStatus.EnRoute } && Find(mine) is { } target)
            {
                marked.Add(new(crew, mine.Status == OrderStatus.Working ? CrewWhere.Working : CrewWhere.EnRoute, mine, target, map.At(model, target), null));
                continue;
            }
            if (last.TryGetValue(crew.Id, out var done) && Find(done) is { } seen)
                marked.Add(new(crew, CrewWhere.LastPlace, mine, seen, map.At(model, seen), done.FinishedAt));
            else
                marked.Add(new(crew, CrewWhere.Unknown, mine, null, null, null));
        }
        return new(placed, marked, orders.Count - placed.Count);
    }

    /// <summary>Free crews with a known place, nearest first.</summary>
    public IReadOnlyList<NearCrew> Nearest(MapLayout map, DiagramPoint to, int count) =>
        [.. Crews.Where(c => c.Free && c.At is not null).Select(c => new NearCrew(c, map.Metres(c.At!.Value, to))).OrderBy(c => c.Distance).Take(count)];
}
