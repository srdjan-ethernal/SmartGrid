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

/// <summary>Returning the supply without a repair, and outages that only the meters saw.</summary>
public sealed class AnswerTests
{
    private static readonly DateTime Day = new(2026, 12, 16, 10, 0, 0);

    private static PastTrip Trip(string device, double day, double minutes = 10, bool repaired = false, int refused = 0) => new(device, Day.AddDays(day), Day.AddDays(day).AddMinutes(minutes), repaired, refused);

    [Fact]
    public void A_return_stayed_when_the_breaker_did_not_trip_again_soon()
    {
        // Six tries; the one on day 3 was followed by another trip after twenty minutes.
        List<PastTrip> trips = [.. Enumerable.Range(0, 5).Select(d => Trip("Z1", d)), Trip("Z1", 3 + 30 / 1440.0)];
        var odds = ReturnTries.Of(trips, "z1")!;
        Assert.Equal((6, 5, 0, true), (odds.Tries, odds.Stayed, odds.Others, odds.Own));
        // After a repair it was not a try, and a command that brought nothing back is one more that failed.
        odds = ReturnTries.Of([.. trips, Trip("Z1", 9, repaired: true), Trip("Z1", 12, repaired: true, refused: 2)], "Z1")!;
        Assert.Equal((8, 5), (odds.Tries, odds.Stayed));
        // One that still lasts has not been returned yet.
        Assert.Equal(6, ReturnTries.Of([.. trips, new("Z1", Day.AddDays(20), null, false)], "Z1")!.Tries);
    }

    [Fact]
    public void Too_few_returns_say_nothing_and_the_others_speak_for_a_new_feeder()
    {
        Assert.Null(ReturnTries.Of([.. Enumerable.Range(0, 4).Select(d => Trip("Z1", d)), .. Enumerable.Range(0, 14).Select(d => Trip("I1", d))], "Z1"));
        var odds = ReturnTries.Of([Trip("Z1", 1), .. Enumerable.Range(0, 20).Select(d => Trip("I1", d)), .. Enumerable.Range(0, 20).Select(d => Trip("I1", d + 0.02))], "Z1")!;
        Assert.False(odds.Own);
        Assert.Equal((40, 20, 0.5), (odds.Others, odds.OthersStayed, odds.Share));
    }

    private static MeterLoss Loss(int meter, string feeder = "NN1", double minute = 0, double length = 40, string station = "Z14") =>
        new($"M{meter}", station, feeder, Day.AddMinutes(minute), length < 0 ? null : Day.AddMinutes(minute + length));
    private static readonly Dictionary<(string, string), int> Meters = new() { [("Z14", "NN1")] = 8, [("Z14", "NN2")] = 12 };

    [Fact]
    public void Neighbours_that_lose_supply_together_are_an_outage()
    {
        var u = Assert.Single(UnseenOutages.Find(Enumerable.Range(0, 5).Select(i => Loss(i, minute: i * 0.2)), Meters, []));
        Assert.Equal(("Z14", "NN1", 5, 8), (u.Station, u.LowFeeder, u.Meters, u.Known));
        Assert.InRange(u.To - u.From, TimeSpan.FromMinutes(39), TimeSpan.FromMinutes(41));
        // On two feeders it is the station, and there five of twenty are too few.
        Assert.Empty(UnseenOutages.Find(Enumerable.Range(0, 5).Select(i => Loss(i, i < 3 ? "NN1" : "NN2")), Meters, []));
        Assert.Equal("", Assert.Single(UnseenOutages.Find(Enumerable.Range(0, 9).Select(i => Loss(i, i < 3 ? "NN1" : "NN2")), Meters, [])).LowFeeder);
        // Two neighbours, hours apart, short, or not back yet.
        Assert.Empty(UnseenOutages.Find(Enumerable.Range(0, 2).Select(i => Loss(i)), Meters, []));
        Assert.Empty(UnseenOutages.Find(Enumerable.Range(0, 5).Select(i => Loss(i, minute: i * 60)), Meters, []));
        Assert.Empty(UnseenOutages.Find(Enumerable.Range(0, 5).Select(i => Loss(i, length: 2)), Meters, []));
        Assert.Empty(UnseenOutages.Find(Enumerable.Range(0, 5).Select(i => Loss(i, length: -1)), Meters, []));
    }

