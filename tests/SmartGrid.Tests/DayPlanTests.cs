using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The plan of the day, a form read from one sentence, alarms that keep coming, a warning before a command and the story of an outage.</summary>
public class DayPlanTests : AppTest
{
    private static readonly DateTime Morning = new(2026, 12, 18, 8, 0, 0);
    private static readonly (string, string)[] Store =
        [("Kabl XHE 49-A 3x(1x150 mm²)", "m"), ("Kablovska spojnica 10 kV", "kom"), ("Kablovska završnica 10 kV", "kom"), ("Visokonaponski osigurač 10 kV", "kom"), ("Potporni izolator 10 kV", "kom"), ("Transformator 10/0,4 kV 630 kVA", "kom")];

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();
    private static double Line(DiagramPoint a, DiagramPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static DayJob Job(int id, int rank, double x, double hours = 1, DateTime? from = null, int? crew = null) => new(id, rank, new(x, 0), TimeSpan.FromHours(hours), from, null, crew);

    // ---- calculation -----------------------------------------------------------------------------------

    [Fact]
    public void Urgent_goes_first_and_every_crew_stays_on_its_side()
    {
        DayCrew[] crews = [new(1, Morning, new(0, 0)), new(2, Morning, new(30_000, 0))];
        var plan = DayPlan.Create([Job(1, 1, 1000), Job(2, 1, 29_000), Job(3, 3, 2000), Job(4, 1, 28_000)], crews, Morning.AddHours(8), Line, 30);
        Assert.Empty(plan.Left);
        Assert.Equal([3, 1], plan.Routes[0].Stops.Select(s => s.Job.Id));
        Assert.Equal([2, 4], plan.Routes[1].Stops.Select(s => s.Job.Id));
        Assert.Equal(Morning.AddMinutes(4), plan.Routes[0].Stops[0].Start); // 2 km at 30 km/h
    }

    [Fact]
    public void Agreed_hours_are_kept_and_what_does_not_fit_is_left()
    {
        DayCrew[] one = [new(1, Morning, new(0, 0))];
        var plan = DayPlan.Create([Job(1, 1, 0, 2), Job(2, 1, 0, 2, Morning.AddHours(3)), Job(3, 0, 0, 3), Job(4, 0, 0, 5)], one, Morning.AddHours(8), Line, 30);
        var agreed = plan.Routes[0].Stops.Single(s => s.Job.Id == 2);
        Assert.Equal(Morning.AddHours(3), agreed.Start);
        Assert.Equal(4, Assert.Single(plan.Left).Id);
        Assert.All(plan.Routes[0].Stops, s => Assert.True(s.End <= Morning.AddHours(8)));
        Assert.All(plan.Routes[0].Stops.Zip(plan.Routes[0].Stops.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));
        // The order of another crew does not move to this one.
        Assert.Equal(9, Assert.Single(DayPlan.Create([Job(9, 1, 0, crew: 7)], one, Morning.AddHours(8), Line, 30).Left).Id);
        // Urgent work is planned even when it ends after the day.
        Assert.Empty(DayPlan.Create([Job(5, 3, 0, 10)], one, Morning.AddHours(8), Line, 30).Left);
    }

    [Fact]
    public void Two_hundred_orders_are_shared_in_a_few_seconds()
    {
        var random = new Random(1);
        var jobs = Enumerable.Range(1, 200).Select(i => new DayJob(i, random.Next(4), new(random.Next(50_000), random.Next(50_000)), TimeSpan.FromMinutes(random.Next(20, 120)))).ToList();
        var crews = Enumerable.Range(1, 12).Select(i => new DayCrew(i, Morning, new(random.Next(50_000), random.Next(50_000)))).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var plan = DayPlan.Create(jobs, crews, Morning.AddHours(8), Line, 30);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Equal(200, plan.Left.Count + plan.Routes.Sum(r => r.Stops.Count));
    }

    [Theory]
    [InlineData("Zamenjene 2 spojnice i 15 m kabla, trojica, 2 sata, bager presekao kabl", "Kablovska spojnica 10 kV=2;Kabl XHE 49-A 3x(1x150 mm²)=15", 6.0)]
    [InlineData("Replaced two fuses. Three men, 1.5 hours", "Visokonaponski osigurač 10 kV=2", 4.5)]
    [InlineData("Pregledana stanica, proveren izolator i osigurač. 2 radnika 1 sat", "", 2.0)]
    [InlineData("Zamenjen izolator, fali spojnica, ukupno 3 radna sata", "Potporni izolator 10 kV=1", null)]
    [InlineData("Ugrađena spojnica i završnica 10 kV, dvojica po 3 h", "Kablovska spojnica 10 kV=1;Kablovska završnica 10 kV=1", 6.0)]
    public void The_form_is_read_from_one_sentence(string text, string materials, double? hours)
    {
        // Fuses in English are matched by name only when the list is in English.
        (string, string)[] list = text.StartsWith("Replaced") ? [("High-voltage fuse 10 kV", "pcs"), ("Cable joint 10 kV", "pcs")] : Store;
        var expected = text.StartsWith("Replaced") ? "High-voltage fuse 10 kV=2" : materials;
        var read = OrderFiller.Read(text, list);
        Assert.Equal(expected, string.Join(";", read.Materials.Select(m => $"{m.Name}={m.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)}")));
        Assert.Equal(hours, read.PersonHours);
    }

    [Fact]
    public void Cable_is_not_a_cable_joint()
    {
        (string, string)[] list = [("Cable joint 10 kV", "pcs"), ("Cable XHE 49-A 3x(1x150 mm²)", "m"), ("Cable termination 10 kV", "pcs"), ("Al/St conductor 50/8 mm²", "m")];
        var read = OrderFiller.Read("Replaced 2 cable joints and 15 m of cable, three men, 2 hours, excavator cut the cable", list);
        Assert.Equal([("Cable joint 10 kV", 2d), ("Cable XHE 49-A 3x(1x150 mm²)", 15d)], read.Materials.Select(m => (m.Name, m.Quantity)));
        Assert.Equal(6, read.PersonHours);
        Assert.Empty(read.Unclear);
    }

    [Fact]
    public void What_could_be_two_things_is_asked_and_not_guessed()
    {
        var read = OrderFiller.Read("Zamenjena spojnica, radili smo 3 sata", [("Kablovska spojnica 10 kV", "kom"), ("Kablovska spojnica 35 kV", "kom")]);
        Assert.Empty(read.Materials);
        Assert.Null(read.PersonHours);
        Assert.Equal(2, read.Unclear.Count);
        Assert.Equal("Kablovska spojnica 35 kV", Assert.Single(OrderFiller.Read("Zamenjena spojnica 35 kV", [("Kablovska spojnica 10 kV", "kom"), ("Kablovska spojnica 35 kV", "kom")]).Materials).Name);
        Assert.Contains(OrderFiller.Read("Zamenjen kabl", Store).Unclear, u => u.Contains("Kabl XHE"));
    }

    [Fact]
    public void The_same_alarm_is_the_same_words_without_the_values()
    {
        Assert.Equal(AlarmHabits.Pattern("Deonica Z13-Z14 preopterećena 112%"), AlarmHabits.Pattern("Deonica Z13-Z14 preopterećena 108,5%"));
        Assert.NotEqual(AlarmHabits.Pattern("Deonica Z13-Z14 preopterećena 112%"), AlarmHabits.Pattern("Deonica Z13-Z15 preopterećena 112%"));
        List<AlarmEntry> journal = [];
        for (var i = 0; i < 12; i++)
        {
            journal.Add(new(Morning.AddHours(i), $"Napon Z5 {90 + i}%", false));
            journal.Add(new(Morning.AddHours(i).AddMinutes(2), "Napon Z5 95%", true));
        }
        journal.Add(new(Morning.AddHours(13), "Ispad izvoda", false));
        var found = AlarmHabits.Find(journal);
        var habit = Assert.Single(found.Habits);
        Assert.Equal((12, TimeSpan.FromMinutes(2), true), (habit.Count, habit.Usual!.Value, habit.Flickers));
        Assert.Equal(12.0 / 13, found.Share, 3);
    }

    // ---- with the database ----------------------------------------------------------------------------

    private static async Task<(DayPlanDesk Desk, ProposalDesk Proposals, WorkOrders Orders)> DeskAsync(WebApplicationFactory<Program> app, string role = Roles.Dispatcher)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, role == Roles.Dispatcher ? "ana" : "gost", role));
        T Make<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var orders = Make<WorkOrders>();
        return (Make<DayPlanDesk>(orders), Make<ProposalDesk>(orders, Make<OutageDesk>(), Make<AssetDesk>(orders), Make<RiskDesk>(), Make<MeterCheckDesk>(orders), Make<PhaseBalanceDesk>(orders)), orders);
    }

    [Fact]
    public async Task The_plan_is_changed_accepted_and_kept_as_an_example()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (desk, proposals, orders) = await DeskAsync(app);
        foreach (var name in new[] { "Ekipa 1", "Ekipa 2" }) Assert.True((await orders.SaveCrewAsync(0, name, "", "", true)).Ok);
        var stations = engine.Model.Buses.Where(b => !b.IsSource).Take(4).Select(b => b.Id).ToList();
        for (var i = 0; i < 3; i++)
            Assert.True((await orders.CreateAsync(new() { Title = $"Pregled {i}", Kind = OrderKind.Inspection, Element = stations[i], Priority = i == 2 ? OrderPriority.Urgent : OrderPriority.Normal })).Ok);
        Assert.True((await orders.CreateAsync(new() { Title = "Zamena opreme", Kind = OrderKind.Repair, Element = stations[3], NeedsIsolation = true })).Ok);
        Assert.Contains((await proposals.ViewAsync(again: true))!.Items, p => p.Kind == "day");

        var (from, to) = desk.Today();
        var plan = (await desk.ViewAsync(from, to))!;
        Assert.Equal(3, plan.Waiting);
        Assert.Contains("isključenja", Assert.Single(plan.Left).Why);
        var (crew, stop) = plan.Crews.SelectMany(c => c.Stops.Select(s => (c.Crew, s))).First(x => x.s.Order.Title == "Pregled 0");
        var other = plan.All.Single(c => c.Id != crew.Id);
        var out_ = plan.Crews.SelectMany(c => c.Stops).Single(s => s.Order.Title == "Pregled 1").Order.Id;

        plan = (await desk.ViewAsync(from, to, new Dictionary<int, int> { [stop.Order.Id] = other.Id, [out_] = DayPlanDesk.NotToday }))!;
        Assert.Equal((2, 2), (plan.Waiting, plan.Left.Count));
        var result = await desk.AcceptAsync(plan);
        Assert.True(result.Ok, result.Message);
        var moved = (await orders.FindAsync(stop.Order.Id))!;
        Assert.Equal((OrderStatus.Assigned, other.Id), (moved.Status, moved.CrewId));
        Assert.NotNull(moved.PlannedFrom);
        await using (var db = Db(app))
        {
            var kept = await db.Proposals.Where(p => p.Kind == "plan").ToListAsync();
            Assert.Equal(2, kept.Count);
            Assert.Equal((ProposalDecision.Rejected, "changed"), kept.Where(k => k.OrderId == stop.Order.Id).Select(k => (k.Decision, k.Reason)).Single());
            Assert.Equal(ProposalDecision.Accepted, kept.Single(k => k.OrderId != stop.Order.Id).Decision);
        }
        // Accepted twice, or from an old screen: nothing is given out again.
        Assert.False((await desk.AcceptAsync(plan)).Ok);
        // Such decisions are not among the decisions about proposals of the list.
        Assert.DoesNotContain((await proposals.StatsAsync()).Kinds, s => s.Kind == "plan");
        Assert.Null(await (await DeskAsync(app, Roles.Viewer)).Desk.ViewAsync(from, to));
    }

    [Fact]
    public async Task The_crew_sends_what_was_read_and_the_warehouse_knows_it()
    {
        var app = Start();
        var (_, _, orders) = await DeskAsync(app);
        Assert.True((await orders.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        var crew = (await orders.CrewsAsync()).Single().Id;
        var station = Get<GridHost>(app).Current.Model.Buses.First(b => !b.IsSource).Id;
        Assert.True((await orders.CreateAsync(new() { Title = "Popravka", Kind = OrderKind.Repair, Element = station })).Ok);
        var id = (await orders.ListAsync(active: true)).Single().Id;
        Assert.True((await orders.AssignAsync(id, crew)).Ok);
        await using (var db = Db(app))
        {
            db.StockItems.AddRange(Store.Select(s => new StockItemRow { Name = s.Item1, Unit = s.Item2, Quantity = 100 }));
            await db.SaveChangesAsync();
        }
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "pera", Roles.Crew, password: password);
        await using (var db = Db(app)) await db.Users.Where(u => u.UserName == "pera").ExecuteUpdateAsync(u => u.SetProperty(x => x.CrewId, crew));
        var phone = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(phone, "pera", password)).StatusCode);

        async Task<JsonElement> PostAsync(string path, params (string, string)[] fields)
        {
            var page = await phone.GetStringAsync($"/teren/nalozi/{id}");
            var form = fields.Select(f => KeyValuePair.Create(f.Item1, f.Item2)).ToList();
            form.Add(new("__RequestVerificationToken", Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value));
            form.Add(new("verzija", Regex.Match(page, "name=\"verzija\" value=\"([0-9]+)\"").Groups[1].Value));
            return JsonDocument.Parse(await (await phone.PostAsync($"/teren/nalozi/{id}/{path}", new FormUrlEncodedContent(form))).Content.ReadAsStringAsync()).RootElement;
        }

        Assert.True((await PostAsync("radnja", ("radnja", "pocinjemo"))).GetProperty("ok").GetBoolean());
        const string text = "Zamenjene 2 spojnice i 15 m kabla, trojica, 2 sata";
        var read = await PostAsync("procitaj", ("tekst", text));
        Assert.Equal("6", read.GetProperty("sati").GetString());
        Assert.Equal(2, read.GetProperty("materijal").GetArrayLength());
        await using (var db = Db(app)) Assert.Equal(100, (await db.StockItems.SingleAsync(i => i.Name.Contains("spojnica"))).Quantity); // only read so far

        // The crew corrects 15 m to 12 m.
        var done = await PostAsync("radnja", ("radnja", "zavrsi"), ("tekst", text), ("broj", "6"), ("procitano", "1"),
            ("materijal", "Kablovska spojnica 10 kV"), ("kolicina", "2"), ("mera", "kom"), ("materijal", "Kabl XHE 49-A 3x(1x150 mm²)"), ("kolicina", "12"), ("mera", "m"));
        Assert.True(done.GetProperty("ok").GetBoolean(), done.ToString());
        await using (var db = Db(app))
        {
            var order = await db.Orders.Include(o => o.Materials).SingleAsync(o => o.Id == id);
            Assert.Equal([(2.0, true), (12.0, true)], order.Materials.OrderBy(m => m.Id).Select(m => (m.Quantity, m.StockItemId is not null)));
            var example = await db.Proposals.SingleAsync(p => p.Kind == "fill");
            Assert.Equal((ProposalDecision.Rejected, "changed"), (example.Decision, example.Reason));
        }
        // No longer their open work.
        Assert.False((await PostAsync("procitaj", ("tekst", text))).GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Alarms_that_keep_coming_become_a_proposal()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (station, now) = (engine.Model.Buses.First(b => !b.IsSource).Id, engine.Snapshot.Time);
        await using (var db = Db(app))
        {
            for (var i = 0; i < 12; i++)
            {
                db.Events.Add(new() { Time = now.AddDays(-2).AddMinutes(i * 60), RecordedAt = DateTime.UtcNow, Source = "Alarm", Text = $"{station}: napon {90 + i}%", Severity = Severity.Warning });
                db.Events.Add(new() { Time = now.AddDays(-2).AddMinutes(i * 60 + 2), RecordedAt = DateTime.UtcNow, Source = "Alarm", Text = $"Prestao: {station}: napon 96%" });
            }
            await db.SaveChangesAsync();
        }
        var (_, desk, orders) = await DeskAsync(app);
        var proposal = Assert.Single((await desk.ViewAsync(again: true))!.Items, p => p.Kind == "alarm");
        Assert.Contains(proposal.Why, w => w.Contains("12"));
        Assert.True((await desk.AcceptAsync(proposal.Key)).Ok);
        Assert.Equal((OrderKind.Inspection, station), (await orders.ListAsync(active: true)).Select(o => (o.Kind, o.Element)).Single());
    }

    [Fact]
    public async Task Before_voltage_returns_the_reported_danger_and_the_crew_at_work_are_said()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var look = Get<SecondLook>(app);
        var (model, live) = (engine.Model, engine.Snapshot.Topology);
        // A closed switch that feeds some stations.
        var (sw, lost) = model.Switches.Where(s => engine.Snapshot.Closed[s.Index] && !model.IsSupplySwitch(s.Index)).Select(s =>
        {
            var closed = engine.Snapshot.Closed.ToArray();
            closed[s.Index] = false;
            var without = Topology.Trace(model, closed);
            return (s.Index, Lost: model.Buses.Where(b => live.IsLive(b.Index) && !without.IsLive(b.Index)).Select(b => b.Id).ToList());
        }).First(x => x.Lost.Count >= 2);
        await using (var db = Db(app))
        {
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = lost[0], Note = "deda je na aparatu za kiseonik" });
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = lost[0], Note = "visi žica preko puta" });
            db.KeyCustomers.Add(new() { Station = lost[1], Name = "Dom zdravlja" });
            var crew = new CrewRow { Name = "Ekipa 1", Active = true };
            db.Orders.Add(new() { Scope = engine.Scope, Title = "Popravka", Element = lost[1], Status = OrderStatus.Working, Crew = crew, CreatedAt = engine.Snapshot.Time, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var opening = await look.FindAsync(engine, sw, close: false);
        Assert.Equal(["key", "medical"], opening.Select(f => f.Kind).Order());
        Assert.True(engine.Operate(sw, false, "ana").Ok);
        for (var i = 0; i < 50 && engine.Snapshot.Closed[sw]; i++) await Task.Delay(100);
        // By hand the crew has to go there first, so then the picture is taken from a copy of the network with the switch open.
        if (!engine.Snapshot.Closed[sw])
        {
            var closing = await look.FindAsync(engine, sw, close: true);
            Assert.Contains(closing, f => f is { Kind: "danger", Grave: true } && f.Text.Contains("visi žica"));
            Assert.Contains(closing, f => f is { Kind: "crew", Grave: true });
            await look.KeepAsync(engine, "ana", sw, true, closing, went: false);
            await using var db = Db(app);
            Assert.Equal(ProposalDecision.Accepted, (await db.Proposals.SingleAsync(p => p.Kind == "look")).Decision);
        }
        else Assert.Fail("The chosen switch did not open.");
    }

    [Fact]
    public void The_story_of_an_outage_says_only_what_is_recorded()
    {
        var outage = new OutageRow
        {
            Id = 5, Origin = OutageOrigin.Trip, Device = "Q1", Feeder = "Izvod 1", Section = "Z12-Z13", StartedAt = Morning, EndedAt = Morning.AddMinutes(95), Cause = OutageCause.Animals,
            Stations = [new() { Station = "Z12", Customers = 200, From = Morning, To = Morning.AddMinutes(12) }, new() { Station = "Z13", Customers = 100, From = Morning, To = Morning.AddMinutes(95) }],
        };
        var text = OutageStory.Write(outage, [], Morning.AddHours(5));
        foreach (var part in new[] { "Z12-Z13", "Q1", "životinje", "300", "12 min", "1 h 35 min" }) Assert.Contains(part, text);
        Assert.DoesNotContain("Nalog", text);
        Assert.DoesNotContain("  ", text);
        // An outage that is still running, without a known place.
        var running = OutageStory.Write(new() { Origin = OutageOrigin.Trip, Device = "Q1", StartedAt = Morning, Stations = [new() { Station = "Z1", Customers = 40, From = Morning }] }, [], Morning.AddHours(1));
        Assert.Contains("40", running);
        Assert.DoesNotContain("Uzrok", running);
    }

    [Fact]
    public async Task Decisions_from_other_pages_are_examples_too()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using (var db = Db(app))
        {
            db.Proposals.AddRange(Proposals.Kept(engine, "ana", "plan", "plan:1", "Nalog 1", "x", new { }, true), Proposals.Kept(engine, "ana", "fill", "fill:1", "Nalog 1", "x", new { }, false),
                Proposals.Kept(engine, "ana", "story", "story:1", "Prekid 1", "x", new { offered = "javiti na 064 123 4567", customers = 1234567890 }, true), Proposals.Kept(engine, "ana", "look", "look:Q1", "close Q1", "x", new { }, false, null, "went_on"));
            await db.SaveChangesAsync();
        }
        await using var read = Db(app);
        var groups = await TrainingSet.CountAsync(read);
        foreach (var task in new[] { "plan", "fill", "story", "look" }) Assert.Equal(1, groups.Single(g => g.Task == task).Kinds.Sum(k => k.Count));
        var (lines, count) = await TrainingSet.ExportAsync(read);
        Assert.Equal(4, count);
        Assert.Contains("went_on", lines);
        Assert.Contains("1234567890", lines);
        Assert.DoesNotContain("123 4567", lines);
    }
}
