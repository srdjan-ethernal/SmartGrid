using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Switches that do not obey, the time of faults, and how long planned works really last.</summary>
public sealed class HabitTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0);

    private static IEnumerable<SwitchTry> Tries(string id, int count, int failed, double first = 300, bool failedLast = false) =>
        Enumerable.Range(0, count).Select(i => new SwitchTry(id, Now.AddDays(-first + i), failedLast ? i >= count - failed : i < failed));

    [Fact]
    public void A_switch_that_often_does_not_obey_is_found()
    {
        List<SwitchTry> tries = [.. Enumerable.Range(0, 20).SelectMany(i => Tries($"S{i}", 10, i == 0 ? 1 : 0)), .. Tries("BAD", 10, 4)];
        string[] all = [.. Enumerable.Range(0, 20).Select(i => $"S{i}"), "BAD"];
        var one = Assert.Single(SwitchTrust.Find(tries, all, Now.AddDays(-350), Now));
        Assert.Equal(("BAD", 10, 4, true), (one.Switch, one.Tries, one.Failed, one.Fails));
        Assert.InRange(one.Usual, 0, 0.02);
        // Two in a row at the end are enough, whatever went before.
        Assert.Equal("S3", Assert.Single(SwitchTrust.Find([.. Tries("S3", 40, 2, failedLast: true)], ["S3"], Now.AddDays(-350), Now)).Switch);
        Assert.Empty(SwitchTrust.Find([.. Tries("S3", 40, 1, failedLast: true)], ["S3"], Now.AddDays(-350), Now));
        // Where everything often fails, the link is bad and not one switch.
        Assert.Empty(SwitchTrust.Find([.. Enumerable.Range(0, 20).SelectMany(i => Tries($"S{i}", 10, 3))], [.. Enumerable.Range(0, 20).Select(i => $"S{i}")], Now.AddDays(-350), Now));
    }

    [Fact]
    public void A_switch_nobody_has_tried_for_a_year_is_told_only_when_records_are_long_enough()
    {
        SwitchTry[] tries = [new("A", Now.AddDays(-500), false), new("B", Now.AddDays(-20), false)];
        var found = SwitchTrust.Find(tries, ["A", "B", "C"], Now.AddDays(-700), Now);
        Assert.Equal(["C", "A"], found.Select(d => d.Switch));
        Assert.All(found, d => Assert.False(d.Fails));
        Assert.Empty(SwitchTrust.Find(tries, ["A", "B", "C"], Now.AddDays(-300), Now));
    }

    [Fact]
    public void The_time_of_faults_is_told_only_when_chance_cannot_explain_it()
    {
        var random = new Random(5);
        List<DateTime> Any(int count) => [.. Enumerable.Range(0, count).Select(_ => Now.AddDays(-1 - random.NextDouble() * 1000))];
        // Thirty more on working days between 12 and 18 h.
        List<DateTime> busy = [.. Any(60)];
        for (var d = 1; busy.Count < 90; d += 5) if (Now.AddDays(-d).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) busy.Add(Now.Date.AddDays(-d).AddHours(13));
        var first = FaultTimes.Find(busy, Now.AddDays(-1002), Now);
        Assert.Contains(first, t => t is { Weekend: false, Hour: 12, Month: null } && t.Count > 1.5 * t.Expected);
        var alarms = Enumerable.Range(0, 300).Count(_ => FaultTimes.Find(Any(80), Now.AddDays(-1002), Now).Count > 0);
        Assert.True(alarms <= 0.08 * 300, $"{alarms} od 300");
        // One storm with forty faults is one evening.
        Assert.Empty(FaultTimes.Find([.. Enumerable.Range(0, 40).Select(i => Now.Date.AddDays(-40).AddHours(13).AddMinutes(i))], Now.AddDays(-1002), Now));
        Assert.Empty(FaultTimes.Find(busy, Now.AddDays(-100), Now));
    }

    [Fact]
    public void Months_are_compared_only_over_two_years()
    {
        List<DateTime> summer = [.. Enumerable.Range(0, 60).Select(i => new DateTime(2024 + i % 3, 7, 1 + i / 3, i * 5 % 24, 0, 0))];
        Assert.Equal(7, Assert.Single(FaultTimes.Find(summer, Now.AddDays(-1050), Now), t => t.Month is not null).Month);
        Assert.DoesNotContain(FaultTimes.Find(summer, Now.AddDays(-400), Now), t => t.Month is not null);
    }

    private static DoneInterruption D(double announced, double real) => new(TimeSpan.FromHours(announced), TimeSpan.FromHours(real));

    [Fact]
    public void Works_that_always_take_longer_get_a_longer_announcement()
    {
        List<DoneInterruption> late = [.. Enumerable.Range(0, 10).Select(i => D(4, 4 + i * 0.2))];
        var advice = WorkLengths.Of(late, TimeSpan.FromHours(4))!;
        Assert.Equal((10, 9, TimeSpan.FromMinutes(330)), (advice.Cases, advice.Late, advice.Advised));
        // Once corrected, there is nothing more to say.
        Assert.Null(WorkLengths.Of([.. late.Select(d => d with { Announced = TimeSpan.FromHours(5.5) })], TimeSpan.FromHours(5.5)));
        Assert.Equal(TimeSpan.FromHours(2), WorkLengths.Of([.. Enumerable.Repeat(D(4, 2), 9)], TimeSpan.FromHours(4))!.Advised);
        Assert.Null(WorkLengths.Of([.. Enumerable.Repeat(D(4, 3.5), 9)], TimeSpan.FromHours(4)));
        Assert.Null(WorkLengths.Of([.. late.Take(7)], TimeSpan.FromHours(4)));
        // Called off and moved to another day.
        Assert.Null(WorkLengths.Of([.. Enumerable.Repeat(D(4, 0.1), 9), .. Enumerable.Repeat(D(4, 30), 9)], TimeSpan.FromHours(4)));
        // Never more than twice as long.
        Assert.Equal(TimeSpan.FromHours(8), WorkLengths.Of([.. Enumerable.Repeat(D(4, 14), 9)], TimeSpan.FromHours(4))!.Advised);
    }
}

