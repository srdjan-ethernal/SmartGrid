using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public sealed class CareTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0);

    [Fact]
    public void Hours_of_a_crew_are_counted_once_and_only_in_the_last_day()
    {
        Assert.Equal(0, CrewHours.Of([], Now));
        // Two orders at once are one crew, and a break is not work.
        Assert.Equal(6, CrewHours.Of([(Now.AddHours(-10), Now.AddHours(-6)), (Now.AddHours(-8), Now.AddHours(-5)), (Now.AddHours(-1), null)], Now), 6);
        // Only the part inside the last day.
        Assert.Equal(2, CrewHours.Of([(Now.AddHours(-28), Now.AddHours(-22))], Now), 6);
        // Nobody works for thirty hours: the order was not closed.
        Assert.Equal(0, CrewHours.Of([(Now.AddHours(-30), null), (Now.AddHours(-50), Now.AddHours(-3))], Now));
    }

    [Theory]
    [InlineData("Kvar kod potrošača, pregorela sklopka", FaultSide.Customer)]
    [InlineData("Neispravna kućna instalacija", FaultSide.Customer)]
    [InlineData("Fault in the house wiring", FaultSide.Customer)]
    [InlineData("Popravljena spojnica na kablu", FaultSide.Network)]
    [InlineData("Zamenjen osigurač u trafostanici", FaultSide.Network)]
    [InlineData("Nije kvar na kablu", FaultSide.Unsure)]
    [InlineData("Napajanje je vraćeno", FaultSide.Unsure)]
    [InlineData("Izvođač je bio u stubištu", FaultSide.Unsure)]
    [InlineData("", FaultSide.Unsure)]
    public void The_side_of_a_fault_is_read_from_what_is_written(string text, FaultSide side) => Assert.Equal(side, FaultSides.Of(text));

    [Fact]
    public void Signs_of_now_outweigh_the_past()
    {
        static FaultSide Of(bool? dark, int neighbours, int meters, int alike, int home) => new SideFacts(dark, neighbours, meters, alike, home).Side;
        Assert.Equal(FaultSide.Network, Of(true, 0, 0, 10, 10));
        Assert.Equal(FaultSide.Network, Of(false, 1, 0, 10, 10));
        Assert.Equal(FaultSide.Network, Of(null, 0, 2, 0, 0));
        Assert.Equal(FaultSide.Customer, Of(false, 0, 1, 10, 0));
        Assert.Equal(FaultSide.Customer, Of(null, 0, 0, 10, 7));
        Assert.Equal(FaultSide.Network, Of(null, 0, 0, 10, 3));
        Assert.Equal(FaultSide.Unsure, Of(null, 0, 0, 10, 5));
        Assert.Equal(FaultSide.Unsure, Of(null, 0, 0, 4, 4));
    }

    [Fact]
    public void A_tired_crew_gets_only_what_fits_or_what_a_person_gives_it()
    {
        static DayPlan Plan(int rank, int? wanted, params DayCrew[] crews) => DayPlan.Create([new(1, rank, null, TimeSpan.FromHours(2), Crew: wanted)], crews, Now.AddHours(8), (_, _) => 0, 30);
        DayCrew tired = new(1, Now, null) { Until = Now.AddHours(1) }, later = new(2, Now.AddHours(3), null);
        Assert.Equal(2, Plan(1, null, tired, later).Routes.Single(r => r.Stops.Count > 0).Crew.Id);
        Assert.Equal(2, Plan(3, null, tired, later).Routes.Single(r => r.Stops.Count > 0).Crew.Id);
        Assert.Single(Plan(1, null, tired).Left);
        Assert.Empty(Plan(3, null, tired).Left);
        Assert.Empty(Plan(1, 1, tired).Left);
    }

    [Fact]
    public void A_customer_who_calls_three_times_is_one()
    {
        static CallRow Call(int id, string phone, string point = "") => new() { Id = id, Station = "Z14", Phone = phone, MeteringPoint = point };
        Assert.Equal(4, new[] { Call(1, "064 123 4567"), Call(2, "+381641234567"), Call(3, "", "MP-1"), Call(4, "", "mp-1"), Call(5, ""), Call(6, "") }.OnePerCustomer().Count());
    }

    private static IEnumerable<MeterLoss> Losses(int count, double off, double on, int first = 0) =>
        Enumerable.Range(first, count).Select(i => new MeterLoss($"M{i}", "Z14", "NN1", Now.AddMinutes(off).AddSeconds(i), Now.AddMinutes(on).AddSeconds(i)));

    [Fact]
    public void The_meters_correct_a_time_only_when_they_agree_and_differ_enough()
    {
        static ClockFix? Of(IEnumerable<MeterLoss> losses) => OutageClock.Of(7, "Z14", Now, Now.AddHours(1), losses);
        var fix = Of(Losses(5, -25, 50))!;
        Assert.Equal((7, 5, 15), (fix.Outage, fix.Meters, (int)Math.Round(fix.Change.TotalMinutes)));
        Assert.Null(Of(Losses(5, -5, 55)));
        Assert.Null(Of(Losses(2, -25, 50)));
        Assert.Null(Of(Losses(5, 120, 180)));
        // The one that most of them share is meant.
        Assert.Equal(6, Of([.. Losses(3, -25, -10), .. Losses(6, 20, 50, 10)])!.Meters);
        // Returns spread over hours are several repairs.
        Assert.Null(Of([.. Losses(2, -25, 20), .. Losses(2, -25, 90, 5), .. Losses(2, -25, 300, 9)]));
    }

    [Fact]
    public void A_use_that_grew_with_the_station_or_by_little_is_no_new_device()
    {
        Assert.True(MeterGrowth.Is(8, 30, 3.5));
        Assert.True(MeterGrowth.Is(0.2, 20, 1));
        Assert.False(MeterGrowth.Is(8, 30, 1.5));
        Assert.False(MeterGrowth.Is(3, 12, 4));
    }
}

