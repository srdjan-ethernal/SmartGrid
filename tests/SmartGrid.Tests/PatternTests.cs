using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;

namespace SmartGrid.Tests;

/// <summary>What the records say when they are put side by side: a common cause, a misplaced meter, estimates that miss, a language, a weak spot.</summary>
public class PatternTests
{
    private static readonly DateTime Start = new(2026, 6, 1, 10, 0, 0);
    private static PatternItem Cable(int id, string maker, string type, int year, int failures, double exposure = 5) => new(id, $"K{id}", AssetKind.Cable, maker, type, year, exposure, failures, 100 + id);

    [Fact]
    public void A_series_that_fails_is_found_and_one_bad_cable_is_not_a_series()
    {
        var good = Enumerable.Range(1, 30).Select(i => Cable(i, i % 2 == 0 ? "A" : "B", "X1", 1990 + i, i == 7 ? 1 : 0));
        var bad = Enumerable.Range(41, 8).Select(i => Cable(i, "C", "X2", 2011, i < 46 ? 1 : 0));
        var pattern = Assert.Single(FaultPatterns.Find(good.Concat(bad)));
        Assert.Equal((8, 5, 30, 1), (pattern.Items, pattern.Failed, pattern.Others, pattern.OthersFailed));
        Assert.True(pattern.Times > 10);
        // The ones that have not failed yet, those with the most customers first.
        Assert.Equal(["K48", "K47", "K46"], pattern.Waiting.Select(w => w.Code));

        // The same number of faults, all on one piece.
        Assert.Empty(FaultPatterns.Find(good.Concat(Enumerable.Range(41, 8).Select(i => Cable(i, "C", "X2", 2011, i == 41 ? 5 : 0)))));
        // They have simply been in service, or are long, much more than the others.
        Assert.Empty(FaultPatterns.Find(good.Concat(Enumerable.Range(41, 8).Select(i => Cable(i, "C", "X2", 2011, i < 46 ? 1 : 0, 200)))));
        Assert.Equal(0.5, FaultPatterns.Tail(1, 1, 0.5), 9);
        Assert.Equal(11 / 16.0, FaultPatterns.Tail(4, 2, 0.5), 9);
    }

    [Fact]
    public void Faults_that_fall_by_chance_rarely_look_like_a_series()
    {
        var random = new Random(7);
        var alarms = Enumerable.Range(0, 400).Count(_ => FaultPatterns.Find([.. Enumerable.Range(0, 60).Select(i =>
            Cable(i, "ABCD"[random.Next(4)].ToString(), "XYZ"[random.Next(3)].ToString(), 1990 + random.Next(30), random.NextDouble() < 0.2 ? 1 : 0, 3 + random.NextDouble() * 4))]).Count > 0);
        Assert.InRange(alarms, 0, 20); // at most five in a hundred, as the page says
    }

    [Fact]
    public void A_meter_belongs_where_it_loses_supply()
    {
        var moments = MeterPlaces.Moments([("Z14", Start), ("Z15", Start.AddMinutes(1)), ("Z14", Start.AddDays(3)), ("Z11", Start.AddDays(9)), ("Z14", Start.AddDays(20)), ("Z15", Start.AddDays(20))]);
        Assert.Equal(4, moments.Count);
        DateTime[] with14 = [Start.AddMinutes(1), Start.AddDays(3).AddMinutes(2), Start.AddDays(20)];
        var found = MeterPlaces.Judge("1", "Z11", "", with14, moments)!;
        Assert.Equal(("Z14", 3, 1, 3), (Assert.Single(found.Places), found.Agree, found.Silent, found.Strange));
        // Two stations that have always gone together cannot be told apart.
        Assert.Equal(["Z14", "Z15"], MeterPlaces.Judge("1", "Z11", "", [with14[0], with14[2]], [moments[0], moments[2], moments[3]])!.Places);
        // On its own station, too few reports, and one report by chance.
        Assert.Null(MeterPlaces.Judge("1", "Z14", "", with14, moments));
        Assert.Null(MeterPlaces.Judge("1", "Z11", "", [with14[0]], moments));
        Assert.Null(MeterPlaces.Judge("1", "Z14", "", [.. with14, Start.AddDays(9)], moments));
    }

