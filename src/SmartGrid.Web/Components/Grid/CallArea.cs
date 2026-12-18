using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>
/// Where the customers who call about the same likely fault live. The low-voltage network is not on the map, so the
/// houses are the best sign where to look: the fault is on the way from the station to them.
/// </summary>
/// <param name="Cluster">The common reason that the calls point to.</param>
/// <param name="LowFeeder">The 0.4 kV feeder that the calls point to, empty when it is not known.</param>
/// <param name="Center">In the units of the picture.</param>
/// <param name="Farthest">The house farthest from the station: the fault is at most that far.</param>
public sealed record CallArea(CallCluster Cluster, string LowFeeder, IReadOnlyList<CallPin> Pins, DiagramPoint Center, double Radius, CallPin Farthest)
{
    /// <summary>One house says nothing about a place.</summary>
    public const int MinPins = 2;

    public static IReadOnlyList<CallArea> Create(GridModel model, IReadOnlyList<CallCluster> suspects, IReadOnlyList<CallRow> open, IReadOnlyList<CallPin> pins)
    {
        if (model.Map is not { } map) return [];
        static bool Unexplained(CallRow c) => c is { Kind: CallKind.NoSupply, OutageId: null, OrderId: null, ClosedAt: null };
        var result = new List<CallArea>();
        foreach (var cluster in suspects)
        {
            var stations = cluster.Stations.ToHashSet();
            var mine = pins.Where(p => stations.Contains(p.Bus) && Unexplained(p.Call)).ToList();
            var feeder = "";
            if (cluster.Switch < 0)
            {
                // The feeder comes from every call of the station, also from those without a place.
                var id = model.Buses[cluster.Stations[0]].Id;
                feeder = CallAnalysis.LikelyLowFeeder(open.Where(c => Unexplained(c) && string.Equals(c.Station, id, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(c => c.LowFeeder).Select(g => KeyValuePair.Create(g.Key, g.Count())));
                // Houses on another feeder are another story.
                if (feeder != "") mine = [.. mine.Where(p => p.Call.LowFeeder == "" || p.Call.LowFeeder == feeder)];
            }
            if (mine.Count < MinPins) continue;
            var center = new DiagramPoint(mine.Average(p => p.At.X), mine.Average(p => p.At.Y));
            var radius = mine.Max(p => Distance(p.At, center));
            var farthest = mine.MaxBy(p => Distance(p.At, map.Buses[p.Bus]))!;
            result.Add(new(cluster, feeder, mine, center, radius, farthest));
        }
        return result;
    }

    /// <summary>For people, in metres, when the map knows them.</summary>
    public static string Reach(MapLayout map, CallPin p) =>
        $"{map.Metres(map.Buses[p.Bus], p.At):N0} m";

    private static double Distance(DiagramPoint a, DiagramPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