public sealed class HabitDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private static async Task<(ProposalDesk Desk, WorkOrders Orders)> SignedAsync(WebApplicationFactory<Program> app)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        T New<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var orders = New<WorkOrders>();
        return (New<ProposalDesk>(orders, New<OutageDesk>(), New<AssetDesk>(orders), New<RiskDesk>(), New<MeterCheckDesk>(orders), New<PhaseBalanceDesk>(orders)), orders);
    }

    [Fact]
    public async Task A_state_that_nobody_has_put_back_is_told_after_a_day_and_only_a_plan_is_prepared()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var model = engine.Model;
        var (tie, section) = (from t in model.Switches where t is { Remote: true, IsOperable: true, NormallyClosed: false }
                              from s in model.Switches where s is { Remote: true, IsOperable: true, NormallyClosed: true }
                              let closed = Moved(t.Index, s.Index) let trace = Topology.Trace(model, closed)
                              where trace.CustomersOut(model) == 0 && trace.Loops.Count == 0 select (t, s)).First();
        bool[] Moved(int close, int open) { var c = model.NormalState(); (c[close], c[open]) = (true, false); return c; }
        var (desk, _) = await SignedAsync(app);
        Assert.Empty(await desk.OfKindAsync("normal"));
        // The other way round two feeders would be connected with each other.
        foreach (var (sw, close) in new[] { (section, false), (tie, true) })
            if (engine.Operate(sw.Index, close, "ana") is { Ok: false } refused) Assert.Fail($"{sw.Id}: {refused.Message}");
        var moved = engine.Snapshot.Time;
        async Task WriteAsync(DateTime at)
        {
            await using var db = Db(app);
            db.Events.Add(new() { Time = at, RecordedAt = DateTime.UtcNow, Source = "ana", Text = $"{tie.Id} uključen daljinski", Severity = Severity.Info, Mode = OperatingMode.Simulation });
            db.Events.Add(new() { Time = at, RecordedAt = DateTime.UtcNow, Source = "ana", Text = $"{section.Id} isključen daljinski", Severity = Severity.Info, Mode = OperatingMode.Simulation });
            await db.SaveChangesAsync();
        }
        await WriteAsync(moved);
        await using (var db = Db(app)) Assert.Empty(await ForgottenState.FindAsync(db, engine, OperatingMode.Simulation));
        engine.Advance(TimeSpan.FromHours(26));
        await using (var db = Db(app)) Assert.Equal(2, (await ForgottenState.FindAsync(db, engine, OperatingMode.Simulation)).Count);
        var p = Assert.Single((await desk.ViewAsync(again: true))!.Items, p => p.Kind == "normal");
        Assert.Contains(tie.Id, string.Join(" ", p.Why));
        var done = await desk.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        // Nothing has been moved, a plan waits for the dispatcher.
        Assert.True(engine.Snapshot.Closed[tie.Index]);
        Assert.Contains(engine.Snapshot.Plans, x => x is { Kind: PlanKind.ReturnToNormal, IsActive: true });
        await using (var db = Db(app)) Assert.Empty(await ForgottenState.FindAsync(db, engine, OperatingMode.Simulation));
    }

    [Fact]
    public async Task Commands_without_an_answer_send_somebody_to_look_at_the_drive()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var remote = engine.Model.Switches.Where(s => s is { Remote: true, IsOperable: true }).Take(2).ToList();
        await using (var db = Db(app))
        {
            for (var i = 0; i < 8; i++)
                foreach (var s in remote)
                {
                    var at = now.AddDays(-80 + 10 * i);
                    db.Commands.Add(new() { Mode = OperatingMode.Simulation, CommandId = 1000 + 2 * i + remote.IndexOf(s), Switch = s.Id, Close = i % 2 == 0, User = "ana", Time = at, RecordedAt = at, EndedAt = at.AddSeconds(20) });
                    if (s == remote[0] && i >= 5) db.Events.Add(new() { Time = at.AddSeconds(20), RecordedAt = at, Source = "Oprema", Text = $"Position of {s.Id} not confirmed after the command.", Severity = Severity.Critical, Mode = OperatingMode.Simulation });
                }
            await db.SaveChangesAsync();
        }
        var (desk, orders) = await SignedAsync(app);
        var p = Assert.Single(await desk.OfKindAsync("remote"));
        Assert.Contains(remote[0].Id, p.Title);
        Assert.Contains("3 od 8", p.Why[0]);
        Assert.True((await desk.AcceptAsync(p.Key)).Ok);
        Assert.Equal(remote[0].Id, Assert.Single(await orders.ListAsync(active: true)).Element);
        Assert.Empty(await desk.OfKindAsync("remote"));
        // All the others, once the records are long enough: one proposal and not one for each.
        await using (var db = Db(app))
        {
            db.Commands.Add(new() { Mode = OperatingMode.Simulation, CommandId = 1, Switch = remote[1].Id, User = "ana", Time = now.AddDays(-500), RecordedAt = now.AddDays(-500), EndedAt = now.AddDays(-500) });
            await db.SaveChangesAsync();
        }
        await desk.ViewAsync(again: true);
        var rest = Assert.Single(await desk.OfKindAsync("remote"));
        Assert.Contains($": {engine.Model.Switches.Count(s => s is { Remote: true, IsOperable: true }) - 2}", rest.Title);
        Assert.Null(rest.Draft);
    }

    [Fact]
    public async Task The_end_of_a_planned_work_is_moved_when_earlier_ones_were_late()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var (_, orders) = await SignedAsync(app);
        await using (var db = Db(app))
        {
            for (var i = 0; i < 10; i++)
            {
                var (from, number) = (now.Date.AddDays(-10 - 5 * i).AddHours(9), 0);
                var order = new OrderRow { Scope = engine.Scope, Kind = OrderKind.Maintenance, Status = OrderStatus.Done, Title = "Raniji rad", Element = "Z13-Z14", NeedsIsolation = true, PlannedFrom = from, PlannedTo = from.AddHours(3), FinishedAt = from.AddHours(4), CreatedAt = from, CreatedBy = "ana" };
                db.Orders.Add(order);
                await db.SaveChangesAsync();
                number = order.Id;
                var plan = new WorkPlanRow { OrderId = number, Scope = engine.Scope, Status = WorkPlanStatus.Completed, StartedAt = from, FinishedAt = from.AddHours(4) };
                plan.Keep(new WorkProgram("Z13-Z14", from, from.AddHours(3), [], [], [], [], [], 50, 0.98, 10, null));
                db.WorkPlans.Add(plan);
            }
            await db.SaveChangesAsync();
        }
        var start = now.Date.AddDays(5).AddHours(9);
        var id = (await orders.CreateAsync(new() { Kind = OrderKind.Maintenance, Title = "Zamena spojnice", Element = "Z14-Z15", NeedsIsolation = true, PlannedFrom = start, PlannedTo = start.AddHours(3) })).Id;
        var advice = (await orders.LengthAdviceAsync(id))!;
        Assert.Equal((10, 10, TimeSpan.FromHours(4)), (advice.Cases, advice.Late, advice.Advised));
        Assert.True((await orders.AnswerLengthAsync(id, advice, take: false)).Ok);
        Assert.True(await orders.LengthAnsweredAsync(id, advice));
        var done = await orders.AnswerLengthAsync(id, advice, take: true);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(start.AddHours(4), (await orders.PlannedOfAsync(id))!.Program!.To);
        Assert.False((await orders.AnswerLengthAsync(id, advice, take: true)).Ok);
        await using var after = Db(app);
        Assert.Equal((2, 1), (await TrainingSet.CountAsync(after)).Single(g => g.Task == "length") is var g ? (g.Judged, g.Corrected) : default);
    }

    [Fact]
    public async Task What_is_not_written_down_is_counted_and_what_is_used_the_most_comes_first()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using var db = Db(app);
        for (var i = 0; i < 10; i++)
        {
            db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, StartedAt = now.AddDays(-i - 1), EndedAt = now.AddDays(-i - 1).AddHours(1), Cause = i < 9 ? OutageCause.Unknown : OutageCause.Weather });
            db.Orders.Add(new() { Scope = engine.Scope, Status = OrderStatus.Done, Title = "x", Element = "Z14", Result = i < 2 ? "" : "Gotovo", CreatedAt = now.AddDays(-2), StartedAt = now.AddDays(-1), FinishedAt = now.AddDays(-1), CreatedBy = "ana" });
        }
        await db.SaveChangesAsync();
        var gaps = await DataGaps.FindAsync(db, engine);
        Assert.Equal((9, 10), (gaps[0].Missing, gaps[0].Total));
        Assert.Contains("Uzrok", gaps[0].Text);
        Assert.Contains(gaps, g => (g.Missing, g.Total) == (2, 10));
        Assert.DoesNotContain(gaps, g => g.Text.StartsWith("Kada je rad počeo", StringComparison.Ordinal) || g.Text.StartsWith("Mesto rada", StringComparison.Ordinal));
        var busy = await FaultHours.FindAsync(db, engine.Scope, now);
        Assert.Equal((10, 0), (busy.Faults, busy.Times.Count));
    }
}
