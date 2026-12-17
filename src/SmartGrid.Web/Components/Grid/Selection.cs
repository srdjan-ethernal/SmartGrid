using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

public enum SelectionKind { Bus, Branch, Switch, SupplyBus, SupplyElement }

/// <param name="Index">For a switch, its number in either network, see <see cref="GridModel.SupplySwitchNumber"/>.</param>
public sealed record Selection(SelectionKind Kind, int Index)
{
    /// <summary>It belongs to the 110 and 35 kV network.</summary>
    public bool IsAbove(GridModel model) => Kind is SelectionKind.SupplyBus or SelectionKind.SupplyElement || (Kind == SelectionKind.Switch && model.IsSupplySwitch(Index));

    /// <summary>Identifier of an element of the medium-voltage network, null for the 110 and 35 kV network.</summary>
    public string? Id(GridModel model) => IsAbove(model) ? null : Kind switch
    {
        SelectionKind.Bus => model.Buses[Index].Id,
        SelectionKind.Branch => model.Branches[Index].Id,
        _ => model.Switches[Index].Id,
    };

    /// <summary>By the identifier, first in the medium-voltage network.</summary>
    public static Selection? Find(GridModel model, string? id)
    {
        if (GridElement.Find(model, id) is { } e)
            return new(e.Kind switch { ElementKind.Station => SelectionKind.Bus, ElementKind.Section => SelectionKind.Branch, _ => SelectionKind.Switch }, e.Index);
        if (model.Supply is not { } net || id?.Trim() is not { Length: > 0 } wanted) return null;
        bool Same(string other) => string.Equals(other, wanted, StringComparison.OrdinalIgnoreCase);
        if (net.Switches.FirstOrDefault(s => s.IsOperable && Same(s.Id)) is { } sw) return new(SelectionKind.Switch, model.SupplySwitchNumber(sw.Index));
        if (net.Buses.FirstOrDefault(b => Same(b.Id)) is { } bus) return new(SelectionKind.SupplyBus, bus.Index);
        return net.Elements.FirstOrDefault(x => Same(x.Id)) is { } element ? new(SelectionKind.SupplyElement, element.Index) : null;
    }
}
