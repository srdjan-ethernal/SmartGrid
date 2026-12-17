using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <param name="Buses">Stations of the outage that are still without supply.</param>
/// <param name="Bus">Where it is written on the map: the station of the apparatus that opened, or the first station.</param>
public sealed record MarkedOutage(OutageRow Row, IReadOnlyList<int> Buses, int Bus);

/// <param name="NoSupply">Calls that say there is no supply.</param>
/// <param name="Danger">At least one call reports danger.</param>
public sealed record MarkedCalls(int Bus, int Count, int NoSupply, bool Danger);

/// <summary>Running outages and open calls placed on the network, and what the calls point to.</summary>
/// <param name="Elsewhere">Open calls whose station is not in this network or not known.</param>
public sealed record MapMarks(IReadOnlyList<MarkedOutage> Outages, IReadOnlyDictionary<int, MarkedCalls> Calls, int Elsewhere, IReadOnlyList<CallCluster> Suspects)
{
    public static readonly MapMarks None = new([], new Dictionary<int, MarkedCalls>(), 0, []);

    public int OpenCalls => Calls.Values.Sum(c => c.Count) + Elsewhere;

    public static MapMarks Create(GridModel model, Topology topology, IEnumerable<OutageRow> outages, IEnumerable<CallRow> calls)
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in model.Buses) index.TryAdd(b.Id, b.Index);

        var marked = new List<MarkedOutage>();
        foreach (var o in outages.Where(o => o.EndedAt is null))
        {
            var buses = o.Stations.Where(s => s.To is null).Select(s => index.GetValueOrDefault(s.Station, -1)).Where(b => b >= 0).Distinct().ToList();
            if (buses.Count == 0) continue;
            // The apparatus that opened stands in a station; a fault in the low-voltage network is the station itself.
            var sw = model.FindSwitch(o.Device);
            var at = sw >= 0 && !model.IsSupplySwitch(sw) ? model.Switches[sw].Bus : index.GetValueOrDefault(o.Device, buses[0]);
            marked.Add(new(o, buses, at));
        }

        var open = calls.Where(c => c.ClosedAt is null).ToList();
        var placed = open.Where(c => index.ContainsKey(c.Station)).GroupBy(c => index[c.Station])
            .ToDictionary(g => g.Key, g => new MarkedCalls(g.Key, g.Count(), g.Count(c => c.Kind == CallKind.NoSupply), g.Any(c => c.Kind == CallKind.Danger)));
        // The same calls as on the page of calls: without an outage or an order that would explain them.
        var unexplained = open.Where(c => c is { Kind: CallKind.NoSupply, OutageId: null, OrderId: null } && index.ContainsKey(c.Station))
            .GroupBy(c => index[c.Station]).ToDictionary(g => g.Key, g => g.Count());
        return new(marked, placed, open.Count(c => !index.ContainsKey(c.Station)), CallAnalysis.Suspect(model, topology, unexplained));
    }
}
