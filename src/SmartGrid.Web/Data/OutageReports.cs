using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <param name="Count">Outages with at least one interruption longer than three minutes.</param>
public sealed record OutageGroup(string Name, int Count, Reliability Figures);

/// <summary>What one outage adds to the figures, next to the others.</summary>
/// <param name="Repeated">Its customers who were already without supply because of another outage, and are counted there.</param>
public sealed record OutageShare(Reliability Figures, int Repeated);

/// <param name="To">The first day after the period.</param>
/// <param name="Shares">By number of the outage.</param>
public sealed record OutageReport(DateTime From, DateTime To, DateTime Now, IReadOnlyList<OutageRow> Outages, Reliability Total,
    IReadOnlyList<OutageGroup> ByKind, IReadOnlyList<OutageGroup> ByCause, IReadOnlyList<OutageGroup> ByFeeder, IReadOnlyDictionary<int, OutageShare> Shares);

/// <summary>An outage that was not planned, with what is needed to put it on the map.</summary>
/// <param name="Section">The faulty section, once it has been found.</param>
/// <param name="Station">The first station without supply, for a fault in the low-voltage network.</param>
public sealed record PastFault(int Id, DateTime StartedAt, OutageOrigin Origin, OutageCause Cause, bool ForceMajeure, string Feeder, string? Section, string? Station);

