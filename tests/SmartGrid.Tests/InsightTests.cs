using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public sealed class InsightTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0), Since = Now.AddDays(-365);

    private static (DateTime, DateTime?) Out(DateTime from) => (from, from.AddHours(1));

    [Fact]
    public void An_alarm_warns_only_when_outages_follow_it_more_often_than_chance_allows()
    {
        var alarms = Enumerable.Range(1, 8).Select(i => Now.AddDays(-20 * i)).ToList();
        var after = alarms.Take(4).Select(a => Out(a.AddHours(2))).ToList();
        var s = AlarmSequels.Of(alarms, after, Since, Now)!;
        Assert.Equal((8, 4, true, false, TimeSpan.FromHours(2)), (s.Cases, s.Followed, s.Warns, s.Passes, s.Usual!.Value));
        // A feeder that fails twice a day proves nothing about the alarm.
        var often = Enumerable.Range(1, 364).SelectMany(i => new[] { Out(Now.AddDays(-i).AddHours(2)), Out(Now.AddDays(-i).AddHours(-7)) }).ToList();
        s = AlarmSequels.Of(alarms, often, Since, Now)!;
        Assert.Equal((8, 8, false), (s.Cases, s.Followed, s.Warns));
        Assert.Null(AlarmSequels.Of(alarms.Take(4), after, Since, Now));
        Assert.True(AlarmSequels.Of(Enumerable.Range(1, 10).Select(i => Now.AddDays(-20 * i)), [], Since, Now)!.Passes);
    }

    [Fact]
    public void Flickering_is_one_warning_and_an_alarm_of_the_outage_itself_is_none()
    {
        var alarms = Enumerable.Range(1, 6).SelectMany(i => new[] { Now.AddDays(-20 * i), Now.AddDays(-20 * i).AddMinutes(10) }).ToList();
        Assert.Equal(6, AlarmSequels.Of(alarms, [], Since, Now)!.Cases);
        var same = alarms.Select(a => Out(a)).ToList();
        Assert.Null(AlarmSequels.Of(alarms, same, Since, Now));
        // What came just now has not had its time yet.
        Assert.Equal(6, AlarmSequels.Of([.. alarms, Now.AddHours(-1)], [], Since, Now)!.Cases);
    }

    [Fact]
    public void Three_different_customers_are_needed_for_a_voltage_complaint()
    {
        VoltageCall Call(int id, string who, string feeder = "NN1", int days = 2, int hour = 19) => new(id, who, "Z14", feeder, Now.Date.AddDays(-days).AddHours(hour));
        Assert.Empty(VoltageComplaints.Find([Call(1, "a"), Call(2, "a"), Call(3, "b")], Now));
        Assert.Empty(VoltageComplaints.Find([Call(1, "a"), Call(2, "b"), Call(3, "c", days: 40)], Now));
        var v = Assert.Single(VoltageComplaints.Find([Call(1, "a"), Call(2, "b"), Call(3, "c"), Call(4, "", hour: 9)], Now));
        Assert.Equal((4, "NN1", 18), (v.Customers, v.LowFeeder, v.Hour!.Value));
        v = Assert.Single(VoltageComplaints.Find([Call(1, "a"), Call(2, "b"), Call(3, "c", "NN2")], Now));
        Assert.Equal(("", (int?)null), (v.LowFeeder, v.Hour));
    }

    [Fact]
    public void Urgent_work_that_finds_every_crew_away_is_counted_by_the_time_of_the_week()
    {
        // Two crews. On four Mondays at 19 both are away, on the other days one is free.
        var monday = new DateTime(2026, 11, 2, 19, 0, 0);
        List<CrewAway> jobs = [];
        List<UrgentJob> urgent = [];
        for (var w = 0; w < 4; w++)
        {
            var at = monday.AddDays(7 * w);
            jobs.Add(new(100 + w, 1, at.AddHours(-1), at.AddHours(2)));
            jobs.Add(new(200 + w, 2, at.AddHours(-1), at.AddHours(1)));
            urgent.Add(new(300 + w, at, at.AddHours(1.5)));
            for (var d = 1; d < 4; d++) urgent.Add(new(400 + 10 * w + d, at.AddDays(d), at.AddDays(d).AddMinutes(30)));
        }
        var s = CrewShortage.Of(urgent, jobs)!;
        Assert.Equal((16, 4, TimeSpan.FromHours(1.5), TimeSpan.FromMinutes(30)), (s.Urgent, s.Caught, s.Wait!.Value, s.Otherwise!.Value));
        Assert.Equal(new ShortTime(false, 18, 16, 4), Assert.Single(s.Times));
        Assert.Null(CrewShortage.Of(urgent.Take(9).ToList(), jobs));
        Assert.Null(CrewShortage.Of(urgent, []));
    }

    [Fact]
    public void What_is_promised_to_others_is_not_free_any_more()
    {
        var engine = new GridEngine(SampleGrid.Create(), new DateTime(2026, 12, 1, 12, 0, 0));
        var (a, b) = (engine.Model.Buses.Single(x => x.Id == "Z16").Index, engine.Model.Buses.Single(x => x.Id == "Z15").Index);
        var alone = engine.CheckLoad(a, 50)!;
        var shared = engine.CheckLoad(a, 50, new Dictionary<int, double> { [b] = alone.Largest * 0.6 })!;
        Assert.InRange(shared.Largest, 0, alone.Largest - 100);
        Assert.Equal(alone.LoadingBefore, shared.LoadingBefore);
        // More is promised than there is: nothing fits, and the answer still comes.
        var full = engine.CheckLoad(a, 50, new Dictionary<int, double> { [b] = alone.Largest * 3 });
        Assert.True(full is { Fits: false, Largest: 0 });
        Assert.NotEqual("", full!.Reason);
        var sun = engine.CheckConnection(a, 50, 1.05, 2)!;
        Assert.True(engine.CheckConnection(a, 50, 1.05, 2, new Dictionary<int, double> { [b] = sun.Largest })!.VoltageAfter > sun.VoltageAfter);
    }
}

