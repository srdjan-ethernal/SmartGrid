using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A proposal that was refused or put off, and what has happened at the same place afterwards.</summary>
public sealed record ProposalMiss(string Title, DateTime At, bool Later, string User, int Outage, DateTime Happened);

/// <summary>
/// How the proposals have turned out, counted from the records: whether the work was done, whether a person has said that it was not true,
/// and whether what was refused has happened after all. It is only counting; no model learns from it.
/// </summary>
/// <param name="Missed">The newest first.</param>
public sealed record ProposalTrack(IReadOnlyList<ProposalStat> Kinds, IReadOnlyList<ProposalMiss> Missed)
{
    /// <summary>With fewer answers nothing is concluded.</summary>
    public const int Enough = 8;
    public const double Poor = 0.4;
    private const int MostMissed = 10;

    /// <summary>For so long an outage at the same place counts as what was warned of.</summary>
    private static TimeSpan? WarnsFor(string kind) => kind switch { "risk" => TimeSpan.FromDays(3), "cable" or "follow" or "repeated" or "job" => TimeSpan.FromDays(90), _ => null };

    public static async Task<ProposalTrack> ReadAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-Proposals.StatDays);
        var rows = (await db.Proposals.AsNoTracking().Where(r => r.Scope == scope && r.At >= since).OrderBy(r => r.Id).ToListAsync()).Where(r => !Proposals.Elsewhere.Contains(r.Kind)).ToList();
        if (rows.Count == 0) return new([], []);
        var ids = rows.Where(r => r.OrderId is not null).Select(r => r.OrderId!.Value).Distinct().ToList();
        var orders = await db.Orders.AsNoTracking().Where(o => ids.Contains(o.Id)).Select(o => new { o.Id, o.Status }).ToDictionaryAsync(o => o.Id, o => o.Status);

        // Only what was refused or put off, and names a place, is compared with later faults.
        var doubtful = rows.Where(r => r.Decision != ProposalDecision.Accepted && WarnsFor(r.Kind) is not null).ToList();
        var places = new Dictionary<long, (string Feeder, string Element)>();
        if (doubtful.Count > 0)
        {
            int Number(ProposalRow r) => int.TryParse(r.Key.Split(':').ElementAtOrDefault(1), out var n) ? n : 0;
            var after = doubtful.Where(r => r.Kind == "follow").Select(Number).ToList();
            var jobs = doubtful.Where(r => r.Kind == "job").Select(Number).ToList();
            var ofOrder = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && after.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Element);
            var ofAsset = await db.Assets.AsNoTracking().Where(a => a.Scope == scope && jobs.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Element);
            foreach (var r in doubtful)
                places[r.Id] = r.Kind switch
                {
                    "risk" or "cable" => (r.Key.Split(':').ElementAtOrDefault(1) ?? "", ""),
                    "repeated" => ("", r.Key.Split(':').ElementAtOrDefault(1) ?? ""),
                    "follow" => ("", ofOrder.GetValueOrDefault(Number(r), "")),
                    _ => ("", ofAsset.GetValueOrDefault(Number(r), "")),
                };
        }
        var faults = places.Count == 0 ? [] : await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.StartedAt >= since && o.PlannedOrderId == null && o.Origin != OutageOrigin.Switching)
            .OrderBy(o => o.StartedAt).Select(o => new { o.Id, o.StartedAt, o.Feeder, o.Section, o.Device }).ToListAsync();

        List<ProposalMiss> missed = [];
        var verdicts = new Dictionary<long, bool>();
        foreach (var r in rows)
        {
            if (r.Decision == ProposalDecision.Accepted)
            {
                // Without an order the person has taken it over or let it be written at once; with one, the work has to end first.
                if (r.OrderId is not { } id || !orders.TryGetValue(id, out var status)) verdicts[r.Id] = true;
                else if (status is OrderStatus.Done or OrderStatus.Cancelled) verdicts[r.Id] = status == OrderStatus.Done;
                continue;
            }
            if (places.TryGetValue(r.Id, out var p) && (p.Feeder != "" || p.Element != ""))
            {
                var until = r.At + WarnsFor(r.Kind)!.Value;
                var fault = faults.FirstOrDefault(o => o.StartedAt > r.At && o.StartedAt <= until && (p.Element != "" ? Same(o.Section, p.Element) || Same(o.Device, p.Element) : Same(o.Feeder, p.Feeder)));
                if (fault is not null)
                {
                    verdicts[r.Id] = true;
                    missed.Add(new(r.Title, r.At, r.Decision == ProposalDecision.Later, r.User, fault.Id, fault.StartedAt));
                    continue;
                }
            }
            if (r.Decision == ProposalDecision.Rejected && r.Reason is "known" or "wrong" or "minor") verdicts[r.Id] = r.Reason == "known";
        }
        var kinds = rows.GroupBy(r => r.Kind).Select(g => new ProposalStat(g.Key, g.Count(r => r.Decision == ProposalDecision.Accepted), g.Count(r => r.Decision == ProposalDecision.Later), g.Count(r => r.Decision == ProposalDecision.Rejected),
            g.Where(r => r.Reason != "").GroupBy(r => r.Reason).OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault(),
            g.Count(r => verdicts.TryGetValue(r.Id, out var right) && right), g.Count(r => verdicts.TryGetValue(r.Id, out var right) && !right)));
        return new([.. kinds.OrderByDescending(s => s.Accepted + s.Later + s.Rejected)], [.. missed.OrderByDescending(m => m.Happened).Take(MostMissed)]);
    }

    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
