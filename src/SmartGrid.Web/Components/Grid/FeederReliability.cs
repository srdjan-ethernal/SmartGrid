using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>Reliability of one feeder in the period, for its own customers.</summary>
/// <param name="Customers">Of the feeder as the network is switched now.</param>
/// <param name="Saidi">Minutes without supply of an average customer of the feeder.</param>
/// <param name="Step">0 without outages, 1 below the average of the network, 2 above it, 3 more than twice the average.</param>
public sealed record FeederFigures(Feeder Feeder, int Customers, int Sustained, int Momentary, double CustomerMinutes, double Saidi, int Step, IReadOnlyList<OutageRow> Outages);

/// <summary>
/// How the feeders did in a period: the minutes without supply of their own customers, compared with the whole network.
/// An outage belongs to the feeder written on it, as in the report for the regulator.
/// </summary>
/// <param name="Saidi">Of the whole network, the yardstick for the colours.</param>
/// <param name="Unassigned">Outages without a feeder, or with one that is no longer in the network.</param>
public sealed record FeederReliability(DateTime From, DateTime To, double Saidi, IReadOnlyList<FeederFigures> Feeders, int Unassigned)
{
    public static readonly FeederReliability None = new(default, default, 0, [], 0);

    /// <summary>Periods to choose from, in months.</summary>
    public static readonly int[] Months = [3, 12, 36];

    private readonly Dictionary<int, FeederFigures> _of = Feeders.ToDictionary(f => f.Feeder.Index);

    public FeederFigures? Of(int feeder) => _of.GetValueOrDefault(feeder);

    /// <summary>The worst first.</summary>
    public IEnumerable<FeederFigures> Worst => Feeders.Where(f => f.CustomerMinutes > 0 || f.Momentary > 0).OrderByDescending(f => f.Saidi).ThenByDescending(f => f.Momentary);

    public static FeederReliability Create(GridModel model, Topology topology, OutageReport report)
    {
        var customers = new int[model.Feeders.Count];
        foreach (var b in model.Buses)
            if (topology.NodeFeeder[b.Index] is var f and >= 0) customers[f] += b.Customers;
        var byId = model.Feeders.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        var outages = report.Outages.Where(o => byId.ContainsKey(o.Feeder)).ToLookup(o => byId[o.Feeder].Index);
        var saidi = report.Total.Saidi;
        return new(report.From, report.To, saidi, [.. model.Feeders.Select(f =>
        {
            var mine = outages[f.Index].OrderByDescending(o => o.StartedAt).ToList();
            var minutes = mine.Sum(o => report.Shares[o.Id].Figures.CustomerMinutes);
            var own = customers[f.Index] > 0 ? minutes / customers[f.Index] : 0;
            var step = minutes <= 0 ? 0 : own > 2 * saidi ? 3 : own > saidi ? 2 : 1;
            return new FeederFigures(f, customers[f.Index], mine.Count(o => OutageReports.IsSustained(o, report.Now)),
                mine.Count(o => !OutageReports.IsSustained(o, report.Now)), minutes, own, step, mine);
        })], report.Outages.Count(o => !byId.ContainsKey(o.Feeder)));
    }

    public static string StepText(int step) => step switch
    {
        0 => L("bez dugih prekida"),
        1 => L("ispod proseka mreže"),
        2 => L("iznad proseka mreže"),
        _ => L("više od dvostrukog proseka"),
    };
}
