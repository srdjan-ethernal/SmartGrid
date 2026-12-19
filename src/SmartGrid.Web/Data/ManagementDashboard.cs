using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>SAIDI and SAIFI of one month, next to the same month a year before.</summary>
public sealed record MonthFigures(DateTime Month, double Saidi, double Saifi, double SaidiYearBefore, double SaifiYearBefore, int Outages);

/// <summary>
/// The few figures the management asks for, on one page: reliability by month against last year, what goes on now,
/// orders, planned works of the week, risky equipment and where the time of outages goes.
/// </summary>
public sealed record ManagementDashboard(
    DateTime Now, string Network, OperatingMode Mode,
    IReadOnlyList<MonthFigures> Months, double SaidiYear, double SaidiYearBefore, double SaifiYear, double SaifiYearBefore,
    int Running, int CustomersOut, int OpenOrders, int LateOrders, int Unassigned,
    int PlannedWeek, int PlannedCustomers, int PlannedUnnoticed,
    int RiskyAssets, IReadOnlyList<InvestmentPlace> TopPlaces,
    OutageReviewReport Review)
{
    public const int MonthsShown = 12, Week = 7, ReviewDays = 90, TopShown = 5;

    public string ModeName => ScadaAdministration.Name(Mode);
    public bool Real => Mode == OperatingMode.Live;
    public DateTime YearStart => new(Now.Year, 1, 1);

    /// <summary>Feeders where the latest N-1 check leaves somebody without supply until a repair. Null when there is no fresh check.</summary>
    public int? WeakFeeders { get; init; }

    public static async Task<ManagementDashboard> CreateAsync(GridEngine engine, OperatingMode mode, IDbContextFactory<DmsDb> factory,
        OutageReports outages, WorkOrders orders, AssetReports assets, ContingencyResult? contingency = null)
    {
        var (scope, now, model) = (engine.Scope, engine.Snapshot.Time, engine.Model);
        var thisMonth = new DateTime(now.Year, now.Month, 1);
        var first = thisMonth.AddMonths(-(MonthsShown - 1));
        var from = new DateTime(Math.Min(first.AddYears(-1).Ticks, new DateTime(now.Year - 1, 1, 1).Ticks));
        var report = await outages.ComputeAsync(scope, model.TotalCustomers, from, now.Date.AddDays(1), now);
        var byMonth = report.Outages.GroupBy(o => new DateTime(o.StartedAt.Year, o.StartedAt.Month, 1))
            .ToDictionary(g => g.Key, g => (Saidi: g.Sum(o => report.Shares[o.Id].Figures.Saidi), Saifi: g.Sum(o => report.Shares[o.Id].Figures.Saifi), Count: g.Count()));
        (double Saidi, double Saifi, int Count) Of(DateTime month) => byMonth.TryGetValue(month, out var f) ? f : (0, 0, 0);
        var months = Enumerable.Range(0, MonthsShown).Select(i => first.AddMonths(i))
            .Select(m => new MonthFigures(m, Of(m).Saidi, Of(m).Saifi, Of(m.AddYears(-1)).Saidi, Of(m.AddYears(-1)).Saifi, Of(m).Count)).ToList();

        // The year so far, against the same days of the year before.
        bool ThisYear(OutageRow o) => o.StartedAt >= new DateTime(now.Year, 1, 1);
        bool YearBefore(OutageRow o) => o.StartedAt >= new DateTime(now.Year - 1, 1, 1) && o.StartedAt < now.AddYears(-1);
        double Sum(Func<OutageRow, bool> which, Func<Reliability, double> figure) => report.Outages.Where(which).Sum(o => figure(report.Shares[o.Id].Figures));

        var running = await outages.RunningAsync(scope);
        await using var db = await factory.CreateDbContextAsync();
        var open = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Select(o => new { o.Status, o.PlannedTo, o.CrewId }).ToListAsync();
        var week = await orders.PlannedAsync(now, now.AddDays(Week));
        var planned = week.Where(w => w.Plan is { Status: not (WorkPlanStatus.Cancelled or WorkPlanStatus.Completed) }).ToList();
        var book = await assets.ReadSharedAsync(engine);
        var plan = await InvestmentPlan.CreateAsync(engine, assets, outages, mode, contingency);
        var review = await outages.ReviewsAsync(scope, now.AddDays(-ReviewDays), now, now);

        return new(now, SampleGrid.Shown(model.Name), mode, months,
            Sum(ThisYear, f => f.Saidi), Sum(YearBefore, f => f.Saidi), Sum(ThisYear, f => f.Saifi), Sum(YearBefore, f => f.Saifi),
            running.Count, running.Sum(o => o.CustomersOut),
            open.Count, open.Count(o => o.PlannedTo < now), open.Count(o => o.CrewId == null),
            planned.Count, planned.Sum(w => w.Program?.CustomersDark ?? 0), planned.Count(w => w.NeedsNotice),
            book.Assets.Count(v => v.Asset.Status == AssetStatus.InService && v.Assessment.Risk >= AssetRisk.High), [.. plan.Places.Take(TopShown)],
            review) { WeakFeeders = plan.Weak?.Count };
    }

    /// <summary>"+12%" or "−5%" against the year before, empty when there is nothing to compare.</summary>
    public static string Change(double now, double before) => before <= 0 ? "" : $"{(now - before) / before:+0%;−0%;0%}";
}