    [Fact]
    public void Estimates_that_have_been_too_short_are_corrected_and_good_ones_are_left_alone()
    {
        // Outages get longer and longer, so every estimate from the past was too short.
        IReadOnlyList<PastOutage> Past(Func<int, double> minutes) => [.. Enumerable.Range(0, 60).Select(i => new PastOutage(OutageOrigin.Trip, OutageCause.Unknown, TimeSpan.FromMinutes(minutes(i)), null) { StartedAt = Start.AddDays(i - 90) })];
        var outage = new OutageRow { Origin = OutageOrigin.Trip, StartedAt = Start };
        var growing = Past(i => 30 * Math.Pow(1.06, i));
        var check = EstimateCheck.Of(growing)!;
        Assert.True(check is { Corrects: true, Middle: > 1.5 });
        var (plain, corrected) = (RestorationEstimate.Create(outage, null, growing, Start)!, RestorationEstimate.Create(outage, null, growing, Start, check)!);
        Assert.True(corrected.Expected > plain.Expected && corrected.Early < corrected.Expected && corrected.Expected < corrected.Late);

        var steady = Past(i => 60 + i * 37 % 60);
        var fine = EstimateCheck.Of(steady)!;
        Assert.False(fine.Corrects);
        Assert.InRange(fine.Inside, fine.Cases * 0.35, fine.Cases * 0.65);
        Assert.Equal(RestorationEstimate.Create(outage, null, steady, Start)!.Expected, RestorationEstimate.Create(outage, null, steady, Start, fine)!.Expected);
        Assert.Null(EstimateCheck.Of([.. steady.Take(9)]));

        Assert.Equal(TimeSpan.FromMinutes(40), WrittenEstimates.Of(Enumerable.Range(0, 9).Select(i => (Start, Start.AddMinutes(i * 10))))!.Late);
        Assert.Null(WrittenEstimates.Of([(Start, Start)]));
    }

    [Theory]
    [InlineData("nema struje od jutros, cela ulica", "sr"), InlineData("There is no power in our street since 8", "en"), InlineData("No hay luz desde las ocho", "es"), InlineData("Il n'y a pas de courant dans la rue", "fr")]
    [InlineData("Wir haben kein Strom seit heute", "de"), InlineData("Estamos sem luz desde ontem na minha rua", "pt"), InlineData("Нет света с утра, вся улица", "ru"), InlineData("Немамо струје, нестала је јутрос", "sr")]
    [InlineData("我们家没有电", "zh"), InlineData("لا توجد كهرباء", "ar"), InlineData("Z14", null), InlineData("", null)]
    public void The_language_of_a_call_is_recognised(string text, string? code) => Assert.Equal(code, SpokenLanguage.Guess(text));

    [Fact]
    public void A_customer_is_told_what_is_known_and_nothing_about_the_network()
    {
        CallReply Reply(CallKind kind = CallKind.NoSupply, DateTime? since = null, bool live = false, DateTime? said = null, OrderStatus? crew = null, bool medical = false) => new(kind, Start, since, live, false, said, null, crew, medical);
        var known = Reply(since: Start.AddHours(-1), said: Start.AddHours(2), crew: OrderStatus.Working, medical: true).Text("sr");
        Assert.Contains("09:00", known);
        Assert.Contains("12:00", known);
        Assert.Contains("Ekipa već radi", known);
        Assert.Contains("medicinskog", known);
        // A time that has passed is no promise any more.
        Assert.Contains("Još ne znamo", Reply(since: Start.AddHours(-3), said: Start.AddHours(-1)).Text("sr"));
        Assert.Contains("osigurače", Reply(live: true).Text("sr"));
        Assert.Contains("ne dirajte", Reply(CallKind.Danger).Text("sr"));
    }

