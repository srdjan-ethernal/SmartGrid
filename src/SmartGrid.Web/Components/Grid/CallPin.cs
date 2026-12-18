using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>An open call with a place on the map, and the station that supplies the customer.</summary>
public sealed record CallPin(CallRow Call, DiagramPoint At, int Bus)
{
    /// <summary>Calls whose place is known and in the units of the map. Others stay with their station only.</summary>
    public static IReadOnlyList<CallPin> Create(GridModel model, IEnumerable<CallRow> calls)
    {
        if (model.Map is not { } map) return [];
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        return [.. calls.Where(c => c.ClosedAt is null && c.MapX is not null && c.MapY is not null && buses.ContainsKey(c.Station))
            .Select(c => (Call: c, At: map.Picture(new(c.MapX!.Value, c.MapY!.Value))))
            .Where(x => x.At is not null)
            .Select(x => new CallPin(x.Call, x.At!.Value, buses[x.Call.Station]))];
    }
}