public sealed class CareDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private sealed record Desks(ProposalDesk Proposals, WorkOrders Orders, OutageDesk Outages, MeterCheckDesk Meters);

    private static async Task<Desks> SignedAsync(WebApplicationFactory<Program> app, string role = Roles.Dispatcher)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "ana", role));
        T New<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var (orders, outages) = (New<WorkOrders>(), New<OutageDesk>());
        var meters = ActivatorUtilities.CreateInstance<MeterCheckDesk>(services, guard, orders, Get<MeterCheckCache>(app));
        return new(New<ProposalDesk>(orders, outages, New<AssetDesk>(orders), New<RiskDesk>(), meters, New<PhaseBalanceDesk>(orders), New<Connections>()), orders, outages, meters);
    }

    [Fact]
    public async Task A_crew_at_work_for_too_long_is_to_be_replaced()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using var db = Db(app);
        CrewRow tired = new() { Name = "Sever" }, near = new() { Name = "Jug" }, fresh = new() { Name = "Centar" };
        db.Crews.AddRange(tired, near, fresh);
        await db.SaveChangesAsync();
        OrderRow Order(CrewRow crew, double from, double? to) => new()
        {
            Scope = engine.Scope, Title = "Kvar", Element = "Z14", CreatedBy = "ana", CreatedAt = now.AddHours(from), CrewId = crew.Id, StartedAt = now.AddHours(from), FinishedAt = to is { } t ? now.AddHours(t) : null,
            Status = to is null ? OrderStatus.Working : OrderStatus.Done,
        };
        var last = Order(tired, -4, null);
        db.Orders.AddRange(Order(tired, -14, -5), last, Order(near, -12, -1.5), Order(fresh, -6, null));
        await db.SaveChangesAsync();
        var desks = await SignedAsync(app);
        var loads = await desks.Orders.TiredAsync();
        Assert.Equal(["Sever", "Jug"], loads.Select(l => l.Crew.Name));
        Assert.Equal((13, last.Id), (Math.Round(loads[0].Hours), loads[0].Order));
        // The one that is free but tired is not the first to be sent.
        var waiting = Order(fresh, 0, null);
        (waiting.CrewId, waiting.StartedAt, waiting.Status) = (null, null, OrderStatus.Open);
        db.Orders.Add(waiting);
        await db.SaveChangesAsync();
        var advice = (await desks.Orders.AdviceAsync(waiting))!;
        Assert.Equal("Jug", advice.Best!.Crew.Crew.Name);
        Assert.Contains("10.5", advice.Options.Single(o => o.Crew.Crew.Name == "Jug").Note.Replace(',', '.'));
        // The one that is not at work now needs no replacement.
        var p = Assert.Single(await desks.Proposals.OfKindAsync("rest"));
        Assert.Contains("Sever", p.Title);
        Assert.Equal(ProposalLevel.Now, p.Level);
    }

    [Fact]
    public async Task A_single_call_is_told_whether_to_send_a_crew()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using var db = Db(app);
        foreach (var n in new[] { "MP-1", "MP-2", "MP-3" }) db.MeteringPoints.Add(new() { Number = n, Station = "Z14", LowFeeder = "NN1" });
        db.MeterStates.Add(new() { Number = "MP-1", Station = "Z14", Dark = false, Since = now.AddDays(-30) });
        await db.SaveChangesAsync();
        var desks = await SignedAsync(app);
        async Task<CallAnswer> Call(string point, string note = "nema struje") => await desks.Outages.ReceiveAsync(new() { Kind = CallKind.NoSupply, Station = "Z14", MeteringPoint = point, Caller = "Pera", Phone = "06" + point, Note = note });

        var side = (await Call("MP-1")).Side!;
        Assert.Equal((FaultSide.Customer, false), (side.Facts.Side, side.Medical));
        Assert.Single(side.Why);
        // The customer hears the same as the operator.
        var second = await Call("MP-2");
        Assert.Contains("na mreži", second.Reply!.Text("sr"));
        Assert.DoesNotContain("osigurače", second.Text + second.Reply.Text("sr"));
        // A second customer of the same feeder makes it the network, and somebody on a device is never told to wait.
        Assert.Equal((FaultSide.Network, 1), ((await Call("MP-2")).Side!.Facts.Side, (await Call("MP-2")).Side!.Facts.Neighbours));
        await db.Calls.ExecuteDeleteAsync();
        side = (await Call("MP-1", "majka je na aparatu za kiseonik, nema struje")).Side!;
        Assert.True(side.Medical);
        Assert.Contains("odmah", side.Verdict);
        // Nothing is known about this meter and there is no past.
        await db.Calls.ExecuteDeleteAsync();
        Assert.Null((await Call("MP-3")).Side);
        await db.Calls.ExecuteDeleteAsync();
        for (var i = 0; i < 6; i++) db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = now.AddDays(-20 - i), ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = "Z15", ClosedAt = now.AddDays(-19 - i), Resolution = "Kvar kod potrošača" });
        await db.SaveChangesAsync();
        Assert.Equal((FaultSide.Customer, 6, 6), (await Call("MP-3")).Side is { } s ? (s.Facts.Side, s.Facts.Alike, s.Facts.AtCustomer) : default);
    }

    [Fact]
    public async Task An_important_customer_that_suffers_more_than_the_others_is_named()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using var db = Db(app);
        db.KeyCustomers.AddRange(new() { Station = "Z14", Name = "Dom zdravlja", Kind = KeyCustomerKind.Health }, new() { Station = "I14", Name = "Škola", Kind = KeyCustomerKind.School });
        for (var i = 1; i <= 5; i++)
        {
            var (from, to) = (now.AddDays(-40 * i), now.AddDays(-40 * i).AddHours(2));
            db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = "Z1", Feeder = "Z1", Section = i <= 3 ? "Z14-Z15" : null, StartedAt = from, EndedAt = to, Stations = [new() { Station = "Z14", Name = "Z14", Customers = 50, From = from, To = to }] });
        }
        // Planned work and short ones do not count.
        db.Outages.Add(new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = "I1", Feeder = "I1", Cause = OutageCause.Planned, StartedAt = now.AddDays(-3), EndedAt = now.AddDays(-3).AddHours(5), Stations = [new() { Station = "I14", Name = "I14", Customers = 50, From = now.AddDays(-3), To = now.AddDays(-3).AddHours(5) }] });
        await db.SaveChangesAsync();
        var desks = await SignedAsync(app);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("key"));
        Assert.Contains("Dom zdravlja", p.Title);
        Assert.Contains("Z14-Z15", p.Why[1]);
        Assert.True((await desks.Proposals.AcceptAsync(p.Key)).Ok);
        Assert.Equal("Z14-Z15", (await db.Orders.AsNoTracking().SingleAsync()).Element);
        Assert.Empty(await desks.Proposals.OfKindAsync("key"));
    }

    [Fact]
    public async Task The_time_of_a_reported_outage_is_corrected_after_a_yes()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (from, to) = (engine.Snapshot.Time.AddHours(-5), engine.Snapshot.Time.AddHours(-4));
        await using var db = Db(app);
        var outage = new OutageRow { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Device = "Z14", LowFeeder = "NN1", Feeder = "Z1", StartedAt = from, EndedAt = to, Stations = [new() { Station = "Z14", Name = "Z14", Customers = 20, From = from, To = to }] };
        db.Outages.Add(outage);
        for (var i = 0; i < 5; i++)
        {
            db.MeteringPoints.Add(new() { Number = $"MP-{i}", Station = "Z14", LowFeeder = "NN1" });
            db.MeterEvents.Add(new() { Number = $"MP-{i}", Station = "Z14", Signal = MeterSignal.PowerOff, At = from.AddMinutes(-35), ReceivedAt = DateTime.UtcNow });
            db.MeterEvents.Add(new() { Number = $"MP-{i}", Station = "Z14", Signal = MeterSignal.PowerOn, At = to.AddMinutes(15), ReceivedAt = DateTime.UtcNow });
        }
        await db.SaveChangesAsync();
        var desks = await SignedAsync(app);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("clock"));
        var fix = (ClockFix)p.Payload!;
        var result = await desks.Proposals.AcceptAsync(p.Key);
        Assert.True(result.Ok, result.Message);
        var row = await db.Outages.AsNoTracking().Include(o => o.Stations).SingleAsync();
        Assert.Equal((from.AddMinutes(-35), to.AddMinutes(15), from.AddMinutes(-35), to.AddMinutes(15)), (row.StartedAt, row.EndedAt!.Value, row.Stations[0].From, row.Stations[0].To!.Value));
        Assert.Empty(await desks.Proposals.OfKindAsync("clock"));
        // The same answer given twice, or from somebody who may only look, changes nothing.
        Assert.False((await desks.Outages.CorrectTimesAsync(fix)).Ok);
    }

    [Fact]
    public async Task A_use_that_jumped_is_asked_about()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var today = engine.Snapshot.Time.Date;
        await using var db = Db(app);
        for (var d = 1; d <= 90; d++)
            for (var i = 0; i < 5; i++)
                db.MeterDays.Add(new() { Number = $"MP-{i:00}", Day = today.AddDays(-d), Station = "Z14", Kwh = i == 0 && d <= 30 ? 34 : 8 });
        await db.SaveChangesAsync();
        var desks = await SignedAsync(app);
        var view = (await desks.Meters.ViewAsync(again: true))!;
        Assert.Equal("MP-00", Assert.Single(view.Grown).Number);
        // The neighbours used as much as before, whatever the sum of the station says.
        Assert.Empty(view.Suspects);
        var p = Assert.Single(await desks.Proposals.OfKindAsync("grown"));
        Assert.Contains("nijednog zahteva", p.Why[^1]);
        Assert.True((await desks.Proposals.AcceptAsync(p.Key)).Ok);
        Assert.Equal("Z14", (await db.Orders.AsNoTracking().SingleAsync()).Element);
    }
}
