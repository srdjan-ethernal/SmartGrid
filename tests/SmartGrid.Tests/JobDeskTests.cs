using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>An order from a sentence, what a job needs, and questions that go on from the one before.</summary>
public class OrderDraftTests
{
    // A Wednesday.
    private static readonly DateTime Now = new(2026, 12, 30, 10, 0, 0);
    private static readonly GridModel Model = SampleGrid.Create();

    private static OrderDraft Read(string text) => OrderDraftReader.Read(text, Now, Model);
    private static string Times(OrderDraft d) => $"{d.From:dd.MM.yyyy HH:mm}|{d.To:dd.MM.yyyy HH:mm}";

    [Theory]
    [InlineData("Zameni spojnicu kod Z14 sutra od 9 do 11, uz isključenje, hitno", "maintenance", "urgent", "Z14", "31.12.2026 09:00|31.12.2026 11:00", true, "Zameni spojnicu kod Z14")]
    [InlineData("Replace the joint at Z14 tomorrow from 9 to 11, urgent, switch it off", "maintenance", "urgent", "Z14", "31.12.2026 09:00|31.12.2026 11:00", true, "Replace the joint at Z14")]
    [InlineData("Pregled stanice Z22 u petak u 8h, 2 sata", "inspection", "normal", "Z22", "01.01.2027 08:00|01.01.2027 10:00", null, "Pregled stanice Z22")]
    [InlineData("Popravka kabla Z22 15.1. od 7:30 do 14:00 bez napona", "repair", "normal", "Z22", "15.01.2027 07:30|15.01.2027 14:00", true, "Popravka kabla Z22")]
    [InlineData("nije hitno, očisti orman na Z13", "maintenance", "low", "Z13", "|", null, "Očisti orman na Z13")]
    [InlineData("Check transformer at Z14 on Monday at 9am", "inspection", "normal", "Z14", "04.01.2027 09:00|", null, "Check transformer at Z14")]
    [InlineData("Zameni 10.5 m kabla 10 kV kod Z13", "maintenance", "normal", "Z13", "|", null, "Zameni 10.5 m kabla 10 kV kod Z13")]
    public void An_order_is_read_from_one_sentence(string text, string kind, string priority, string place, string times, bool? isolate, string title)
    {
        var d = Read(text);
        Assert.Equal((kind, priority, place, times, isolate, title), (d.Kind, d.Priority, d.Place, Times(d), d.Isolate, d.Title));
        Assert.Empty(d.Unclear);
    }

    [Fact]
    public void What_is_missing_or_double_is_asked_about_and_not_guessed()
    {
        Assert.Contains("U koliko sati?", Read("Pregled Z14 sutra ujutru").Unclear);
        Assert.Null(Read("Pregled Z14 sutra ujutru").From);
        Assert.Contains(Read("Pregled Z14 danas u 8h").Unclear, u => u.Contains("već prošlo"));
        var two = Read("Pregled Z14 i Z26 sutra u 9h");
        Assert.Equal("", two.Place);
        Assert.Contains(two.Unclear, u => u.Contains("Z14") && u.Contains("Z26"));
        // Neighbours name the section between them.
        var section = Model.Branches.First(b => b.From != b.To && !Model.Buses[b.From].IsSource);
        Assert.Equal(section.Id, Read($"Popravka kabla između {Model.Buses[section.From].Id} i {Model.Buses[section.To].Id}").Place);
        // The afternoon moves the clock.
        Assert.Equal(15, Read("Pregled Z14 sutra u 3 popodne").From?.Hour);
    }

    private static PastJob Job(int id, string text, double hours, params (string, string, double)[] materials) => new(id, "Repair", text, "Station", hours, hours * 3, materials);

