using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <param name="Present">The time that stands in the order now, null when nothing could be calculated for it.</param>
/// <param name="From">First day that leaves enough time to tell the customers.</param>
public sealed record BestTimes(TimeOption? Present, IReadOnlyList<TimeOption> Best, DateOnly From, DateOnly To)
{
    /// <summary>Nothing would be gained by moving.</summary>
    public bool PresentIsGood => Present is { } p && Best.Count > 0 && p.Cost <= 1.05 * Best[0].Cost;
}

// Which time of the next days disturbs the fewest people.
public sealed partial class WorkOrders
{
    private const int DaysAhead = 14, HoursKept = 3;

    /// <summary>
    /// Compares the next two weeks. All hours of the first working day and of the first day of a weekend are calculated, and then only the best
    /// hours of them on the other days, because the shape of a day changes little from one to the next.
    /// </summary>
    public async Task<BestTimes?> BestTimesAsync(int id)
    {
        if (await AllowedAsync() is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (await Query(db).FirstOrDefaultAsync(o => o.Id == id) is not { } order || CannotPlan(order) is not null) return null;
        var length = order.PlannedTo!.Value - order.PlannedFrom!.Value;
        var notice = await NoticeHoursAsync(db);
        var first = DateOnly.FromDateTime(engine.Snapshot.Time.AddHours(notice).Date.AddDays(1));
        var days = Enumerable.Range(0, DaysAhead).Select(first.AddDays).ToList();
        var (from, to) = (first.ToDateTime(default), first.AddDays(DaysAhead).ToDateTime(default) + length);
        var others = await OthersAsync(db, order.Scope, id, from, to);
        var weather = (await FaultRisks.ForecastAsync(db, engine, from, to)).Select(r => r.ToWindow()).ToList();
        var planned = (await Query(db).Where(o => o.Id != id && o.PlannedFrom >= from && o.PlannedFrom < to && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => o.PlannedFrom!.Value).ToListAsync())
            .GroupBy(d => d.Date).ToDictionary(g => g.Key, g => g.Count());
        var crews = await db.Crews.CountAsync(c => c.Active);
        var schools = (await db.KeyCustomers.AsNoTracking().Where(k => k.Kind == KeyCustomerKind.School).ToListAsync()).ToLookup(k => k.Station, k => k.Name);
        var place = GridElement.Find(engine.Model, order.Element)!;
        var kinds = await db.Assets.AsNoTracking().Where(a => a.Scope == order.Scope && a.Element == place.Id && (a.Kind == AssetKind.Cable || a.Kind == AssetKind.OverheadLine)).Select(a => a.Kind).ToListAsync();
        // Only work on a line depends on wind and ice; a cable and a station are not touched by them.
        var line = place.Kind == ElementKind.Section && (kinds.Contains(AssetKind.OverheadLine) || kinds.Count == 0 && FaultRisks.LooksOverhead(engine.Model.Branches[place.Index].Cable.Name));

        TimeOption? Option(DateTime start)
        {
            var (program, _) = Calculate(order.Element, start, start + length, others, quick: true);
            if (program is null) return null;
            var end = start + length;
            var school = start.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || start.Hour >= 20 || end.TimeOfDay <= TimeSpan.FromHours(7) && end.Date == start.Date ? [] : program.Dark.SelectMany(s => schools[s.Id]).Distinct().ToList();
            var storm = line ? weather.Where(w => w.From < end && w.To > start).Select(w => RiskRules.Weather(w, true)).Where(w => w.Factor >= 3).OrderByDescending(w => w.Factor).Select(w => w.Why).FirstOrDefault() ?? "" : "";
            return new(start, end, program.CustomersDark, program.EnergyKwh, program.MaxLoading, school, storm, planned.GetValueOrDefault(start.Date), crews);
        }
        List<TimeOption> Run(IEnumerable<DateTime> starts) => [.. starts.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(Option).OfType<TimeOption>()];
        static bool Weekend(DateOnly d) => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

        return await Task.Run(() =>
        {
            List<TimeOption> all = [];
            foreach (var group in days.GroupBy(Weekend))
            {
                var sample = Run(Enumerable.Range(FirstHour, LastHour - FirstHour + 1).Select(h => group.First().ToDateTime(new(h, 0))));
                all.AddRange(sample);
                // The hours are chosen without what belongs only to that day.
                var hours = sample.OrderBy(o => (o with { Storm = "", Orders = 0 }).Cost).ThenBy(o => o.From).Take(HoursKept).Select(o => o.From.Hour).ToList();
                all.AddRange(Run(group.Skip(1).SelectMany(d => hours.Select(h => d.ToDateTime(new(h, 0))))));
            }
            return new BestTimes(Option(order.PlannedFrom.Value), WorkTimes.Best(all), first, days[^1]);
        });
    }

    /// <summary>Moves the order to a proposed time and keeps what was chosen, as an example.</summary>
    public async Task<CommandResult> ChooseTimeAsync(int id, BestTimes offered, DateTime from)
    {
        if (await AllowedAsync() is not { } user) return OutageDesk.Denied;
        var place = offered.Best.Select((o, i) => (o, i)).FirstOrDefault(x => x.o.From == from);
        if (place.o is null) return new(false, L("Taj termin nije među predloženima."));
        if (await MoveAsync(id, from) is { Ok: false } failed) return failed;
        await using var db = await factory.CreateDbContextAsync();
        object Facts(TimeOption o) => new { at = o.From, o.Dark, energy = Math.Round(o.EnergyKwh, 1), o.Weekend, o.Overtime, schools = o.Schools.Count, storm = o.Storm != "", o.Orders };
        db.Proposals.Add(Proposals.Kept(engine, user, "when", $"when:{id}", L($"Nalog {id}"), L($"Izabran termin {Labels.Time(from)}"),
            new { chosen = place.i, offered = offered.Best.Select(Facts).ToList(), present = offered.Present is { } p ? Facts(p) : null }, place.i == 0, id));
        await db.SaveChangesAsync();
        return new(true, L("Termin je promenjen i program je ponovo izračunat"));
    }

    /// <summary>For and against, in words.</summary>
    public static IReadOnlyList<string> Why(TimeOption o)
    {
        List<string> why = [];
        if (o.Weekend) why.Add(L("vikend"));
        else if (o.Overtime) why.Add(L("van redovnog radnog vremena"));
        if (o.Schools.Count > 0) why.Add(L($"bez struje ostaje: {string.Join(", ", o.Schools)}"));
        if (o.Storm != "") why.Add(L($"prognoza: {o.Storm}"));
        if (o.Busy) why.Add(L($"tog dana već ima naloga: {o.Orders}, a ekipa: {o.Crews}"));
        if (o.Loading > 90) why.Add(L($"rezervni pravac bi bio opterećen {o.Loading:0}%"));
        return why;
    }
}