public sealed class InsightDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private sealed record Desks(ProposalDesk Proposals, WorkOrders Orders, Connections Connections, JobDesk Jobs);

    private static async Task<Desks> SignedAsync(WebApplicationFactory<Program> app)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        T New<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var (orders, connections) = (New<WorkOrders>(), New<Connections>());
        return new(New<ProposalDesk>(orders, New<OutageDesk>(), New<AssetDesk>(orders), New<RiskDesk>(), New<MeterCheckDesk>(orders), New<PhaseBalanceDesk>(orders), connections), orders, connections, New<JobDesk>());
    }

    [Fact]
    public async Task An_alarm_that_lasts_is_told_what_came_after_it_before()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        const string Alarm = "Opterećenje deonice Z14-Z15: ";
        var normal = Topology.Trace(engine.Model, engine.Model.NormalState());
        var feeder = engine.Model.Feeders[normal.NodeFeeder[engine.Model.BranchNode(engine.Model.Branches.Single(b => b.Id == "Z14-Z15").Index)]].Id;
        await using var db = Db(app);
        for (var i = 1; i <= 7; i++)
        {
            var at = now.AddDays(-15 * i);
            db.Events.Add(new() { Time = at, RecordedAt = at, Source = "Alarm", Text = $"{Alarm}{80 + i}%", Severity = Severity.Warning, Mode = OperatingMode.Simulation });
            if (i <= 4) db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = feeder, Feeder = feeder, StartedAt = at.AddHours(3), EndedAt = at.AddHours(4) });
        }
        await db.SaveChangesAsync();
        var active = new Alarm("load:Z14-Z15", Severity.Warning, Alarm + "84%", now, null, false);
        var w = Assert.Single(await AlarmWarnings.FindAsync(db, engine, OperatingMode.Simulation, [active]));
        Assert.Equal((7, 4, true, feeder, "Z14-Z15"), (w.Before.Cases, w.Before.Followed, w.Before.Warns, w.Feeder, w.Element));
        Assert.Contains("dana: 7.", AlarmWarnings.Why(w)[0]);
        Assert.Empty(await AlarmWarnings.FindAsync(db, engine, OperatingMode.Simulation, [active with { ClearedAt = now }]));
        Assert.Empty(await AlarmWarnings.FindAsync(db, engine, OperatingMode.Live, [active]));
    }

    [Fact]
    public async Task Complaints_about_the_voltage_open_one_order_that_says_where_to_look()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var key = MeterReadings.HistoryKey(engine);
        await using (var db = Db(app))
        {
            for (var i = 0; i < 3; i++) db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = now.AddDays(-i - 1), ReceivedBy = "ana", Kind = CallKind.BadVoltage, Station = "Z14", LowFeeder = "NN1", MeteringPoint = $"MP-55{i}" });
            db.VoltageWeeks.Add(new() { Key = key, Week = VoltageQuality.WeekOf(now), Samples = 400, Stations = 10 });
            await db.SaveChangesAsync();
        }
        var desks = await SignedAsync(app);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("volts"));
        Assert.Contains("iza nje", p.Effect);
        await using (var db = Db(app))
        {
            db.VoltageDeviations.Add(new() { Key = key, Week = VoltageQuality.WeekOf(now), Station = "Z14", Below = 30 });
            await db.SaveChangesAsync();
        }
        await desks.Proposals.ViewAsync(again: true);
        p = Assert.Single(await desks.Proposals.OfKindAsync("volts"));
        Assert.Contains("srednjem naponu", p.Effect);
        var done = await desks.Proposals.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        await desks.Proposals.ViewAsync(again: true);
        Assert.Empty(await desks.Proposals.OfKindAsync("volts"));
        await using var after = Db(app);
        Assert.Equal(("Z14", OrderKind.Inspection), await after.Orders.Select(o => new ValueTuple<string, OrderKind>(o.Element, o.Kind)).SingleAsync());
    }

    [Fact]
    public async Task A_check_made_before_another_approval_is_made_again_and_counts_it()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var desks = await SignedAsync(app);
        var desk = desks.Connections;
        var largest = engine.CheckLoad(engine.Model.Buses.Single(b => b.Id == "Z16").Index, 10)!.Largest;
        var kw = Math.Floor(largest * 0.7);
        async Task<int> NewAsync(string who, string station) => (await desk.AddAsync(who, "Prva 1", station, ConnectionKind.Charger, kw, "")).Id!.Value;
        var (first, second) = (await NewAsync("Pera", "Z16"), await NewAsync("Mika", "Z16"));
        Assert.True((await desk.CheckAsync(first)).Ok);
        Assert.True((await desk.CheckAsync(second)).Ok);
        Assert.True((await desk.FindAsync(second))!.Fits);
        Assert.Empty(await desk.SinceCheckAsync((await desk.FindAsync(second))!));
        Assert.True((await desk.DecideAsync(first, true, "")).Ok);
        Assert.Equal(first, Assert.Single(await desk.SinceCheckAsync((await desk.FindAsync(second))!)).Id);
        await desks.Proposals.ViewAsync(again: true);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("stale"));
        var done = await desks.Proposals.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        var row = (await desk.FindAsync(second))!;
        Assert.False(row.Fits);
        Assert.InRange(row.LargestKw!.Value, 0, largest * 0.5);
        Assert.Contains("Uračunati su i odobreni zahtevi", row.Check);
        await desks.Proposals.ViewAsync(again: true);
        Assert.Empty(await desks.Proposals.OfKindAsync("stale"));
        // A network put into operation later may hold it already.
        await using (var db = Db(app))
        {
            db.NetworkLog.Add(new() { At = DateTime.UtcNow.AddMinutes(1), Action = NetworkAction.Activated, User = "ana" });
            await db.SaveChangesAsync();
        }
        Assert.True((await desk.CheckAsync(second)).Ok);
        Assert.True((await desk.FindAsync(second))!.Fits);
    }

    [Fact]
    public async Task The_crews_that_know_the_place_or_the_work_are_told()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using (var db = Db(app))
        {
            CrewRow one = new() { Name = "Ekipa 1", Active = true }, two = new() { Name = "Ekipa 2", Active = true }, gone = new() { Name = "Ekipa 3", Active = false };
            db.Crews.AddRange(one, two, gone);
            await db.SaveChangesAsync();
            OrderRow Done(CrewRow crew, string title, string element, int days) => new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = title, Element = element, CrewId = crew.Id, CreatedBy = "ana",
                CreatedAt = now.AddDays(-days), StartedAt = now.AddDays(-days), FinishedAt = now.AddDays(-days).AddHours(2) };
            db.Orders.AddRange(Done(one, "Zamena kablovske spojnice", "Z14-Z15", 10), Done(one, "Zamena kablovske spojnice", "Z14-Z15", 50), Done(two, "Zamena kablovske spojnice", "Z15-Z16", 20), Done(gone, "Zamena kablovske spojnice", "Z14-Z15", 30));
            await db.SaveChangesAsync();
        }
        var desks = await SignedAsync(app);
        var id = (await desks.Orders.CreateAsync(new() { Kind = OrderKind.Repair, Title = "Zamena kablovske spojnice", Element = "Z14-Z15" })).Id;
        var (crews, compared) = await desks.Jobs.KnowersAsync((await desks.Orders.FindAsync(id))!);
        Assert.Equal(4, compared);
        Assert.Equal([("Ekipa 1", 2, 2), ("Ekipa 2", 0, 1)], crews.Select(c => (c.Crew.Name, c.Here, c.Similar)));
        Assert.Equal(now.AddDays(-10).AddHours(2), crews[0].Last);
    }
}