    [Fact]
    public void The_weakest_skill_gets_its_own_exercise_at_a_new_place()
    {
        static TrainingGrade Grade(int bans, int restore) => new(0, [new("", bans, 10, "") { Skill = TrainingSkill.Bans }, new("", restore, 50, "") { Skill = TrainingSkill.Restore }], null);
        Assert.Equal((TrainingSkill.Bans, 0.3, 2), Assert.Single(TrainingNeeds.Find([Grade(2, 45), Grade(4, 50)])) is var n ? (n.Skill, Math.Round(n.Share, 2), n.Runs) : default);
        Assert.Empty(TrainingNeeds.Find([Grade(0, 0)]));

        var model = SampleGrid.Create();
        var day = new DateOnly(2026, 12, 15);
        HashSet<string> had = [];
        foreach (var skill in Enum.GetValues<TrainingSkill>())
        {
            var made = TrainingProposals.Aimed(model, day, skill, had)!;
            Assert.Empty(made.Problems(model));
            Assert.Contains(made.Events, e => e.Kind == TrainingEventKind.Fault);
        }
        var first = TrainingProposals.Aimed(model, day, TrainingSkill.Bans, had)!.Events[0].Element;
        Assert.NotEqual(first, TrainingProposals.Aimed(model, day, TrainingSkill.Bans, new HashSet<string> { first })!.Events[0].Element);
    }
}