    [Fact]
    public void A_customer_reads_dates_the_way_of_his_language()
    {
        var past = new CustomerPast(new(2026, 4, 3), new(2026, 12, 31), "", "Z14", [], 0, 0, [], [], null);
        Assert.Contains("03.04.2026", past.Text("de"));
        Assert.Contains("4/3/2026", past.Text("en"));
        Assert.Contains("03.04.2026. do 31.12.2026.", past.Text("sr"));
        Assert.Contains("03/04/2026", past.Text("fr"));
    }

    [Fact]
    public void What_is_written_down_is_not_told_again()
    {
        var losses = Enumerable.Range(0, 5).Select(i => Loss(i)).ToList();
        Assert.Empty(UnseenOutages.Find(losses, Meters, [new("Z14", "", Day.AddMinutes(-5), Day.AddMinutes(30))]));
        Assert.Empty(UnseenOutages.Find(losses, Meters, [new("Z14", "NN1", Day, Day.AddMinutes(40))]));
        Assert.Single(UnseenOutages.Find(losses, Meters, [new("Z14", "NN2", Day, Day.AddMinutes(40)), new("Z15", "", Day, Day.AddMinutes(40)), new("Z14", "", Day.AddHours(-5), Day.AddHours(-4))]));
    }
}

public sealed class AnswerDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private sealed record Desks(ProposalDesk Proposals, WorkOrders Orders, OutageDesk Outages, NearbyDesk Near, CustomerHistoryDesk History);

    private static async Task<Desks> SignedAsync(WebApplicationFactory<Program> app)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        T New<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var (orders, outages) = (New<WorkOrders>(), New<OutageDesk>());
        var assets = New<AssetDesk>(orders);
        return new(New<ProposalDesk>(orders, outages, assets, New<RiskDesk>(), New<MeterCheckDesk>(orders), New<PhaseBalanceDesk>(orders)), orders, outages, New<NearbyDesk>(orders, assets), New<CustomerHistoryDesk>());
    }

    private static OutageRow Trip(GridEngine engine, DateTime from, DateTime? to, string device = "I1", string station = "Z14") => new()
    {
        Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = device, Feeder = device, StartedAt = from, EndedAt = to,
        Stations = [new() { Station = station, Name = station, Customers = 50, From = from, To = to }],
    };

    [Fact]
    public async Task The_past_returns_are_told_and_danger_outweighs_them()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var running = Trip(engine, now.AddMinutes(-10), null);
        await using var db = Db(app);
        for (var i = 1; i <= 6; i++) db.Outages.Add(Trip(engine, now.AddDays(-20 * i), now.AddDays(-20 * i).AddMinutes(12)));
        var found = Trip(engine, now.AddDays(-15), now.AddDays(-15).AddMinutes(40));
        found.Section = "Z14-Z15";
        var unseen = Trip(engine, now.AddDays(-14), now.AddDays(-14).AddMinutes(40));
        unseen.Note = "Praćenje je prestalo zbog promene mreže, pa stvarni kraj nije zabeležen.";
        db.Outages.AddRange(running, found, unseen);
        await db.SaveChangesAsync();
        var advice = (await ReturnAdvice.FindAsync(db, engine, running))!;
        Assert.Equal((6, 6, false, 1), (advice.Odds.Tries, advice.Odds.Stayed, advice.Against, advice.Lately));
        // The breaker was closed once in the past and nobody got the supply.
        db.Commands.Add(new() { Mode = OperatingMode.Simulation, CommandId = 7, Switch = "I1", Close = true, User = "ana", Time = now.AddDays(-20).AddMinutes(4), RecordedAt = now, EndedAt = now.AddDays(-20).AddMinutes(4) });
        db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = now, ReceivedBy = "ana", Kind = CallKind.Danger, Station = "Z14", Note = "žica na zemlji" });
        await db.SaveChangesAsync();
        advice = (await ReturnAdvice.FindAsync(db, engine, running))!;
        Assert.Equal((7, 6, true), (advice.Odds.Tries, advice.Odds.Stayed, advice.Against));
        Assert.Contains("Z14", advice.Verdict);
        running.Section = "Z14-Z15";
        Assert.Null(await ReturnAdvice.FindAsync(db, engine, running));
    }

    private static async Task MetersAsync(WebApplicationFactory<Program> app, DateTime at, int count, string station = "Z14")
    {
        await using var db = Db(app);
        for (var i = 0; i < count; i++)
        {
            db.MeteringPoints.Add(new() { Number = $"MP-55{i}", Station = station, LowFeeder = "NN1" });
            if (i == count - 1) continue;
            db.MeterEvents.Add(new() { Number = $"MP-55{i}", Station = station, Signal = MeterSignal.PowerOff, At = at.AddSeconds(i), ReceivedAt = DateTime.UtcNow });
            db.MeterEvents.Add(new() { Number = $"MP-55{i}", Station = station, Signal = MeterSignal.PowerOn, At = at.AddMinutes(50).AddSeconds(i), ReceivedAt = DateTime.UtcNow });
        }
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task An_outage_that_only_the_meters_saw_is_written_down_after_a_yes()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var at = engine.Snapshot.Time.AddDays(-2);
        await MetersAsync(app, at, 5);
        var desks = await SignedAsync(app);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("unseen"));
        Assert.Contains("4 od 5", p.Why[0]);
        var done = await desks.Proposals.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        await using (var db = Db(app))
        {
            var o = await db.Outages.Include(x => x.Stations).SingleAsync();
            Assert.Equal((OutageOrigin.Reported, "Z14", "NN1", 4), (o.Origin, o.Device, o.LowFeeder, o.Customers));
            Assert.Equal(50, (o.EndedAt!.Value - o.StartedAt).TotalMinutes, 1.0);
        }
        await desks.Proposals.ViewAsync(again: true);
        Assert.Empty(await desks.Proposals.OfKindAsync("unseen"));
        // The same one from another open page.
        Assert.False((await desks.Outages.RecordPastAsync((UnseenOutage)p.Payload!)).Ok);
    }

    [Fact]
    public async Task A_complaint_is_answered_from_the_records_in_the_language_of_the_customer()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await MetersAsync(app, now.AddDays(-2), 5);
        await using (var db = Db(app))
        {
            var planned = Trip(engine, now.AddDays(-40), now.AddDays(-40).AddHours(3), "Z1");
            (planned.Origin, planned.Cause) = (OutageOrigin.Switching, OutageCause.Planned);
            var weather = Trip(engine, now.AddDays(-20), now.AddDays(-20).AddHours(1));
            weather.Cause = OutageCause.Weather;
            var part = Trip(engine, now.AddDays(-10), now.AddDays(-10).AddHours(1), "Z14");
            (part.Origin, part.LowFeeder) = (OutageOrigin.Reported, "NN2");
            var unknown = Trip(engine, now.AddDays(-9), now.AddDays(-9).AddHours(1), "Z14");
            unknown.Origin = OutageOrigin.Reported;
            db.Outages.AddRange(planned, weather, part, unknown, Trip(engine, now.AddDays(-5), now.AddDays(-5).AddMinutes(1)), Trip(engine, now.AddDays(-700), now.AddDays(-700).AddHours(9)), Trip(engine, now.AddDays(-3), now.AddDays(-3).AddHours(9), station: "Z15"));
            db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = "x", Element = "Z14-Z15", CreatedAt = now.AddDays(-20), FinishedAt = now.AddDays(-19), CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var desk = (await SignedAsync(app)).History;
        var (past, problem) = await desk.FindAsync("MP-551", "", 12);
        Assert.Equal("", problem);
        Assert.Equal((2, 1, 1, 1, 1), (past!.Losses.Count, past.Short, past.Unsure, past.MeterOnly.Count, past.Works.Count));
        var text = past.Text("sr");
        Assert.Contains("Broj prekida dužih od tri minuta: 2. Zajedno su trajali 4 h 00 min.", text);
        Assert.Contains("planiranih radova: 1", text);
        Assert.DoesNotContain("Z14", text);
        Assert.DoesNotContain("MP-551", text);
        Assert.True((await desk.KeepAsync(past, "sr", text + " Pozdrav.")).Ok);
        await using var after = Db(app);
        var kept = await after.Proposals.SingleAsync(x => x.Kind == "reply");
        Assert.Equal(ProposalDecision.Rejected, kept.Decision);
        Assert.DoesNotContain("MP-551", kept.Title + kept.Key + kept.Why + kept.Facts);
        // Without the number only the station counts, and a customer nobody knows gets no answer.
        Assert.Equal(2, (await desk.FindAsync("", "Z14", 12)).Past!.Unsure);
        Assert.Null((await desk.FindAsync("999", "", 12)).Past);
        Assert.Empty((await desk.FindAsync("", "Z16", 12)).Past!.Losses);
    }

    [Fact]
    public async Task Small_work_close_by_is_given_to_the_same_crew()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var desks = await SignedAsync(app);
        async Task<int> NewAsync(string title, string element, bool isolate = false) => (await desks.Orders.CreateAsync(new() { Kind = OrderKind.Inspection, Title = title, Element = element, NeedsIsolation = isolate })).Id;
        var main = await NewAsync("Glavni posao", "Z14");
        var near = await NewAsync("Pogledaj vrata", "Z14");
        await NewAsync("Traži isključenje", "Z14", isolate: true);
        int crew;
        await using (var db = Db(app))
        {
            var row = new CrewRow { Name = "Ekipa 1", Active = true };
            db.Crews.Add(row);
            await db.SaveChangesAsync();
            crew = row.Id;
        }
        Assert.Empty(await desks.Near.OfAsync((await desks.Orders.FindAsync(main))!));
        Assert.True((await desks.Orders.AssignAsync(main, crew)).Ok);
        var found = await desks.Near.OfAsync((await desks.Orders.FindAsync(main))!);
        Assert.Equal(near, Assert.Single(found, j => j.Order > 0).Order);
        var second = await NewAsync("Očisti natpis", "Z14");
        Assert.True((await desks.Near.AnswerAsync(main, $"o{second}", take: false)).Ok);
        Assert.DoesNotContain(await desks.Near.OfAsync((await desks.Orders.FindAsync(main))!), j => j.Order == second);
        var done = await desks.Near.AnswerAsync(main, $"o{near}", take: true);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(crew, (await desks.Orders.FindAsync(near))!.CrewId);
        Assert.False((await desks.Near.AnswerAsync(main, $"o{near}", take: true)).Ok);
    }

    [Fact]
    public async Task A_ban_whose_order_is_closed_is_told_after_three_days()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var desks = await SignedAsync(app);
        var order = (await desks.Orders.CreateAsync(new() { Kind = OrderKind.Repair, Title = "Zamena", Element = "Z14-Z15" })).Id;
        var sw = engine.Model.Switches.First(s => s is { IsOperable: true } && GridElement.Find(engine.Model, "Z14-Z15")!.Boundary(engine.Model).Contains(s.Index));
        var far = engine.Model.Switches.Last(s => s is { IsOperable: true } && s.Id.StartsWith("I2", StringComparison.Ordinal));
        Assert.True(engine.SetTag(sw.Index, $"radovi, nalog {order}", "ana").Ok);
        Assert.True(engine.SetTag(far.Index, "ne diraj", "ana").Ok);
        await using (var db = Db(app))
        {
            foreach (var (s, text) in new[] { (sw, $"radovi, nalog {order}"), (far, "ne diraj") })
                db.Events.Add(new() { Time = engine.Snapshot.Time, RecordedAt = DateTime.UtcNow, Source = "ana", Text = $"Zabrana manipulacije na {s.Id}: {text}", Severity = Severity.Info, Mode = OperatingMode.Simulation });
            await db.SaveChangesAsync();
            Assert.Empty(await OldBans.FindAsync(db, engine, OperatingMode.Simulation));
        }
        for (var i = 0; i < 4; i++) engine.Advance(TimeSpan.FromHours(20));
        // While the order is open, the ban has its reason.
        await using (var db = Db(app)) Assert.Equal(far.Id, Assert.Single(await OldBans.FindAsync(db, engine, OperatingMode.Simulation)).Switch);
        Assert.True((await desks.Orders.CancelAsync(order, "nije potrebno")).Ok);
        await using (var db = Db(app))
        {
            var found = await OldBans.FindAsync(db, engine, OperatingMode.Simulation);
            Assert.Equal(new[] { far.Id, sw.Id }.Order(), found.Select(b => b.Switch).Order());
        }
        var p = (await desks.Proposals.ViewAsync(again: true))!.Items.First(x => x.Kind == "ban");
        Assert.True((await desks.Proposals.AcceptAsync(p.Key)).Ok);
        // Nothing is lifted by itself.
        Assert.NotNull(engine.Snapshot.Tags[sw.Index]);
        Assert.NotNull(engine.Snapshot.Tags[far.Index]);
    }
}
