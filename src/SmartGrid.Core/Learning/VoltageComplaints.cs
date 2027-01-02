namespace SmartGrid.Core.Learning;

/// <param name="Who">See <see cref="ReturningCalls.Who"/>; empty when the customer is not known.</param>
public sealed record VoltageCall(int Id, string Who, string Station, string LowFeeder, DateTime At);

/// <param name="Customers">Different ones.</param>
/// <param name="LowFeeder">All of them are on this 0.4 kV feeder; empty when they are not, or it is not known.</param>
/// <param name="Hour">Start of the six hours of the day in which most of them called, null when there is no such part.</param>
public sealed record VoltageComplaint(string Station, int Customers, string LowFeeder, int? Hour, IReadOnlyList<VoltageCall> Calls);

/// <summary>Stations from which several customers complain about the voltage. One of them may have a loose wire at home, three of them do not.</summary>
public static class VoltageComplaints
{
    public const int Days = 30, LeastCustomers = 3, PartHours = 6;

    public static IReadOnlyList<VoltageComplaint> Find(IEnumerable<VoltageCall> calls, DateTime now) =>
        [.. calls.Where(c => c.Station != "" && c.At >= now.AddDays(-Days) && c.At <= now).GroupBy(c => c.Station, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var all = g.OrderBy(c => c.At).ToList();
            var customers = all.Select(c => c.Who == "" ? $"#{c.Id}" : c.Who).Distinct().Count();
            var feeders = all.Select(c => c.LowFeeder).Distinct().ToList();
            var part = all.GroupBy(c => c.At.Hour / PartHours * PartHours).MaxBy(p => p.Count())!;
            return new VoltageComplaint(all[0].Station, customers, feeders.Count == 1 ? feeders[0] : "", all.Count > LeastCustomers && part.Count() * 3 >= all.Count * 2 ? part.Key : null, all);
        }).Where(v => v.Customers >= LeastCustomers).OrderByDescending(v => v.Customers).ThenBy(v => v.Station, StringComparer.Ordinal)];
}
