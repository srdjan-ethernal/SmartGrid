using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>The last review that somebody has read and kept.</summary>
public sealed record KeptStory(string Text, string User, DateTime At);

/// <summary>
/// The last days in words, for the management: how many outages, against the days before, which one was the greatest, where they repeat and
/// what the crews have done. Every number is counted from the records; a person reads it, corrects it and keeps it.
/// </summary>
public sealed class PeriodStory(AccessGuard guard, GridEngine engine, OutageReports outages, WorkFeed feed, IDbContextFactory<DmsDb> factory)
{
    public const int MaxLength = 4000;
    public static readonly IReadOnlyList<int> Periods = [7, 30, 90, 365];

    public async Task<string?> WriteAsync(int days)
    {
        if (await guard.RequireAsync(Roles.All) is null || !Periods.Contains(days)) return null;
        var (scope, now, customers) = (engine.Scope, engine.Snapshot.Time, engine.Model.TotalCustomers);
        var (from, before) = (now.AddDays(-days), now.AddDays(-2 * days));
        var present = await outages.ComputeAsync(scope, customers, from, now, now);
        var past = await outages.ComputeAsync(scope, customers, before, from, now);
        List<string> text = [];

        var (count, earlier) = (present.Outages.Count, past.Outages.Count);
        text.Add(count == 0 ? L($"Od {ShowDay(from)} do {ShowDay(now)} nije bilo prekida.")
            : L($"Od {ShowDay(from)} do {ShowDay(now)} prekida je bilo {count}, a u {days} dana pre toga {earlier}."));
        if (count > 0 || earlier > 0)
            text.Add(L($"Prosečan potrošač je bio bez napona {present.Total.Saidi:0.0} min (SAIDI), ranije {past.Total.Saidi:0.0} min{Direction(present.Total.Saidi, past.Total.Saidi)}."));
        await using var db = await factory.CreateDbContextAsync();
        // Without records from the beginning of the earlier period, the comparison would only show that nothing was written down.
        if (await db.Outages.AnyAsync(o => o.Scope == scope && o.StartedAt < before.AddDays(days / 4.0))
            && SaidiChange.Of(Weights(past), Weights(present), customers) is { } change) text.AddRange(Explain(change));
        if (present.Outages.MaxBy(o => present.Shares[o.Id].Figures.Saidi) is { } worst && present.Shares[worst.Id].Figures.Saidi > 0)
        {
            var cause = worst.Cause == OutageCause.Unknown ? L("uzrok još nije upisan") : L($"uzrok: {worst.Cause.Text().ToLowerInvariant()}");
            text.Add(L($"Najviše je uticao prekid {worst.Id} od {ShowShortTime(worst.StartedAt)} ({(worst.Feeder == "" ? worst.Device : worst.Feeder)}): {worst.Customers:N0} potrošača, {OutageStory.OutageLength(worst.Duration(now))}, {cause}."));
        }
        // Planned works are not faults, and must not be counted among the causes.
        var faults = present.Outages.Where(o => o.PlannedOrderId is null && o.Cause != OutageCause.Planned).ToList();
        if (count > faults.Count) text.Add(L($"Od toga je planiranih {count - faults.Count}."));
        if (faults.Where(o => o.Cause != OutageCause.Unknown).GroupBy(o => o.Cause).OrderByDescending(g => g.Count()).FirstOrDefault() is { } most && most.Count() > 1)
            text.Add(L($"Najčešći uzrok kvara: {most.Key.Text().ToLowerInvariant()}, {most.Count()} od {faults.Count}."));
        if (faults.Count(o => o.Cause == OutageCause.Unknown && o.EndedAt is not null) is > 0 and var open) text.Add(L($"Završenih prekida bez upisanog uzroka: {open}."));
        if (faults.Where(o => o.Feeder != "").GroupBy(o => o.Feeder).OrderByDescending(g => g.Count()).FirstOrDefault() is { } feeder && feeder.Count() > 1)
            text.Add(L($"Najviše kvarova je na izvodu {feeder.Key}: {feeder.Count()}."));

        var review = await outages.ReviewsAsync(scope, from, now, now);
        if (review.Reviews.Count > 1 && review.Biggest is { } big) text.Add(L($"Najviše vremena u prekidima ode na: {OutageReview.Text(big.Phase).ToLowerInvariant()} ({big.Share * 100:0}%)."));

        var done = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= from && o.FinishedAt <= now).Select(o => o.PersonHours).ToListAsync();
        var doneBefore = await db.Orders.AsNoTracking().CountAsync(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= before && o.FinishedAt < from);
        text.Add(L($"Ekipe su završile naloga: {done.Count} (ranije {doneBefore}), za {done.Sum():0.#} radnih sati."));
        var late = await db.Orders.AsNoTracking().CountAsync(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled && o.PlannedTo < now);
        if (late > 0) text.Add(L($"Naloga koji kasne: {late}."));
        var running = await outages.RunningAsync(scope);
        if (running.Count > 0) text.Add(L($"Sada traje prekida: {running.Count}, bez napona je {running.Sum(o => o.CustomersOut):N0} potrošača."));
        return string.Join("\n", text);
    }

    private static IReadOnlyList<OutageWeight> Weights(OutageReport r) => [.. r.Outages.Select(o => new OutageWeight(o.Id, o.Feeder, r.Shares[o.Id].Figures.CustomerMinutes, r.Shares[o.Id].Figures.SustainedInterruptions))];

    /// <summary>What has made the figure different: how many outages, how large and how long, and on which feeders.</summary>
    public static IReadOnlyList<string> Explain(SaidiChange c)
    {
        static string Signed(double minutes) => minutes.ToString("+0.0;−0.0;0.0");
        List<string> text = [L($"Odakle razlika od {Signed(c.Now - c.Before)} min: broj prekida {Signed(c.ByCount)}, potrošača po prekidu {Signed(c.BySize)}, dužina prekida {Signed(c.ByLength)}.")];
        if (c.CountByChance && c.CountNow != c.CountBefore) text.Add(L("Razlika u broju prekida je tako mala da može da bude slučajna."));
        if (c.OneOutage) text.Add(L($"Bez prekida {c.Largest.Id} SAIDI bi bio {c.WithoutLargest:0.0} min, ne veći nego ranije, pa je pogoršanje od tog jednog prekida."));
        if (c.Worse.Count > 0 && !c.OneOutage) text.Add(L($"Najviše su pogoršali izvodi: {string.Join(", ", c.Worse.Select(f => $"{f.Name} ({Signed(f.Minutes)})"))}."));
        if (c.Better.Count > 0) text.Add(L($"Najviše su popravili izvodi: {string.Join(", ", c.Better.Select(f => $"{f.Name} ({Signed(f.Minutes)})"))}."));
        return text;
    }

    /// <param name="offered">What the system had written, to see later what was changed.</param>
    public async Task<CommandResult> KeepAsync(int days, string offered, string final)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Pregled čuva dispečer ili administrator."));
        final = final.Trim();
        if (final == "" || final.Length > MaxLength) return new(false, L($"Pregled mora da ima bar jednu rečenicu, a najviše {MaxLength} znakova."));
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "summary", $"summary:{engine.Snapshot.Time:yyyy-MM-dd}:{days}", L($"Pregled za {days} dana"), final, new { days, offered, final }, offered.Trim() == final));
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, L("Pregled je sačuvan."));
    }

    public async Task<KeptStory?> LastAsync()
    {
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Proposals.AsNoTracking().Where(p => p.Scope == scope && p.Kind == "summary").OrderByDescending(p => p.Id).FirstOrDefaultAsync() is not { } row) return null;
        using var facts = JsonDocument.Parse(row.Facts);
        return new(facts.RootElement.TryGetProperty("final", out var text) ? text.GetString() ?? "" : row.Why, row.User, row.At);
    }

    private static string Direction(double now, double before) => before <= 0 ? "" : ManagementDashboard.Change(now, before) is var change && change != "" ? $" ({change})" : "";
}
