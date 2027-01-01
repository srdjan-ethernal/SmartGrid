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

/// <summary>Short interruptions before a fault, whether work has helped, what waits at a place, what will be late and what is opened twice.</summary>
public sealed class SignTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0);

    [Fact]
    public void The_chance_of_a_count_is_right()
    {
        Assert.Equal(1 - Math.Exp(-2) * (1 + 2 + 2), Poisson.AtLeast(3, 2), 9);
        Assert.Equal((1.0, 1.0, 0.0), (Poisson.AtLeast(0, 5), Poisson.AtMost(3, 0), Poisson.AtLeast(1, 0)));
        Assert.InRange(Poisson.AtMost(1000, 1000), 0.49, 0.53);
    }

    private static FeederTrip T(string feeder, double daysAgo, bool isShort = true) => new(feeder, Now.AddDays(-daysAgo), isShort);

    [Fact]
    public void Frequent_short_interruptions_are_a_sign_and_their_past_is_told()
    {
        // A series a year ago that ended badly, one that did not, and one now.
        List<FeederTrip> trips = [T("A", 400), T("A", 395), T("A", 390), T("A", 380, false), T("B", 300), T("B", 295), T("B", 290), T("C", 20), T("C", 12), T("C", 3)];
        var one = Assert.Single(FaultOmens.Find(trips, 10, Now.AddDays(-700), Now));
        Assert.Equal(("C", 3, 2, 1), (one.Feeder, one.Days.Count, one.Before, one.Followed));
        Assert.InRange(one.Usual, 0.01, 0.2);
        // Three openings in one storm are one day.
        Assert.Empty(FaultOmens.Find([T("C", 3), T("C", 3.01), T("C", 3.02)], 10, Now.AddDays(-700), Now));
        // The fault has already come.
        Assert.Empty(FaultOmens.Find([.. trips, T("C", 1, false)], 10, Now.AddDays(-700), Now));
        // On this feeder it is always like this.
        Assert.Empty(FaultOmens.Find([.. Enumerable.Range(0, 70).Select(i => T("C", 2 + i * 9))], 10, Now.AddDays(-700), Now));
        Assert.Empty(FaultOmens.Find(trips, 10, Now.AddDays(-60), Now));
    }

    [Fact]
    public void Chance_alone_seldom_makes_a_sign()
    {
        var random = new Random(3);
        var alarms = 0;
        for (var run = 0; run < 300; run++)
        {
            List<FeederTrip> trips = [.. Enumerable.Range(0, 40).SelectMany(f => Enumerable.Range(0, 600).Where(_ => random.NextDouble() < 0.01).Select(d => T($"F{f}", d + 0.5)))];
            if (FaultOmens.Find(trips, 40, Now.AddDays(-600), Now).Count > 0) alarms++;
        }
        Assert.True(alarms <= 0.08 * 300, $"{alarms} od 300");
    }

    private static (List<DoneWork> Works, Dictionary<string, IReadOnlyList<DateTime>> Faults) Network(Random random, double after)
    {
        // Every place fails about 1.5 times a year. Work is done only where at least two faults were.
        Dictionary<string, IReadOnlyList<DateTime>> faults = [];
        List<DoneWork> works = [];
        var at = Now.AddDays(-365);
        for (var p = 0; p < 200; p++)
        {
            List<DateTime> Year(DateTime from, double rate) => [.. Enumerable.Range(0, 365).Where(_ => random.NextDouble() < rate / 365).Select(d => from.AddDays(d + 0.5))];
            var before = Year(at.AddDays(-365), 1.5);
            var worked = before.Count >= 2 && random.NextDouble() < 0.5;
            if (worked) works.Add(new(p, $"P{p}", "Seča grana", at));
            faults[$"P{p}"] = [.. before, .. Year(at, worked ? after : 1.5)];
        }
        return (works, faults);
    }

    [Fact]
    public void Work_that_helps_is_seen_and_a_year_that_is_better_by_itself_is_not_praised()
    {
        var (helped, useless, harmful) = (0, 0, 0);
        for (var seed = 0; seed < 60; seed++)
        {
            var (works, faults) = Network(new Random(seed), 0.5);
            if (WorkEffects.Find(works, faults, Now.AddDays(-730), Now) is [{ Verdict: EffectVerdict.Fewer }]) helped++;
            (works, faults) = Network(new Random(1000 + seed), 1.5);
            var same = Assert.Single(WorkEffects.Find(works, faults, Now.AddDays(-730), Now));
            // Before the work there were many more, because it was done where they were.
            Assert.True(same.Before > 1.2 * same.Expected);
            if (same.Verdict == EffectVerdict.Fewer) useless++;
            (works, faults) = Network(new Random(2000 + seed), 3);
            if (WorkEffects.Find(works, faults, Now.AddDays(-730), Now) is [{ Verdict: EffectVerdict.More }]) harmful++;
        }
        Assert.True(helped > 50 && harmful > 50 && useless <= 8, $"{helped} {useless} {harmful}");
    }

    [Fact]
    public void Too_little_work_or_time_says_nothing()
    {
        var (works, faults) = Network(new Random(1), 0.5);
        Assert.Empty(WorkEffects.Find(works.Take(4), faults, Now.AddDays(-730), Now));
        Assert.Empty(WorkEffects.Find(works, faults, Now.AddDays(-400), Now));
        Assert.Empty(WorkEffects.Find(works.Select(w => w with { At = Now.AddDays(-30) }), faults, Now.AddDays(-730), Now));
        Assert.Empty(WorkEffects.Find([new(1, "nema", "x", Now.AddDays(-365))], faults, Now.AddDays(-730), Now));
    }

    [Theory]
    [InlineData("Zamenjen osigurač. U dvorištu je pas, zvati vlasnika.", PlaceNoteKind.Danger, "U dvorištu je pas, zvati vlasnika.")]
    [InlineData("Ključ od stanice je kod domara u školi", PlaceNoteKind.Access, "Ključ od stanice je kod domara u školi")]
    [InlineData("Kabl popravljen. Kanal je poplavljen, treba pumpa.", PlaceNoteKind.Danger, "Kanal je poplavljen, treba pumpa.")]
    [InlineData("Кључ је код домара", PlaceNoteKind.Access, "Кључ је код домара")]
    [InlineData("Kamion ne može da priđe sa severne strane.", PlaceNoteKind.Access, "Kamion ne može da priđe sa severne strane.")]
    [InlineData("Fuse replaced. Wasp nest inside the door.", PlaceNoteKind.Danger, "Wasp nest inside the door.")]
    [InlineData("The key is with the caretaker, call first", PlaceNoteKind.Access, "The key is with the caretaker, call first")]
    public void What_waits_at_a_place_is_read(string text, PlaceNoteKind kind, string sentence) => Assert.Equal(new PlaceNote(kind, sentence), Assert.Single(PlaceNotes.Find(text)));

    [Theory]
    [InlineData("Zamenjena spojnica, sve radi.")]
    [InlineData("Uklonjen osinjak iz ormara.")]
    [InlineData("Pristupljeno popravci u 10 h.")]
    [InlineData("Prekidač zaključan u isključenom položaju.")]
    [InlineData("Accessories cleaned and carefully closed.")]
    [InlineData("Merenje posle popravke, sve u granicama.")]
    [InlineData("Posao gotov za manje od sata.")]
    public void What_is_gone_or_about_the_work_is_not_kept(string text) => Assert.Empty(PlaceNotes.Find(text));

    [Fact]
    public void What_cannot_be_done_in_time_is_told()
    {
        // Ten hours in every week, one job a day.
        List<(DateTime, double)> done = [.. Enumerable.Range(0, 60).Select(i => (Now.AddDays(-0.5 - i * 1.4), 2.0))];
        List<OrderLife> times = [.. done.Select(d => new OrderLife(d.Item1.AddHours(-3), null, d.Item1)), new(Now.AddDays(-300), null, null), new(Now.AddDays(-300), null, null)];
        List<OrderLife> more = [.. Enumerable.Range(0, 60).Select(i => new OrderLife(Now.AddDays(-1 - i), null, null))];
        WaitingWork W(int id, int priority, double hours, double? due) => new(id, priority, hours, due is { } d ? Now.AddDays(d) : null, Now.AddDays(-5));
        var b = Backlog.Of([W(1, 1, 10, 28), W(2, 1, 10, 9), W(3, 3, 10, 2), W(4, 0, 5, null)], done, times, 2, Now)!;
        Assert.InRange(b.PerWeek, 9.9, 12.1);
        Assert.Equal(35, b.Hours);
        Assert.Equal(0, b.Growth);
        // The urgent one goes first and is still late; the second does not fit before its day; the third has time enough.
        Assert.Equal([3, 2], b.Late.Select(l => l.Work.Id));
        Assert.Empty(Backlog.Of([W(1, 1, 5, 30)], done, times, 2, Now)!.Late);
        // With a third crew nobody knows how fast they can be, there was nothing left for it.
        Assert.Null(Backlog.Of([W(1, 1, 5, 30)], done, times, 3, Now));
        Assert.Null(Backlog.Of([W(1, 1, 5, 30)], [.. done.Take(9)], times, 2, Now));
        Assert.InRange(Backlog.Of([W(1, 1, 5, 30)], done, [.. times, .. more], 2, Now)!.Growth, 4, 6);
        Assert.Equal(0, Backlog.Of([W(1, 1, 5, 30)], done, [.. times, .. more.Take(5)], 2, Now)!.Growth);
    }

    [Fact]
    public void Two_orders_for_the_same_work_are_found()
    {
        OpenWork W(int id, string title, string element = "Z14", string kind = "Repair", string tie = "", double? planned = null) => new(id, element, kind, title, tie, planned is { } d ? Now.AddDays(d) : null);
        var twin = Assert.Single(TwinOrders.Find([W(1, "Zamena osigurača u stanici Z14"), W(2, "Zameniti osigurače Z14"), W(3, "Farbanje vrata")]));
        Assert.Equal((1, 2, 2), (twin.First, twin.Second, twin.Common.Count));
        Assert.Empty(TwinOrders.Find([W(1, "Zamena osigurača"), W(2, "Zamena izolatora")]));
        Assert.Empty(TwinOrders.Find([W(1, "Zamena osigurača"), W(2, "Zamena osigurača", "Z15")]));
        Assert.Empty(TwinOrders.Find([W(1, "Zamena osigurača"), W(2, "Zamena osigurača", kind: "Inspection")]));
        Assert.Empty(TwinOrders.Find([W(1, "Zamena osigurača", tie: "5"), W(2, "Zamena osigurača", tie: "6")]));
        Assert.Empty(TwinOrders.Find([W(1, "Pregled uljnog transformatora", planned: 1), W(2, "Pregled uljnog transformatora", planned: 40)]));
        Assert.Empty(TwinOrders.Find([W(1, "Popravka"), W(2, "Popravka krova")]));
        Assert.Single(TwinOrders.Find([W(1, "Replace fuses in substation Z14"), W(2, "Fuse replacement Z14")]));
        Assert.Single(TwinOrders.Find([W(1, "Cable joint replacement"), W(2, "Replacement of the cable joint"), W(3, "cable joint replacement")]));
    }
}