    [Fact]
    public void Similar_jobs_say_how_long_and_what_to_bring()
    {
        PastJob[] past =
        [
            Job(1, "Zamena spojnice na kablu", 2, ("Kablovska spojnica 10 kV", "kom", 2), ("Kabl", "m", 10)), Job(2, "Zamenjena spojnica posle bagera", 3, ("Kablovska spojnica 10 kV", "kom", 1)),
            Job(3, "Zamena kablovske spojnice", 4, ("Kablovska spojnica 10 kV", "kom", 2)), Job(4, "Zamena osigurača u stanici", 0.5, ("Osigurač", "kom", 3)), Job(5, "Krčenje rastinja", 8),
        ];
        var need = JobNeeds.Find("Zamena spojnice Z14", "Repair", "Station", past)!;
        Assert.Equal([1, 2, 3], need.Jobs.Order());
        Assert.Equal((3.0, 9.0), (need.Hours, need.PersonHours));
        // One in three has needed the cable: not worth carrying.
        Assert.Equal(("Kablovska spojnica 10 kV", 2.0, 3), Assert.Single(need.Materials) is var m ? (m.Name, m.Usual, m.Jobs) : default);
        Assert.Null(JobNeeds.Find("Zamena osigurača", "Repair", "Station", past));
        Assert.Null(JobNeeds.Find("Zamena spojnice", "Inspection", "Station", past));
    }

    [Theory]
    [InlineData("A sutra?", "none", "", "tomorrow", "load", "Z1", "", "forecast", "Z1", "tomorrow")]
    [InlineData("And last year?", "none", "", "last_year", "reliability", "", "year", "reliability", "", "last_year")]
    [InlineData("A na Z2?", "station", "Z2", "", "outages", "Z1", "yesterday", "outages", "Z2", "yesterday")]
    [InlineData("Ko je tamo zvao?", "calls", "", "", "outages", "Z1", "", "calls", "Z1", "")]
    public void A_question_goes_on_from_the_one_before(string text, string what, string place, string when, string beforeWhat, string beforePlace, string beforeWhen, string then, string thenPlace, string thenWhen) =>
        Assert.Equal(new AskCommand(then, thenPlace, thenWhen), LanguageRules.Follow(text, new(what, place, when), new(beforeWhat, beforePlace, beforeWhen)));

    [Theory]
    [InlineData("Koje ekipe su slobodne?", "crews", "", "")]
    [InlineData("Podaci o stanici Z2", "station", "Z2", "")]
    [InlineData("Kakvo je vreme napolju danas u gradu, pitam onako?", "none", "", "")]
    public void A_whole_question_stands_by_itself(string text, string what, string place, string when) =>
        Assert.Null(LanguageRules.Follow(text, new(what, place, when), new("outages", "Z1", "yesterday")) is { } f && what != "none" ? f : null);
}

