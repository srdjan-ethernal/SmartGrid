using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Why this plan, an order whose text says more than its form, a search through what was written, and the last days in words.</summary>
public class OrderCheckTests : AppTest
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);
    private static readonly (string, string)[] Store = [("Kabl XHE 49-A 3x(1x150 mm²)", "m"), ("Kablovska spojnica 10 kV", "kom"), ("Kablovska završnica 10 kV", "kom"), ("Visokonaponski osigurač 10 kV", "kom")];

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private static async Task<(Func<Type, object[], object> Make, AccessGuard Guard)> SignedAsync(WebApplicationFactory<Program> app, string name = "ana", string role = Roles.Dispatcher)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, name, role));
        return ((type, more) => ActivatorUtilities.CreateInstance(services, type, [guard, .. more]), guard);
    }

    private static async Task<ProposalDesk> DeskAsync(WebApplicationFactory<Program> app)
    {
        var (make, _) = await SignedAsync(app);
        T Make<T>(params object[] more) => (T)make(typeof(T), more);
        var orders = Make<WorkOrders>();
        return Make<ProposalDesk>(orders, Make<OutageDesk>(), Make<AssetDesk>(orders), Make<RiskDesk>(), Make<MeterCheckDesk>(orders), Make<PhaseBalanceDesk>(orders));
    }

    private static OrderRow Done(string scope, DateTime at, string result, string element = "", double hours = 0, string title = "Popravka kabla") => new()
    { Scope = scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = title, Element = element, Result = result, PersonHours = hours, CreatedAt = at.AddHours(-3), StartedAt = at.AddHours(-2), FinishedAt = at, CreatedBy = "ana" };

    // ---- why this plan -----------------------------------------------------------------------------------

    [Fact]
    public void A_plan_says_over_which_switch_supply_comes_and_why_not_over_another()
    {
        var model = SampleGrid.Create();
        var results = new HashSet<OptionResult>();
        var plans = 0;
        foreach (var branch in model.Branches.Select(b => b.Index))
        {
            var engine = new GridEngine(model, Evening);
            engine.SetAutoFlisr(false, "test");
            engine.InjectFault(branch, "test");
            engine.Advance(TimeSpan.FromSeconds(30));
            foreach (var plan in engine.Snapshot.Plans.Where(p => p.Kind == PlanKind.Restoration))
            {
                plans++;
                results.UnionWith(plan.Options.Select(o => o.Result));
                Assert.True(plan.Options.Count <= PlanOptions.Most);
                Assert.All(plan.Options.Where(o => o.Result == OptionResult.Chosen), o => Assert.Contains(plan.Steps, s => s.Close && s.Switch == o.Switch));
                Assert.All(plan.Options.Where(o => o.Result == OptionResult.Overloaded), o => Assert.True(o.Loading > 100));
                Assert.All(plan.Options.Where(o => o.Result != OptionResult.Chosen), o => Assert.DoesNotContain(plan.Steps, s => s.Close && s.Switch == o.Switch));
                // Nobody who can get supply back is left out of the first sentence.
                Assert.NotEmpty(PlanWords.Why(plan, model));
                Assert.Equal(plan.Options.Count(o => o.Result != OptionResult.Chosen), PlanWords.Others(plan, model).Count);
                Assert.All(PlanWords.Others(plan, model), t => Assert.DoesNotContain("NaN", t));
            }
        }
        Assert.True(plans > 0);
        Assert.Contains(OptionResult.Chosen, results);
        Assert.True(results.Count > 1, string.Join(", ", results));
    }

    [Fact]
    public void Tried_reserves_agree_with_the_plan_that_would_use_them()
    {
        var model = SampleGrid.Create();
        foreach (var branch in model.Branches.Select(b => b.Index))
        {
            var engine = new GridEngine(model, Evening);
            engine.SetAutoFlisr(false, "test");
            engine.InjectFault(branch, "test");
            engine.Advance(TimeSpan.FromSeconds(30));
            // When one switch gives supply to everybody, no other that fits alone may be less loaded.
            foreach (var plan in engine.Snapshot.Plans.Where(p => p is { Kind: PlanKind.Restoration, Limited: false } && p.Options.Count(o => o.Result == OptionResult.Chosen) == 1 && p.Steps.Count(s => s.Close) == 1))
                Assert.All(plan.Options.Where(o => o.Result == OptionResult.Fits), o => Assert.True(o.Loading >= plan.MaxLoadingAfter - 0.1 || model.Switches[plan.Steps.First(s => s.Close).Switch].NormallyClosed));
        }
    }

    [Fact]
    public async Task A_refused_plan_is_kept_with_the_reason_and_what_it_looked_like()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var plan = Enumerable.Range(0, engine.Model.Branches.Count).Select(b =>
        {
            var other = new GridEngine(engine.Model, Evening);
            other.SetAutoFlisr(false, "test");
            other.InjectFault(b, "test");
            other.Advance(TimeSpan.FromSeconds(30));
            return other.Snapshot.Plans.FirstOrDefault(p => p.Options.Count > 1);
        }).First(p => p is not null)!;
        var decisions = Get<PlanDecisions>(app);
        await decisions.KeepAsync(engine, "ana", plan, "better");
        await decisions.KeepAsync(engine, "ana", plan, null);
        await using var db = Db(app);
        Assert.Equal(["better", ""], await db.Proposals.OrderBy(p => p.Id).Select(p => p.Reason).ToListAsync());
        var group = (await TrainingSet.CountAsync(db)).Single(g => g.Task == "flisr");
        Assert.Equal((2, 1), (group.Judged, group.Corrected));
        Assert.Contains("\"options\"", (await TrainingSet.ExportAsync(db)).Lines);
        // It is a decision about a plan, and not a proposal of the list.
        Assert.Equal(0, (await TrainingSet.CountAsync(db)).Single(g => g.Task == "advice").Judged);
    }

    // ---- the text and the form of an order ----------------------------------------------------------------

    [Theory]
    [InlineData("Zamenjene 2 spojnice i 15 m kabla, trojica, 2 sata", "", 6.0, "Material Kablovska spojnica 10 kV 2;Material Kabl XHE 49-A 3x(1x150 mm²) 15")]
    [InlineData("Zamenjene 2 spojnice i 15 m kabla, trojica, 2 sata", "spojnica=2;kabl=15", 6.0, "")]
    [InlineData("Zamenjene 2 spojnice, trojica, 2 sata", "Kablovska spojnica 10 kV=1", 0.0, "Quantity Kablovska spojnica 10 kV 2;Hours  6")]
    [InlineData("Zamenjene 2 spojnice", "Kablovska spojnica 10 kV=3", 4.0, "")]
    [InlineData("Replaced two fuses. Three men, 1.5 hours", "Visokonaponski osigurač 10 kV=2", 5.0, "")]
    [InlineData("Pregledana spojnica, sve u redu", "", 1.0, "")]
    [InlineData("", "", 0.0, "")]
    public void Only_what_the_text_says_and_the_form_does_not_is_found(string text, string entered, double hours, string expected)
    {
        var materials = entered.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split('=')).Select(m => (m[0], double.Parse(m[1]))).ToList();
        var found = OrderCheck.Find(text, materials, hours, Store);
        Assert.Equal(expected.Split(';', StringSplitOptions.RemoveEmptyEntries).Order(), found.Select(f => $"{f.Gap} {f.Name} {f.Said:0.##}").Order());
        Assert.All(found, f => Assert.NotEqual("", OrderCheck.Text(f)));
    }

    [Fact]
    public async Task An_accepted_check_fills_the_order_and_takes_the_material_once()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        int id, right;
        await using (var db = Db(app))
        {
            db.StockItems.Add(new() { Name = "Kablovska spojnica 10 kV", Unit = "kom", Quantity = 10, Minimum = 1 });
            var (row, fine) = (Done(engine.Scope, engine.Snapshot.Time.AddHours(-1), "Zamenjene 2 spojnice, trojica, 2 sata"), Done(engine.Scope, engine.Snapshot.Time.AddHours(-1), "Zategnut provodnik", hours: 2));
            db.Orders.AddRange(row, fine);
            await db.SaveChangesAsync();
            (id, right) = (row.Id, fine.Id);
        }
        var desk = await DeskAsync(app);
        Assert.Null(await desk.CheckOfAsync(right));
        var check = (await desk.CheckOfAsync(id))!;
        Assert.Equal(3, check.Why.Count);
        Assert.Contains((await desk.ViewAsync())!.Items, p => p.Key == check.Key);

        Assert.True((await desk.AcceptAsync(check.Key)).Ok);
        Assert.False((await desk.AcceptAsync(check.Key)).Ok);
        Assert.Null(await desk.CheckOfAsync(id));
        await using (var db = Db(app))
        {
            var order = await db.Orders.Include(o => o.Materials).Include(o => o.Log).SingleAsync(o => o.Id == id);
            Assert.Equal(6, order.PersonHours);
            Assert.Equal(("Kablovska spojnica 10 kV", 2), (order.Materials.Single().Name, order.Materials.Single().Quantity));
            Assert.Contains(order.Log, l => l.User == "ana" && l.Text.Contains("spojnica"));
            Assert.Equal((ProposalDecision.Accepted, "check"), (await db.Proposals.Select(p => new { p.Decision, p.Kind }).SingleAsync()) is var p ? (p.Decision, p.Kind) : default);
        }
    }

    [Fact]
    public async Task Correct_data_are_not_asked_about_again()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        int id;
        await using (var db = Db(app))
        {
            var row = Done(engine.Scope, engine.Snapshot.Time.AddDays(-60), "Trojica, 2 sata", hours: 1);
            db.Orders.Add(row);
            await db.SaveChangesAsync();
            id = row.Id;
        }
        var desk = await DeskAsync(app);
        // Too old for the list, but its own page still says it.
        Assert.DoesNotContain((await desk.ViewAsync())!.Items, p => p.Kind == "check");
        Assert.True((await desk.RejectAsync((await desk.CheckOfAsync(id))!.Key, "wrong")).Ok);
        Assert.Null(await desk.CheckOfAsync(id));
        await using var after = Db(app);
        Assert.Equal(1, (await after.Orders.SingleAsync()).PersonHours);
    }

    // ---- search ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("kad smo zadnji put menjali spojnicu na Z1", 0)]
    [InlineData("when did we last replace a joint on Z1", 0)]
    [InlineData("bageri", 1)]
    [InlineData("excavator", 1)]
    [InlineData("TS-12", 2)]
    [InlineData("Šta je bilo sa transformatorom?", 2)]
    [InlineData("замена спојнице", 0)]
    public void Words_are_found_in_every_form_and_in_both_languages(string query, int expected)
    {
        var search = new TextSearch(["Zamenjena kablovska spojnica posle proboja. Z1", "Bager je presekao kabl kod škole. Z2", "Curi ulje na transformatoru u stanici DV-03/TS-12. Z3", "Pregled opreme, sve u redu. Z1"]);
        Assert.Equal(expected, search.Find(query, 5)[0].Doc);
    }

    [Fact]
    public void Nothing_is_offered_when_most_of_the_question_is_missing()
    {
        var search = new TextSearch(["Zamenjena spojnica", "Pregled stanice", "Pregled voda"]);
        Assert.Empty(search.Find("vatrogasci u podrumu", 5));
        Assert.Empty(search.Find("kad smo to", 5));
        Assert.Empty(new TextSearch([]).Find("spojnica", 5));
        var hit = Assert.Single(search.Find("spojnica", 5));
        Assert.Equal((0, 1.0), (hit.Doc, hit.Share));
        Assert.Equal(["Zamenjena ", "spojnica"], TextSearch.Snippet("Zamenjena spojnica", "spojnice").Select(p => p.Text));
        var cut = TextSearch.Snippet(string.Join(' ', Enumerable.Repeat("reč", 200)) + " spojnica kraj", "spojnica", 60);
        Assert.Contains(cut, p => p is { Hit: true, Text: "spojnica" });
        Assert.True(cut.Sum(p => p.Text.Length) < 120);
    }

    [Fact]
    public void Forty_thousand_records_are_searched_at_once()
    {
        var random = new Random(1);
        string[] words = ["spojnica", "kabl", "stanica", "osigurač", "provodnik", "pregled", "zamenjen", "vetar", "drvo", "transformator", "curi", "ulje", "varniči", "popravljeno"];
        var texts = Enumerable.Range(0, 40_000).Select(i => $"Nalog {i}: {string.Join(' ', Enumerable.Range(0, 15).Select(_ => words[random.Next(words.Length)]))} TS-{i % 500:000}").ToList();
        var search = new TextSearch(texts);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Contains("TS-123", texts[search.Find("spojnica TS-123", 20)[0].Doc]);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task The_last_time_is_told_and_calls_are_only_for_dispatchers()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (now, station) = (engine.Snapshot.Time, engine.Model.Buses.First(b => !b.IsSource));
        var normal = Topology.Trace(engine.Model, engine.Model.NormalState());
        var feeder = engine.Model.Feeders[normal.NodeFeeder[station.Index]].Id;
        int last;
        await using (var db = Db(app))
        {
            var newest = Done(engine.Scope, now.AddDays(-10), "Zamenjena spojnica", station.Id);
            db.Orders.AddRange(Done(engine.Scope, now.AddYears(-1), "Zamenjena spojnica i završnica", station.Id), Done(engine.Scope, now.AddDays(-1), "Pregledan ormar", station.Id));
            await db.SaveChangesAsync();
            db.Orders.Add(newest);
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = now, ReceivedBy = "ana", Kind = CallKind.Other, Station = station.Id, Note = "gori spojnica kod komšije" });
            await db.SaveChangesAsync();
            last = newest.Id;
        }
        var (make, _) = await SignedAsync(app);
        var search = (RecordSearch)make(typeof(RecordSearch), []);
        var answer = (await search.FindAsync($"kad smo zadnji put menjali spojnicu na {feeder}"))!;
        Assert.Equal((RecordKind.Order, last), (answer.Latest!.Kind, answer.Latest.Id));
        Assert.Contains(answer.Found, f => f.Snippet.Any(p => p.Hit && p.Text == "spojnica"));
        Assert.Contains((await search.FindAsync("gori kod komšije"))!.Found, f => f.Record.Kind == RecordKind.Call);
        // The time in the question is a condition.
        var before = (await search.FindAsync("spojnica prošle godine"))!;
        Assert.NotEqual("", before.Period);
        Assert.All(before.Found, f => Assert.Equal(now.Year - 1, f.Record.At.Year));
        Assert.NotEmpty(before.Found);

        Assert.True(await search.JudgeAsync(answer, answer.Found[0].Record));
        Assert.True(await search.JudgeAsync(answer, null));
        await using (var db = Db(app)) Assert.Equal(["", "none"], await db.Proposals.OrderBy(p => p.Id).Select(p => p.Reason).ToListAsync());

        var (viewer, _) = await SignedAsync(app, "gost", Roles.Viewer);
        Assert.DoesNotContain((await ((RecordSearch)viewer(typeof(RecordSearch), [])).FindAsync("gori kod komšije"))!.Found, f => f.Record.Kind == RecordKind.Call);
    }

    // ---- the last days in words -----------------------------------------------------------------------------

    [Fact]
    public async Task The_story_counts_the_period_and_the_one_before_and_a_corrected_one_is_kept()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var station = engine.Model.Buses.First(b => !b.IsSource && b.Customers > 0);
        OutageRow Outage(double days, OutageCause cause) => new()
        {
            Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Device = station.Id, Feeder = "Z9", StartedAt = now.AddDays(-days), EndedAt = now.AddDays(-days).AddHours(2), Cause = cause,
            Stations = [new() { Station = station.Id, Name = station.Name, Customers = station.Customers, From = now.AddDays(-days), To = now.AddDays(-days).AddHours(2) }],
        };
        await using (var db = Db(app))
        {
            db.Outages.AddRange(Outage(1, OutageCause.Weather), Outage(2, OutageCause.Weather), Outage(3, OutageCause.Unknown), Outage(9, OutageCause.Weather));
            db.Orders.Add(Done(engine.Scope, now.AddDays(-1), "Gotovo", hours: 5));
            await db.SaveChangesAsync();
        }
        var (make, _) = await SignedAsync(app);
        var story = (PeriodStory)make(typeof(PeriodStory), []);
        Assert.Null(await story.WriteAsync(8));
        Assert.Null(await story.LastAsync());
        var text = (await story.WriteAsync(7))!;
        Assert.Contains("prekida je bilo 3, a u 7 dana pre toga 1", text);
        Assert.Contains("2 od 3", text);
        Assert.Contains("Z9: 3", text);
        Assert.Contains("bez upisanog uzroka: 1", text);
        Assert.Contains("završile naloga: 1 (ranije 0), za 5 radnih sati", text);
        Assert.False((await story.KeepAsync(7, text, " ")).Ok);
        Assert.True((await story.KeepAsync(7, text, text + "\nUvodi se nova ekipa.")).Ok);
        Assert.EndsWith("nova ekipa.", (await story.LastAsync())!.Text);
        await using var after = Db(app);
        Assert.Equal((1, 1), (await TrainingSet.CountAsync(after)).Single(g => g.Task == "summary") is var g ? (g.Judged, g.Corrected) : default);
    }

    [Theory]
    [InlineData("Šta da uradim prvo?", "first")]
    [InlineData("What should I do first?", "first")]
    [InlineData("Kad smo zadnji put menjali spojnicu na Z1?", "search")]
    [InlineData("When did we last replace a fuse?", "search")]
    [InlineData("Koliko ima spojnica u magacinu?", "stock")]
    [InlineData("Ko je sada bez struje?", "outages")]
    public void New_questions_are_understood_by_the_lists_of_words(string question, string command) => Assert.Equal(command, LanguageRules.Ask(question, _ => false).Do);
}