public sealed class SignDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private static async Task<(Func<Type, object[], object> Make, ProposalDesk Desk, WorkOrders Orders)> SignedAsync(WebApplicationFactory<Program> app)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        object Make(Type t, params object[] more) => ActivatorUtilities.CreateInstance(services, t, [guard, .. more]);
        T New<T>(params object[] more) => (T)Make(typeof(T), more);
        var orders = New<WorkOrders>();
        return (Make, New<ProposalDesk>(orders, New<OutageDesk>(), New<AssetDesk>(orders), New<RiskDesk>(), New<MeterCheckDesk>(orders), New<PhaseBalanceDesk>(orders)), orders);
    }

    [Fact]
    public async Task Short_interruptions_of_a_feeder_send_a_crew_before_the_fault()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (now, feeder) = (engine.Snapshot.Time, engine.Model.Feeders[0].Id);
        OutageRow Outage(double days, double minutes, OutageCause cause = OutageCause.Unknown) => new()
            { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = feeder, Feeder = feeder, StartedAt = now.AddDays(-days), EndedAt = now.AddDays(-days).AddMinutes(minutes), Cause = cause };
        await using (var db = Db(app))
        {
            db.Outages.AddRange(Outage(500, 60), Outage(20, 1), Outage(11, 2), Outage(7, 1, OutageCause.ThirdParty));
            await db.SaveChangesAsync();
        }
        var (_, desk, _) = await SignedAsync(app);
        Assert.Empty(await desk.OfKindAsync("omen"));
        await using (var db = Db(app))
        {
            db.Outages.Add(Outage(2, 1));
            await db.SaveChangesAsync();
        }
        var view = (await desk.ViewAsync(again: true))!;
        Assert.Empty(view.Unread);
        var p = Assert.Single(view.Items, p => p.Kind == "omen");
        Assert.Contains(feeder, p.Title);
        Assert.Contains("još nema ranijih", p.Why[1]);
        Assert.True((await desk.AcceptAsync(p.Key)).Ok);
        Assert.Empty(await desk.OfKindAsync("omen"));
        Assert.Empty((await desk.ViewAsync(again: true))!.Items.Where(p => p.Kind == "omen"));
    }

    [Fact]
    public async Task The_same_work_is_closed_once_and_nothing_is_lost()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (_, desk, orders) = await SignedAsync(app);
        async Task<int> Open(string title, string description) => (await orders.CreateAsync(new() { Kind = OrderKind.Repair, Title = title, Description = description, Element = "Z14" })).Id;
        var (first, second) = (await Open("Zamena osigurača Z14", "Faza L2"), await Open("Zameniti osigurače", "Javio domar"));
        int call;
        await using (var db = Db(app))
        {
            var row = new CallRow { Scope = engine.Scope, Station = "Z14", ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", OrderId = second };
            db.Calls.Add(row);
            await db.SaveChangesAsync();
            call = row.Id;
        }
        var p = Assert.Single(await desk.OfKindAsync("twin"));
        Assert.Equal((first, second), p.Payload is OrderTwin t ? (t.Keep.Id, t.Drop.Id) : default);
        var done = await desk.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        await using var after = Db(app);
        Assert.Equal(OrderStatus.Cancelled, (await after.Orders.SingleAsync(o => o.Id == second)).Status);
        var kept = await after.Orders.SingleAsync(o => o.Id == first);
        Assert.Contains("Faza L2", kept.Description);
        Assert.Contains("Javio domar", kept.Description);
        Assert.Equal(first, (await after.Calls.SingleAsync(c => c.Id == call)).OrderId);
        Assert.False((await orders.CloseTwinAsync(first, second)).Ok);
        Assert.False((await orders.CloseTwinAsync(first, first)).Ok);
    }

    [Fact]
    public async Task A_note_about_the_place_waits_for_the_next_crew_until_it_is_no_longer_so()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var section = engine.Model.Branches.First(b => !b.Coupler && !engine.Model.Buses[b.From].IsSource);
        var station = engine.Model.Buses[section.From].Id;
        OrderRow Old(double days, string element, string result) => new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = "Popravka", Element = element, Result = result, CreatedAt = now.AddDays(-days), FinishedAt = now.AddDays(-days), CreatedBy = "ana" };
        await using (var db = Db(app))
        {
            db.Orders.AddRange(Old(100, station, "Zamenjen osigurač. Ključ je kod domara."), Old(50, station, "Ključ je kod domara!"), Old(40, section.Id, "Pas u dvorištu, zvati vlasnika."), Old(2000, section.Id, "Kapija je zaključana."),
                new() { Scope = engine.Scope, Title = "Nov posao", Element = section.Id, Description = "Pazi, nagnut stub.", CreatedAt = now, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var (make, _, orders) = await SignedAsync(app);
        var jobs = (JobDesk)make(typeof(JobDesk), []);
        var order = (await orders.ListAsync(true, "Nov posao")).Single();
        var notes = await jobs.AboutPlaceAsync(order);
        Assert.Equal([PlaceNoteKind.Danger, PlaceNoteKind.Access], notes.Select(n => n.Kind));
        Assert.Contains(station, notes[1].Source);
        Assert.True((await jobs.OutdatedAsync(order, notes[1].Key)).Ok);
        Assert.Equal(PlaceNoteKind.Danger, Assert.Single(await jobs.AboutPlaceAsync(order)).Kind);
        Assert.False((await jobs.OutdatedAsync(order, notes[1].Key)).Ok);
        await using var after = Db(app);
        Assert.Equal((1, 1), (await TrainingSet.CountAsync(after)).Single(g => g.Task == "site") is var g ? (g.Judged, g.Corrected) : default);
    }

    [Fact]
    public async Task Orders_that_will_be_late_are_told_while_there_is_time()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using (var db = Db(app))
        {
            for (var i = 0; i < 24; i++) db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = $"Gotov {i}", CreatedAt = now.AddDays(-2 - 3 * i), StartedAt = now.AddDays(-1 - 3 * i).AddHours(-2), FinishedAt = now.AddDays(-1 - 3 * i), CreatedBy = "ana" });
            for (var i = 0; i < 6; i++) db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Maintenance, Title = $"Posao {(char)('A' + i)}", CreatedAt = now.AddDays(-3), PlannedFrom = now.AddDays(8 + i).AddHours(-6), PlannedTo = now.AddDays(8 + i), CreatedBy = "ana" });
            // Without work left over nobody knows how fast the crews can be.
            for (var i = 0; i < 3; i++) db.Orders.Add(new() { Scope = engine.Scope, Title = $"Davno {(char)('A' + i)}", CreatedAt = now.AddDays(-200), CreatedBy = "ana" });
            db.Orders.Add(new() { Scope = engine.Scope, Title = "Već kasni", CreatedAt = now.AddDays(-9), PlannedFrom = now.AddDays(-2), PlannedTo = now.AddDays(-1), CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var (_, desk, _) = await SignedAsync(app);
        var view = (await desk.BacklogAsync())!;
        Assert.Equal(10, view.Waiting);
        Assert.InRange(view.Late.Count, 3, 6);
        Assert.DoesNotContain(view.Late, l => l.Order.Title == "Već kasni");
        var p = Assert.Single(await desk.OfKindAsync("late"));
        Assert.Contains($"naloga: {view.Late.Count}", p.Title);
    }

    [Fact]
    public async Task Maintenance_is_compared_with_places_where_nothing_was_done()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var places = engine.Model.Branches.Where(b => !b.Coupler).Select(b => b.Id).ToList();
        await using (var db = Db(app))
        {
            OutageRow Fault(string section, double days) => new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = section, Section = section, StartedAt = now.AddDays(-days), EndedAt = now.AddDays(-days).AddHours(2), Cause = OutageCause.Vegetation };
            foreach (var (place, i) in places.Take(16).Select((p, i) => (p, i)))
            {
                db.Outages.AddRange(Fault(place, 690 - i), Fault(place, 500 - i));
                if (i % 2 == 0) db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Maintenance, Status = OrderStatus.Done, Title = "Seča", Element = place, CreatedAt = now.AddDays(-401), FinishedAt = now.AddDays(-400), CreatedBy = "ana" });
                else db.Outages.AddRange(Fault(place, 200 + i), Fault(place, 100 + i));
            }
            await db.SaveChangesAsync();
        }
        var effect = Assert.Single(await Get<AssetReports>(app).WorkEffectsAsync(engine));
        Assert.Equal((8, 0, EffectVerdict.Fewer), (effect.Works.Count, effect.After, effect.Verdict));
        Assert.Contains("Pomaže", WorkResults.Text(effect));
    }
}