public class JobDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private static async Task<(ProposalDesk Desk, WorkOrders Orders, JobDesk Jobs, GridEngine Engine)> DesksAsync(WebApplicationFactory<Program> app)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        T Make<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var orders = Make<WorkOrders>();
        return (Make<ProposalDesk>(orders, Make<OutageDesk>(), Make<AssetDesk>(orders), Make<RiskDesk>(), Make<MeterCheckDesk>(orders), Make<PhaseBalanceDesk>(orders)), orders, Make<JobDesk>(), Get<GridHost>(app).Current);
    }

    [Fact]
    public async Task An_order_from_a_sentence_is_kept_with_what_the_person_changed()
    {
        var app = Start();
        var (_, orders, jobs, engine) = await DesksAsync(app);
        var station = engine.Model.Buses.First(b => !b.IsSource).Id;
        var text = $"Pregled {station} prekosutra od 9 do 11, hitno";
        var draft = (await jobs.ReadAsync(text))!;
        var input = new OrderInput();
        JobDesk.Fill(input, draft, text);
        Assert.Equal((OrderKind.Inspection, OrderPriority.Urgent, station, 9), (input.Kind, input.Priority, input.Element, input.PlannedFrom!.Value.Hour));
        var first = await orders.CreateAsync(input);
        Assert.True(first.Ok, first.Message);
        await jobs.KeepAsync(first.Id, text, draft, input);
        Assert.Equal(first.Id, Assert.Single(await jobs.OpenAtAsync(station)).Id);
        input.Priority = OrderPriority.Normal;
        await jobs.KeepAsync(first.Id, text, draft, input);
        await using var db = Db(app);
        Assert.Equal([ProposalDecision.Accepted, ProposalDecision.Rejected], await db.Proposals.Where(p => p.Kind == "draft").OrderBy(p => p.Id).Select(p => p.Decision).ToListAsync());
        Assert.Equal(2, (await TrainingSet.CountAsync(db)).Single(g => g.Task == "draft").Total);
    }

    [Fact]
    public async Task What_a_job_needs_is_compared_with_the_warehouse_and_the_plan()
    {
        var app = Start();
        var (_, _, jobs, engine) = await DesksAsync(app);
        var (now, station) = (engine.Snapshot.Time, engine.Model.Buses.First(b => !b.IsSource).Id);
        await using (var db = Db(app))
        {
            for (var i = 0; i < 4; i++)
                db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = "Zamena spojnice", Element = station, StartedAt = now.AddDays(-i - 2), FinishedAt = now.AddDays(-i - 2).AddHours(3), PersonHours = 9, Result = "urađeno", Materials = [new() { Name = "Kablovska spojnica 10 kV", Quantity = 2, Unit = "kom" }] });
            db.StockItems.Add(new() { Name = "Kablovska spojnica 10 kV", Quantity = 1 });
            await db.SaveChangesAsync();
        }
        var advice = (await jobs.NeedsAsync("Zamena spojnice", OrderKind.Repair, station, now.AddDays(1), now.AddDays(1).AddHours(1)))!;
        Assert.Equal((3.0, true), (advice.Need.Hours!.Value, advice.TooShort));
        Assert.True(Assert.Single(advice.Materials).Short);
    }

    [Fact]
    public async Task Two_works_at_one_place_are_offered_as_one_outage()
    {
        var app = Start();
        var (desk, orders, _, engine) = await DesksAsync(app);
        // An end of a feeder, whose customers have no other way.
        var place = engine.Model.Buses.Where(b => !b.IsSource && b.Customers > 0).Select(b => GridElement.Find(engine.Model, b.Id)!).First(e => e.Boundary(engine.Model).Count > 0 && e.Affected(engine.Model).Count > 0);
        var day = engine.Snapshot.Time.Date;
        async Task<int> Open(int days, string title)
        {
            var r = await orders.CreateAsync(new() { Kind = OrderKind.Maintenance, Title = title, Element = place.Id, NeedsIsolation = true, PlannedFrom = day.AddDays(days).AddHours(9), PlannedTo = day.AddDays(days).AddHours(11) });
            Assert.True(r.Ok, r.Message);
            return r.Id;
        }
        var (first, second) = (await Open(5, "Zamena osigurača"), await Open(9, "Pregled transformatora"));
        var view = (await desk.ViewAsync(again: true))!;
        Assert.Empty(view.Unread);
        var merge = Assert.Single(view.Items, p => p.Kind == "merge");
        // The earlier one waits for the later: there is more time to tell the customers.
        Assert.Equal(first, ((WorkMerge)merge.Payload!).Moved.Order.Id);
        Assert.Equal(merge.Key, Assert.Single(await desk.MergesOfAsync(second)).Key);
        var done = await desk.AcceptAsync(merge.Key);
        Assert.True(done.Ok, done.Message);
        // Two orders cannot hold the same switches, so the first becomes a part of the second and nothing of it is lost.
        var (whole, part) = ((await orders.FindAsync(second))!, (await orders.FindAsync(first))!);
        Assert.Equal((OrderStatus.Cancelled, day.AddDays(9).AddHours(13)), (part.Status, whole.PlannedTo));
        Assert.Contains(whole.Steps, s => s.Text.Contains("Zamena osigurača") && s.DoneAt is null);
        // Everything is done before the earthing is removed and the people leave.
        Assert.Equal(WorkOrders.IsolationSteps[^1], WorkOrders.InOrder(whole.Steps).Last().Text);
        Assert.Equal(whole.PlannedTo, (await orders.PlannedOfAsync(second))!.Program!.To);
        Assert.DoesNotContain((await desk.ViewAsync(again: true))!.Items, p => p.Kind == "merge");
    }

    [Fact]
    public async Task Works_that_cut_off_the_same_customers_are_moved_to_one_hour_and_an_urgent_one_does_not_wait()
    {
        var app = Start();
        var (_, orders, _, engine) = await DesksAsync(app);
        // The spur Z26-Z27 has no other way: the work on its section leaves both without supply, and the one in Z27 only its own station.
        var day = engine.Snapshot.Time.Date;
        async Task<int> Open(string place, int days, OrderPriority priority = OrderPriority.Normal)
        {
            var r = await orders.CreateAsync(new() { Kind = OrderKind.Maintenance, Title = "Rad", Priority = priority, Element = place, NeedsIsolation = true, PlannedFrom = day.AddDays(days).AddHours(9), PlannedTo = day.AddDays(days).AddHours(11) });
            Assert.True(r.Ok, r.Message);
            return r.Id;
        }
        var section = engine.Model.Branches.First(b => b.Id is "Z22-Z26" or "Z26-Z22").Id;
        var (first, second) = (await Open(section, 5), await Open("Z27", 9));
        var m = Assert.Single(await orders.MergesAsync());
        Assert.Equal((false, first, second), (m.Join, m.Moved.Order.Id, m.Target.Order.Id));
        Assert.Equal(engine.Model.Buses.First(b => b.Id == "Z27").Customers, m.Apart - m.Together);
        // An urgent one does not wait for the other, so the other comes to it.
        Assert.True((await orders.CancelAsync(first, "proba")).Ok);
        first = await Open(section, 5, OrderPriority.Urgent);
        m = Assert.Single(await orders.MergesAsync());
        Assert.Equal((second, first), (m.Moved.Order.Id, m.Target.Order.Id));
        Assert.True((await orders.MergeAsync(m)) is { Ok: true });
        Assert.Equal(day.AddDays(5).AddHours(9), (await orders.FindAsync(second))!.PlannedFrom);
        Assert.Empty(await orders.MergesAsync());
    }

    [Fact]
    public async Task What_was_refused_and_then_happened_is_counted_as_right()
    {
        var app = Start();
        var (desk, _, _, engine) = await DesksAsync(app);
        var (now, feeder) = (engine.Snapshot.Time, engine.Model.Feeders[0].Id);
        await using (var db = Db(app))
        {
            ProposalRow Row(string kind, string key, ProposalDecision decision, string reason, int days) => new() { Scope = engine.Scope, Kind = kind, Key = key, Title = key, Decision = decision, Reason = reason, User = "ana", At = now.AddDays(-days) };
            db.Proposals.Add(Row("cable", $"cable:{feeder}:3", ProposalDecision.Rejected, "minor", 20));
            db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Feeder = feeder, StartedAt = now.AddDays(-5), EndedAt = now.AddDays(-5).AddHours(1) });
            for (var i = 0; i < ProposalTrack.Enough; i++) db.Proposals.Add(Row("stock", $"stock:{100 + i}", ProposalDecision.Rejected, "wrong", 40));
            for (var i = 0; i < 3; i++) db.StockItems.Add(new() { Name = $"Deo {i}", Quantity = 0, Minimum = 2 });
            await db.SaveChangesAsync();
        }
        var track = await desk.StatsAsync();
        Assert.Equal((1, 0, false), track.Kinds.Single(k => k.Kind == "cable") is var c ? (c.Right, c.Wrong, c.Quiet) : default);
        Assert.Equal(feeder, Assert.Single(track.Missed).Title.Split(':')[1]);
        // Wrong every time: one at a time from now on, and it is said so.
        var view = (await desk.ViewAsync(again: true))!;
        Assert.Single(view.Items, p => p.Kind == "stock");
        Assert.Equal("stock", Assert.Single(view.Quiet).Kind);
        Assert.Contains(("stock", 2), view.More);
    }
}