/// <summary>Reads outages and computes reliability. An outage belongs to the period in which it began.</summary>
public sealed class OutageReports(IDbContextFactory<DmsDb> factory)
{
    /// <summary>Outages that began in the period and were not planned work. Texts and stations are left out, there can be thousands.</summary>
    public async Task<IReadOnlyList<PastFault>> FaultsAsync(string scope, DateTime from, DateTime to)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Outages.AsNoTracking()
            .Where(o => o.Scope == scope && o.StartedAt >= from && o.StartedAt < to && o.Cause != OutageCause.Planned && o.PlannedOrderId == null)
            .OrderBy(o => o.StartedAt)
            .Select(o => new PastFault(o.Id, o.StartedAt, o.Origin, o.Cause, o.ForceMajeure, o.Feeder, o.Section,
                o.Origin == OutageOrigin.Reported ? o.Stations.OrderBy(s => s.Position).Select(s => s.Station).FirstOrDefault() : null))
            .ToListAsync();
    }

    /// <summary>
    /// What the journal of the network and the orders of the outage wrote while it lasted, a few minutes before and after
    /// included: the protection that tripped, the switching and the work.
    /// </summary>
    public async Task<IReadOnlyList<Components.Grid.ReplayEntry>> ReplayEntriesAsync(OutageRow outage, OperatingMode mode, DateTime now)
    {
        var (from, to) = (outage.StartedAt.AddMinutes(-5), (outage.EndedAt ?? now).AddMinutes(5));
        await using var db = await factory.CreateDbContextAsync();
        var journal = await db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Time >= from && e.Time <= to)
            .OrderBy(e => e.Time).Take(5000).Select(e => new { e.Time, e.Source, e.Text, e.Severity }).ToListAsync();
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == outage.Scope && o.OutageId == outage.Id).Select(o => o.Id).ToListAsync();
        var log = orders.Count == 0 ? [] : await db.OrderLog.AsNoTracking().Where(l => orders.Contains(l.OrderId) && l.Time >= from && l.Time <= to)
            .OrderBy(l => l.Time).Take(1000).Select(l => new { l.Time, l.OrderId, l.User, l.Text }).ToListAsync();
        return [.. journal.Where(e => Components.Grid.OutageReplay.About(outage, e.Text)).Select(e => new Components.Grid.ReplayEntry(e.Time, e.Source, e.Text, e.Severity >= Severity.Warning)),
            .. log.Select(l => new Components.Grid.ReplayEntry(l.Time, L($"Nalog {l.OrderId}"), l.User == "" ? WorkOrders.LogText(l.Text) : $"{WorkOrders.LogText(l.Text)} ({l.User})"))];
    }

    /// <summary>The report about one outage, as it stands now. Null when there is no such outage in this mode of work.</summary>
    public async Task<OutageStatement?> StatementAsync(GridEngine engine, OperatingMode mode, int id, string user)
    {
        if (await FindAsync(engine.Scope, id) is not { } outage) return null;
        var now = engine.Snapshot.Time;
        var (share, _) = await ShareAsync(outage, engine.Model.TotalCustomers, now);
        var events = await ReplayEntriesAsync(outage, mode, now);
        await using var db = await factory.CreateDbContextAsync();
        var calls = await db.Calls.CountAsync(c => c.Scope == outage.Scope && c.OutageId == id);
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == outage.Scope && o.OutageId == id).OrderBy(o => o.Id)
            .Select(o => new { o.Id, o.Title, o.Status }).ToListAsync();
        return new(outage, share.Figures, share.Repeated, SampleGrid.Shown(engine.Model.Name), mode, ScadaAdministration.Name(mode), now, DateTime.Now, user, calls,
            [.. orders.Select(o => new StatementOrder(o.Id, o.Title, o.Status.Text()))], [.. events.OrderBy(e => e.Time)]);
    }

    /// <summary>Reliability of the period, next to the period of the same length just before.</summary>
    /// <param name="to">The first day after the period.</param>
    public async Task<ReliabilityStatement> PeriodStatementAsync(GridEngine engine, OperatingMode mode, DateTime from, DateTime to, string user)
    {
        var (now, customers) = (engine.Snapshot.Time, engine.Model.TotalCustomers);
        var (beforeFrom, beforeTo) = ReliabilityStatement.PeriodBefore(from, to);
        return new(await ComputeAsync(engine.Scope, customers, from, to, now), await ComputeAsync(engine.Scope, customers, beforeFrom, beforeTo, now),
            SampleGrid.Shown(engine.Model.Name), mode, ScadaAdministration.Name(mode), DateTime.Now, user);
    }

    /// <summary>Finished unplanned outages of the last years that lasted longer than a short break.</summary>
    public async Task<IReadOnlyList<PastOutage>> HistoryAsync(string scope, DateTime now)
    {
        var since = now.AddYears(-RestorationEstimate.Years);
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Outages.AsNoTracking()
            .Where(o => o.Scope == scope && o.EndedAt != null && o.StartedAt >= since && o.PlannedOrderId == null && o.Cause != OutageCause.Planned)
            .Select(o => new { o.Origin, o.Cause, o.StartedAt, EndedAt = o.EndedAt!.Value,
                Work = db.Orders.Where(x => x.OutageId == o.Id && x.StartedAt != null).Min(x => x.StartedAt) })
            .ToListAsync();
        return [.. rows.Where(r => r.EndedAt - r.StartedAt > GridEngine.SustainedInterruption)
            .Select(r => new PastOutage(r.Origin, r.Cause, r.EndedAt - r.StartedAt, r.Work is { } w && w >= r.StartedAt && w <= r.EndedAt ? w - r.StartedAt : null) { StartedAt = r.StartedAt })];
    }

    /// <summary>The first order opened for each outage, with its log and crew.</summary>
    private static async Task<Dictionary<int, OrderRow>> OrdersOfAsync(DmsDb db, IReadOnlyCollection<int> outages) =>
        (await db.Orders.AsNoTracking().Include(o => o.Log).Include(o => o.Crew).Where(o => o.OutageId != null && outages.Contains(o.OutageId.Value)).ToListAsync())
            .GroupBy(o => o.OutageId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(o => o.CreatedAt).ThenBy(o => o.Id).First());

    /// <summary>The estimate of the system for every outage that still goes on; null where there is too little history.</summary>
    public async Task<IReadOnlyDictionary<int, RestorationEstimate?>> EstimatesAsync(string scope, DateTime now)
    {
        var running = await RunningAsync(scope);
        if (running.Count == 0) return new Dictionary<int, RestorationEstimate?>();
        var history = await HistoryAsync(scope, now);
        await using var db = await factory.CreateDbContextAsync();
        var orders = await OrdersOfAsync(db, [.. running.Select(o => o.Id)]);
        var check = EstimateCheck.Of(history);
        return running.ToDictionary(o => o.Id, o => RestorationEstimate.Create(o, orders.GetValueOrDefault(o.Id), history, now, check));
    }

    /// <summary>How the times that dispatchers wrote down in the last years have turned out.</summary>
    public async Task<WrittenEstimates?> WrittenAsync(string scope, DateTime now)
    {
        var since = now.AddYears(-RestorationEstimate.Years);
        await using var db = await factory.CreateDbContextAsync();
        return WrittenEstimates.Of((await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.StartedAt >= since && o.EndedAt != null && o.EstimatedAt != null && o.PlannedOrderId == null && o.Cause != OutageCause.Planned)
            .Select(o => new { Said = o.EstimatedAt!.Value, Ended = o.EndedAt!.Value }).ToListAsync()).Select(o => (o.Said, o.Ended)));
    }

    /// <summary>The estimate of the system for one outage that still goes on.</summary>
    public async Task<RestorationEstimate?> EstimateAsync(string scope, OutageRow outage, DateTime now)
    {
        if (outage.EndedAt is not null) return null;
        var history = await HistoryAsync(scope, now);
        await using var db = await factory.CreateDbContextAsync();
        return RestorationEstimate.Create(outage, (await OrdersOfAsync(db, [outage.Id])).GetValueOrDefault(outage.Id), history, now, EstimateCheck.Of(history));
    }

    /// <summary>What similar outages of the past say about this one.</summary>
    public async Task<FaultMemoryView?> SimilarAsync(GridEngine engine, OutageRow outage)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await FaultMemory.FindAsync(db, engine, outage);
    }

    /// <summary>How returning the supply without a repair has ended before.</summary>
    public async Task<ReturnAdvice?> ReturnAdviceAsync(GridEngine engine, OutageRow outage)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await ReturnAdvice.FindAsync(db, engine, outage);
    }

    public async Task<OutageReview?> ReviewAsync(string scope, int id, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await Query(db, scope).FirstOrDefaultAsync(o => o.Id == id) is not { } outage) return null;
        return OutageReview.Create(outage, (await OrdersOfAsync(db, [id])).GetValueOrDefault(id), now);
    }

    /// <summary>Finished unplanned outages that began in the period and lasted longer than a short break.</summary>
    /// <param name="to">The first moment after the period.</param>
    public async Task<OutageReviewReport> ReviewsAsync(string scope, DateTime from, DateTime to, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        var outages = (await Query(db, scope).Where(o => o.StartedAt >= from && o.StartedAt < to && o.EndedAt != null && o.PlannedOrderId == null && o.Cause != OutageCause.Planned)
            .ToListAsync()).Where(o => IsSustained(o, now)).ToList();
        var orders = await OrdersOfAsync(db, [.. outages.Select(o => o.Id)]);
        return OutageReviewReport.Create(from, to, [.. outages.OrderBy(o => o.StartedAt).Select(o => OutageReview.Create(o, orders.GetValueOrDefault(o.Id), now))]);
    }

    /// <summary>When faults come, from the last years and not only from one period.</summary>
    public async Task<BusyTimes> BusyTimesAsync(string scope, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await FaultHours.FindAsync(db, scope, now);
    }

    /// <summary>When urgent work finds every crew away.</summary>
    public async Task<SmartGrid.Core.Learning.CrewShortage?> CrewShortageAsync(string scope, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await CrewShortages.FindAsync(db, scope, now);
    }

    /// <summary>Important customers that lose the supply more often than the others.</summary>
    public async Task<IReadOnlyList<KeyTrouble>> KeyTroublesAsync(string scope, DateTime now, int stations)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await KeyTroubles.FindAsync(db, scope, now, stations);
    }

    public async Task<IReadOnlyList<OutageRow>> RunningAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db, scope).Where(o => o.EndedAt == null).ToListAsync();
    }

    public async Task<int> CountRunningAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Outages.CountAsync(o => o.Scope == scope && o.EndedAt == null);
    }

    public async Task<OutageRow?> FindAsync(string scope, int id)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db, scope).FirstOrDefaultAsync(o => o.Id == id);
    }

    public async Task<OutageReport> ComputeAsync(string scope, int totalCustomers, DateTime from, DateTime to, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        // Customers of an outage that began before the period may be without supply twice, and then the first one counts them.
        var all = await Query(db, scope).Where(o => o.StartedAt < to && (o.StartedAt >= from || o.EndedAt == null || o.EndedAt >= from)).ToListAsync();
        var outages = all.Where(o => o.StartedAt >= from).ToList();
        var shares = Shares(all, now);
        Reliability Figures(IEnumerable<OutageRow> rows)
        {
            var list = rows.ToList();
            return OutageStatistics.Sum(list.SelectMany(o => shares[o.Id]), totalCustomers, list.Sum(o => o.EnergyKwh));
        }
        IReadOnlyList<OutageGroup> Group(Func<OutageRow, string> key) => [.. outages.GroupBy(key)
            .Select(g => new OutageGroup(g.Key, g.Count(o => IsSustained(o, now)), Figures(g)))
            .OrderByDescending(g => g.Figures.CustomerMinutes).ThenByDescending(g => g.Count)];
        return new(from, to, now, outages, Figures(outages), Group(Kind), Group(o => o.Cause.Text()),
            Group(o => o.Feeder == "" ? L("Bez izvoda") : L($"Izvod {o.Feeder}")), outages.ToDictionary(o => o.Id, o => new OutageShare(Figures([o]), shares[o.Id].Sum(s => s.Repeated))));
    }

    /// <summary>The same for one outage, and the numbers of the outages that have customers in common with it.</summary>
    public async Task<(OutageShare Share, IReadOnlyList<int> Together)> ShareAsync(OutageRow outage, int totalCustomers, DateTime now)
    {
        await using var db = await factory.CreateDbContextAsync();
        var stations = outage.Stations.Select(s => s.Station).Distinct().ToList();
        var (from, to) = (outage.StartedAt, outage.EndedAt ?? DateTime.MaxValue);
        IQueryable<OutageRow> Others() => Query(db, outage.Scope).Where(o => o.Id != outage.Id && o.StartedAt <= to && (o.EndedAt == null || o.EndedAt >= from) && o.Stations.Any(s => stations.Contains(s.Station)));
        // Only a low-voltage outage shares customers with others, and it may have begun with one that is over by now.
        var low = outage.Origin == OutageOrigin.Reported ? [] : await Others().Where(o => o.Origin == OutageOrigin.Reported).ToListAsync();
        if (low.Count > 0) (from, to) = (low.Append(outage).Min(o => o.StartedAt), low.Append(outage).Max(o => o.EndedAt ?? DateTime.MaxValue));
        var others = outage.Origin == OutageOrigin.Reported || low.Count > 0 ? await Others().ToListAsync() : [];
        var shares = Shares([outage, .. others], now)[outage.Id].ToList();
        bool Meets(InterruptionRow a, InterruptionRow b) => a.Station == b.Station && a.From <= (b.To ?? now) && b.From <= (a.To ?? now);
        return (new(OutageStatistics.Sum(shares, totalCustomers, outage.EnergyKwh), shares.Sum(s => s.Repeated)),
            [.. others.Where(o => (o.Origin == OutageOrigin.Reported) != (outage.Origin == OutageOrigin.Reported) && o.Stations.Any(a => outage.Stations.Any(b => Meets(a, b)))).Select(o => o.Id).Order()]);
    }

    private static ILookup<int, InterruptionShare> Shares(IEnumerable<OutageRow> outages, DateTime now)
    {
        var all = outages.SelectMany(o => o.Interruptions().Select(i => (o.Id, Interruption: i))).ToList();
        return OutageStatistics.Shares([.. all.Select(x => x.Interruption)], now).Zip(all).ToLookup(x => x.Second.Id, x => x.First);
    }

    public static string Kind(OutageRow o) => o.Cause == OutageCause.Planned ? L("Planirani") : o.ForceMajeure ? L("Neplanirani, viša sila") : L("Neplanirani");

    public static bool IsSustained(OutageRow o, DateTime now) =>
        o.Stations.Any(s => (s.To ?? now) - s.From > GridEngine.SustainedInterruption);

    /// <summary>For the report to the regulator, and for anybody who wants to check the figures.</summary>
    public static byte[] Export(OutageReport report, string network, string mode) => ExcelTables.Export(
        new("Pokazatelji", ["Grupa", "Dugih prekida", "SAIDI (min)", "SAIFI", "CAIDI (min)", "MAIFI", "Neisporučeno (kWh)"],
            [Row(L("Ukupno"), report.Outages.Count(o => IsSustained(o, report.Now)), report.Total),
             .. Rows(L("Vrsta"), report.ByKind), .. Rows(L("Uzrok"), report.ByCause), .. Rows(L("Izvod"), report.ByFeeder)]),
        new("Prekidi", ["Broj", "Početak", "Kraj", "Trajanje (min)", "Vrsta", "Nastanak", "Uzrok", "Izvod", "Aparat", "Deonica u kvaru", "Stanica", "Potrošača", "SAIDI (min)", "SAIFI", "Neisporučeno (kWh)", "Napomena", "Izvod 0,4 kV", "Već brojano potrošača"],
            report.Outages.Select(o =>
            {
                var (f, repeated) = report.Shares[o.Id];
                return new object?[] { o.Id, o.StartedAt, o.EndedAt, Math.Round(o.Duration(report.Now).TotalMinutes, 1), Kind(o), o.Origin.Text(), o.Cause.Text(), o.Feeder, o.Device,
                    o.Section, o.Stations.Select(s => s.Station).Distinct().Count(), o.Customers, Math.Round(f.Saidi, 3), Math.Round(f.Saifi, 4), Math.Round(o.EnergyKwh, 1), o.Note, o.LowFeeder, repeated };
            })),
        new("Stanice", ["Prekid", "Stanica", "Naziv", "Potrošača", "Od", "Do", "Trajanje (min)"],
            report.Outages.SelectMany(o => o.Stations.OrderBy(s => s.Position).Select(s =>
                new object?[] { o.Id, s.Station, s.Name, s.Customers, s.From, s.To, Math.Round(((s.To ?? report.Now) - s.From).TotalMinutes, 1) }))),
        new("Podaci", ["Podatak", "Vrednost"],
            [[L("Mreža"), network], [L("Režim rada"), mode], [L("Od dana"), report.From.ToString(DayFormat)], [L("Do dana"), report.To.AddDays(-1).ToString(DayFormat)],
             [L("Izračunato"), report.Now.ToString(DayTimeFormat)], [L("Ukupno potrošača"), report.Total.TotalCustomers],
             [L("Pravilo"), L("Prekidi do 3 minuta su kratki i ulaze samo u MAIFI. Prekid pripada periodu u kome je počeo. Prekidi u toku računaju se do trenutka izveštaja. Potrošač koji je bez napona zbog kvara u niskom naponu, a i njegova stanica ostane bez napona, broji se jednom, uz prekid koji je počeo prvi. Takvi su u koloni „Već brojano potrošača“.")]]));

    private static IEnumerable<object?[]> Rows(string kind, IReadOnlyList<OutageGroup> groups) =>
        groups.Select(g => Row($"{kind}: {g.Name}", g.Count, g.Figures));

    private static object?[] Row(string name, int count, Reliability r) =>
        [name, count, Math.Round(r.Saidi, 3), Math.Round(r.Saifi, 4), Math.Round(r.Caidi, 1), Math.Round(r.Maifi, 4), Math.Round(r.EnergyNotSuppliedKwh, 1)];

    private static IQueryable<OutageRow> Query(DmsDb db, string scope) =>
        db.Outages.AsNoTracking().Include(o => o.Stations).Where(o => o.Scope == scope).OrderByDescending(o => o.StartedAt).ThenByDescending(o => o.Id);
}