/// <summary>The same with the records of the running application.</summary>
public sealed class PatternDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    [Fact]
    public async Task A_common_cause_and_a_misplaced_meter_are_proposed_and_an_order_is_opened()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (scope, now, model) = (engine.Scope, engine.Snapshot.Time, engine.Model);
        await using (var db = Db(app))
        {
            var today = DateOnly.FromDateTime(now);
            for (var i = 0; i < 26; i++)
            {
                var bad = i >= 18;
                var asset = new AssetRow { Scope = scope, Code = $"T{i:00}", Kind = AssetKind.Protection, Status = AssetStatus.InService, Name = "Relej", Manufacturer = bad ? "Loša" : $"M{i % 3}", InstalledOn = today.AddYears(bad ? -12 : -7 - i) };
                if (bad && i < 24) asset.Records.Add(new() { Date = today.AddDays(-40 - i), Kind = AssetRecordKind.Repair, Text = "zamena", User = "ana" });
                db.Assets.Add(asset);
            }
            for (var d = 0; d < 3; d++)
            {
                var at = now.AddDays(-20 + d * 5);
                db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Trip, Device = "Z1", Feeder = "Z1", StartedAt = at, EndedAt = at.AddHours(1), Stations = [new() { Station = d == 2 ? "Z11" : "Z14", Customers = 45, From = at, To = at.AddHours(1) }] });
                // The meter 700 is listed under Z11, but goes off with Z14; the meter 701 is where it should be.
                if (d < 2) db.MeterEvents.Add(new() { Number = "700", Station = "Z11", Signal = MeterSignal.PowerOff, At = at.AddMinutes(1), ReceivedAt = DateTime.UtcNow });
                else db.MeterEvents.Add(new() { Number = "701", Station = "Z11", Signal = MeterSignal.PowerOff, At = at.AddMinutes(1), ReceivedAt = DateTime.UtcNow });
            }
            db.MeteringPoints.AddRange(new MeteringPointRow { Number = "700", Station = "Z11", LowFeeder = "NN2" }, new MeteringPointRow { Number = "701", Station = "Z11" });
            await db.SaveChangesAsync();
        }
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        T Make<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var orders = Make<WorkOrders>();
        var desk = Make<ProposalDesk>(orders, Make<OutageDesk>(), Make<AssetDesk>(orders), Make<RiskDesk>(), Make<MeterCheckDesk>(orders), Make<PhaseBalanceDesk>(orders));
        var view = (await desk.ViewAsync())!;
        Assert.Empty(view.Unread);
        var pattern = Assert.Single(view.Items, p => p.Kind == "pattern");
        Assert.Contains("Loša", pattern.Title);
        var place = Assert.Single(view.Items, p => p.Kind == "place");
        Assert.Contains("Z14", place.Title);
        Assert.Equal("700", Assert.Single(Assert.Single((await desk.MisplacedAsync())!.Groups).Meters).Number);

        Assert.True((await desk.AcceptAsync(pattern.Key)) is { Ok: true });
        Assert.True((await desk.AcceptAsync(place.Key)) is { Ok: true });
        await using var after = Db(app);
        Assert.Contains(await after.Orders.ToListAsync(), o => o.Element == "Z14" && o.Description.Contains("700"));
        Assert.Contains(await after.Orders.ToListAsync(), o => o.Description.Contains("T24") && !o.Description.Contains("T23"));
        Assert.False((await desk.AcceptAsync(place.Key)).Ok);
    }

    [Fact]
    public async Task A_customer_with_a_known_outage_hears_about_it_and_not_about_fuses()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var began = engine.Snapshot.Time.AddMinutes(-40);
        await using (var db = Db(app))
        {
            var outage = new OutageRow { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Device = "Z14", Feeder = "Z1", StartedAt = began, EstimatedAt = engine.Snapshot.Time.AddHours(2), Stations = [new() { Station = "Z14", Customers = 45, From = began }] };
            db.Outages.Add(outage);
            await db.SaveChangesAsync();
            db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.EnRoute, Title = "Popravka", OutageId = outage.Id, CreatedAt = began, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var desk = ActivatorUtilities.CreateInstance<OutageDesk>(app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var known = (await desk.ReceiveAsync(new() { Kind = CallKind.NoSupply, Station = "Z14", Note = "No hay luz desde las ocho, mi madre usa un respirador" })).Reply!;
        Assert.Equal((began, OrderStatus.EnRoute, true, "es"), (known.Since, known.Crew, known.Medical, known.Language));
        Assert.Contains("La cuadrilla está en camino", known.Text("es"));
        Assert.DoesNotContain("fusibles", known.Text("es"));
        var other = (await desk.ReceiveAsync(new() { Kind = CallKind.NoSupply, Station = "Z21" })).Reply!;
        Assert.Null(other.Since);
        Assert.Contains("osigurače", other.Text("sr"));
    }

    [Fact]
    public async Task An_exercise_is_made_for_the_person_who_needs_it_and_stays_off_the_common_list()
    {
        var app = Start();
        TrainingDesk Desk(AccessGuard guard) => ActivatorUtilities.CreateInstance<TrainingDesk>(app.Services, guard);
        var (chief, ana, eva) = (Desk(await WebTests.SignInAsync(app, "sef", Roles.Administrator)), Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher)), Desk(await WebTests.SignInAsync(app, "eva", Roles.Dispatcher)));
        var model = Get<GridHost>(app).Current.Model;
        await using (var db = Db(app))
        {
            // Two faults repaired without a single ban, everything else in order.
            var at = new DateTime(2026, 12, 1, 10, 0, 0);
            var course = new TrainingCourse(0, 0, TimeSpan.Zero, []);
            var record = new TrainingRecord(at, at.AddHours(2), at.AddHours(2), 1, [new(new(1, TrainingEventKind.Fault, "Z12-Z13"), at, true, null)],
                [new(1, 0, at, 100, at.AddMinutes(1), TimeSpan.FromMinutes(30), false)], [], [], [], course, course);
            var scenario = new TrainingScenario("Proba", "", at, 60, 100, true, [new(1, TrainingEventKind.Fault, "Z12-Z13")]);
            for (var i = 0; i < 2; i++)
                db.TrainingRuns.Add(new() { ScenarioId = 1, Name = "Proba", ScenarioJson = System.Text.Json.JsonSerializer.Serialize(scenario), Network = model.Name, Trainee = "ana", TraineeName = "Ana", Status = TrainingRunStatus.Finished,
                    CreatedAt = DateTime.UtcNow, StartedAt = DateTime.UtcNow, EndedAt = DateTime.UtcNow, RecordJson = System.Text.Json.JsonSerializer.Serialize(record) });
            await db.SaveChangesAsync();
        }
        var need = Assert.Single(await chief.NeedsAsync());
        Assert.Equal(("ana", TrainingSkill.Bans, false), (need.Trainee, need.Weakest[0].Skill, need.Waiting));
        Assert.Empty(await eva.NeedsAsync());
        Assert.False((await eva.MakeForAsync("ana")).Ok);

        var made = await ana.MakeForAsync("ana");
        Assert.True(made.Ok, made.Message);
        Assert.Empty(await ana.OffersAsync());
        Assert.Contains(await ana.RunsAsync(), r => r.Status == TrainingRunStatus.Assigned && r.Name.Contains("zabrane"));
        Assert.False((await chief.MakeForAsync("ana")).Ok); // one is already waiting
    }
}
