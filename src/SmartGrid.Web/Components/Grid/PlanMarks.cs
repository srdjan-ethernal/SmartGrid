using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>One planned job: the place of work and the stations that stay without supply, as the program calculated them.</summary>
public sealed record PlannedPlace(PlannedOutage Work, GridElement Element, DiagramPoint At, IReadOnlyList<int> Dark, IReadOnlyList<int> Brief)
{
    public int Order => Work.Order.Id;
    public DateTime From => Work.Order.PlannedFrom!.Value;
    public DateTime To => Work.Order.PlannedTo ?? From;
    /// <summary>Without a program nobody knows yet who stays without supply.</summary>
    public bool Calculated => Work.Program is not null;
    public int Customers => Work.Program?.CustomersDark ?? 0;
}

/// <summary>
/// Planned work without voltage in a period: where it is and who stays without supply. Cancelled and finished work is
/// not shown.
/// </summary>
/// <param name="Works">In the order of their start.</param>
/// <param name="Unplaced">Work on an element that is not in the network in use.</param>
public sealed record PlanMarks(DateTime From, DateTime To, IReadOnlyList<PlannedPlace> Works, int Unplaced)
{
    public static readonly PlanMarks None = new(default, default, [], 0);

    /// <summary>Periods to choose from, in days from the start of today.</summary>
    public static readonly int[] Days = [1, 7, 30];

    /// <summary>Stations without supply during some work, and those only for the switching.</summary>
    public HashSet<int> Dark { get; } = [.. Works.SelectMany(w => w.Dark)];
    public HashSet<int> Brief { get; } = [.. Works.SelectMany(w => w.Brief)];

    private readonly Dictionary<(ElementKind, int), PlannedPlace> _first = Works.GroupBy(w => (w.Element.Kind, w.Element.Index)).ToDictionary(g => g.Key, g => g.First());

    /// <summary>The first work at the element in the period.</summary>
    public PlannedPlace? Of(ElementKind kind, int index) => _first.GetValueOrDefault((kind, index));

    public static string Period(int days) => days switch { 1 => L("Danas"), _ => L($"{days} dana") };

    public static PlanMarks Create(GridModel model, IReadOnlyList<PlannedOutage> works, DateTime from, DateTime to)
    {
        var map = model.Map;
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<int> Indexes(IEnumerable<WorkStation>? stations) => [.. (stations ?? []).Select(s => buses.GetValueOrDefault(s.Id, -1)).Where(i => i >= 0).Distinct()];
        var placed = new List<PlannedPlace>();
        var unplaced = 0;
        foreach (var w in works.Where(w => w.Order.PlannedFrom is not null && w.Order.Status != OrderStatus.Cancelled
                     && w.Status is not (WorkPlanStatus.Cancelled or WorkPlanStatus.Completed)))
        {
            if (map is null || GridElement.Find(model, w.Order.Element.Trim()) is not { } element) { unplaced++; continue; }
            placed.Add(new(w, element, map.At(model, element), Indexes(w.Program?.Dark), Indexes(w.Program?.Brief)));
        }
        return new(from, to, [.. placed.OrderBy(p => p.From).ThenBy(p => p.Order)], unplaced);
    }
}
