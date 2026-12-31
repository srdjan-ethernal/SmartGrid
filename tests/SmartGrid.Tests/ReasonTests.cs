using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Why a figure changed, what to order, when to work, what comes back and what was promised.</summary>
public sealed class ReasonTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0); // Wednesday

    private static OutageWeight O(int id, string feeder, double customers, double minutes) => new(id, feeder, customers * minutes, customers);

    [Fact]
    public void The_parts_of_the_change_add_up_to_the_whole()
    {
        var random = new Random(5);
        for (var i = 0; i < 200; i++)
        {
            List<OutageWeight> Some() => [.. Enumerable.Range(1, random.Next(1, 30)).Select(n => O(n, $"F{random.Next(4)}", random.Next(1, 900), random.Next(4, 400)))];
            if (SaidiChange.Of(Some(), Some(), 1000) is not { } c) continue;
            Assert.Equal(c.Now - c.Before, c.ByCount + c.BySize + c.ByLength, 6);
        }
    }

    [Fact]
    public void Each_reason_is_told_apart()
    {
        var before = Enumerable.Range(1, 10).Select(i => O(i, "A", 100, 60)).ToList();
        var longer = SaidiChange.Of(before, [.. before.Select(o => O(o.Id, "A", 100, 120))], 1000)!;
        Assert.Equal((60, 120, 0, 0, 60), (longer.Before, longer.Now, longer.ByCount, longer.BySize, Math.Round(longer.ByLength, 6)));
        var larger = SaidiChange.Of(before, [.. before.Select(o => O(o.Id, "A", 50, 60))], 1000)!;
        Assert.Equal((0, -30, 0), (larger.ByCount, Math.Round(larger.BySize, 6), Math.Round(larger.ByLength, 6)));
        var more = SaidiChange.Of(before, [.. before, .. Enumerable.Range(20, 30).Select(i => O(i, "B", 100, 60))], 1000)!;
        Assert.Equal((180, 0), (Math.Round(more.ByCount, 6), Math.Round(more.BySize, 6)));
        Assert.False(more.CountByChance);
        Assert.Equal(("B", 180), (Assert.Single(more.Worse).Name, more.Worse[0].Minutes));
        var one = SaidiChange.Of(before, [.. before.Take(9), O(77, "C", 1000, 200)], 1000)!;
        Assert.True(one.OneOutage && one.CountByChance);
        Assert.Equal((77, 54), (one.Largest.Id, one.WithoutLargest));
        Assert.Null(SaidiChange.Of([], before, 1000));
        Assert.Null(SaidiChange.Of(before, before, 1000));
        Assert.Null(SaidiChange.Of([O(1, "A", 0, 0)], before, 1000));
    }

    [Fact]
    public void Parts_that_are_spent_are_ordered_in_time_and_rare_ones_are_left_alone()
    {
        // Two pieces every tenth day.
        var used = Enumerable.Range(0, 36).Select(i => (Now.AddDays(-5 - i * 10), 2.0)).ToList();
        var f = StockForecast.Of(used, 5, Now.AddDays(-500), Now, 30, whole: true)!;
        Assert.InRange(f.PerMonth, 5.8, 6.1);
        Assert.InRange(f.DaysLeft, 24, 26);
        Assert.InRange(f.Level, 11, 13); // six in a month and as many against chance
        Assert.True(f.OrderNow);
        Assert.InRange(f.Order, 23, 27);
        Assert.False(StockForecast.Of(used, 40, Now.AddDays(-500), Now, 30, true)!.OrderNow);
        // A longer delivery asks for more, but not in proportion.
        Assert.InRange(StockForecast.Of(used, 5, Now.AddDays(-500), Now, 90, true)!.Level, 25, 30);
        Assert.Equal(0, StockForecast.Of([.. used.Select(u => (u.Item1, 37.0))], 5, Now.AddDays(-500), Now, 30, false)!.Level % 5);
        Assert.Null(StockForecast.Of(used.Take(4), 0, Now.AddDays(-500), Now, 30, true));
        Assert.Null(StockForecast.Of(used, 0, Now.AddDays(-40), Now, 30, true));
    }

    [Fact]
    public void Stock_kept_at_the_level_rarely_runs_out()
    {
        var random = new Random(11);
        var (short_, all) = (0, 0);
        for (var run = 0; run < 400; run++)
        {
            List<(DateTime, double)> Spend(DateTime from, int days) => [.. Enumerable.Range(0, days).Where(_ => random.NextDouble() < 0.2).Select(d => (from.AddDays(d + 0.5), (double)random.Next(1, 5)))];
            if (StockForecast.Of(Spend(Now.AddDays(-365), 365), 0, Now.AddDays(-900), Now, 30, true) is not { } f) continue;
            all++;
            if (Spend(Now, 30).Sum(u => u.Item2) > f.Level) short_++;
        }
        Assert.True(all > 350 && short_ < 0.1 * all, $"{short_} od {all}");
    }

    [Fact]
    public void A_call_that_comes_back_after_it_was_solved_is_found()
    {
        KnownCall C(int id, string who, double days, bool closed = true, string how = "Zamenjen osigurač") => new(id, who, "NoSupply", "Z14", Now.AddDays(-days), closed ? Now.AddDays(-days).AddHours(5) : null, closed ? how : "");
        var found = ReturningCalls.Find([C(1, "m:1", 60), C(2, "m:1", 30), C(3, "m:1", 1, closed: false), C(4, "m:2", 20), C(5, "m:2", 3)], Now);
        var one = Assert.Single(found);
        Assert.Equal((2, 3), (one.Returns, one.Calls.Count));
        Assert.Equal("Zamenjen osigurač", Assert.Single(one.Solved));
        // Three calls of one evening are one trouble, and so are three that nobody has answered.
        Assert.Empty(ReturningCalls.Find([C(1, "m:1", 1.02), C(2, "m:1", 1.01), C(3, "m:1", 1)], Now));
        Assert.Empty(ReturningCalls.Find([C(1, "m:1", 9, false), C(2, "m:1", 6, false), C(3, "m:1", 1, false)], Now));
        Assert.Empty(ReturningCalls.Find([C(1, "m:1", 200), C(2, "m:1", 30), C(3, "m:1", 1)], Now));
        Assert.Empty(ReturningCalls.Find([C(1, "", 60), C(2, "", 30), C(3, "", 1)], Now));
    }

    [Fact]
    public void The_same_customer_is_known_by_meter_telephone_or_address()
    {
        Assert.Equal(ReturningCalls.Who("", "+381 64 123-4567", ""), ReturningCalls.Who("", "064/1234567", "Lipova 3"));
        Assert.Equal(ReturningCalls.Who("", "", "Lipova 3, Čačak"), ReturningCalls.Who("", "", "lipova 3 cacak"));
        Assert.Equal("", ReturningCalls.Who("", "", "Lipova"));
        Assert.StartsWith("m:", ReturningCalls.Who("ab 1", "0641234567", "Lipova 3"));
    }

    [Theory]
    [InlineData("Postavljen provizorijum. Vraćamo se u petak da zamenimo spojnicu.", "Vraćamo se u petak da zamenimo spojnicu.", 18)]
    [InlineData("Zamenjen osigurač, treba doći ponovo 21.12. zbog stuba", "Zamenjen osigurač, treba doći ponovo 21.12. zbog stuba", 21)]
    [InlineData("Kabl popravljen. Asfalt ostaje za sledeću nedelju.", "Asfalt ostaje za sledeću nedelju.", 25)]
    [InlineData("Dogovoreno sa potrošačem: dolazimo za 3 dana", "Dogovoreno sa potrošačem: dolazimo za 3 dana", 19)]
    [InlineData("Temporary joint. We will come back on Monday to replace it.", "We will come back on Monday to replace it.", 21)]
    [InlineData("Oil sample needs to be taken tomorrow", "Oil sample needs to be taken tomorrow", 17)]
    public void Promises_are_read_with_their_day(string text, string sentence, int day) =>
        Assert.Equal(new Promise(sentence, new(2026, 12, day)), Assert.Single(Promises.Find(text, Now)));

    [Theory]
    [InlineData("Zamenjena spojnica, sve radi.")]
    [InlineData("Kvar je nastao u petak.")]
    [InlineData("Treba zameniti spojnicu.")]
    [InlineData("Dolazak u petak otkazan, nije potrebno.")]
    [InlineData("Replaced the fuse on Monday.")]
    [InlineData("Izmereno 3 do 5 oma, treba proveriti.")]
    public void What_is_done_or_has_no_day_is_not_a_promise(string text) => Assert.Empty(Promises.Find(text, Now));

    [Fact]
    public void A_better_time_costs_less()
    {
        TimeOption T(DateTime from, int dark = 0, double kwh = 0, string storm = "", IReadOnlyList<string>? schools = null, int orders = 0) => new(from, from.AddHours(4), dark, kwh, 50, schools ?? [], storm, orders, 2);
        var morning = Now.Date.AddHours(8);
        Assert.False(T(morning).Overtime);
        Assert.True(T(morning.AddHours(6)).Overtime && T(morning.AddDays(3)).Weekend);
        Assert.True(T(morning, 100, 50).Cost < T(morning, 100, 50, "vetar").Cost);
        Assert.True(T(morning, 100, 50).Cost < T(morning, 100, 50, schools: ["Škola"]).Cost);
        Assert.True(T(morning, 100, 50).Cost < T(morning, 100, 50, orders: 2).Cost);
        // A weekend is worth it when it spares much more than it costs.
        Assert.True(T(morning.AddDays(3), 100, 50).Cost < T(morning, 100, 200).Cost);
        var best = WorkTimes.Best(Enumerable.Range(0, 10).SelectMany(d => Enumerable.Range(0, 4).Select(h => T(morning.AddDays(d).AddHours(h), 10, 10 + d))));
        Assert.Equal(WorkTimes.Shown, best.Count);
        Assert.All(best.GroupBy(b => b.From.Date), g => Assert.True(g.Count() <= 2));
    }
}

public sealed class ReasonDeskTests : AppTest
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

    private static OrderRow Done(GridEngine engine, double days, string element, string result) => new()
    {
        Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = $"Popravka {element}", Element = element, Result = result,
        CreatedAt = engine.Snapshot.Time.AddDays(-days - 1), StartedAt = engine.Snapshot.Time.AddDays(-days).AddHours(-2), FinishedAt = engine.Snapshot.Time.AddDays(-days), CreatedBy = "ana",
    };

    [Fact]
    public async Task What_was_promised_and_not_done_is_proposed_once()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using (var db = Db(app))
        {
            db.Orders.AddRange(Done(engine, 3, "Z14", "Stavljena privremena spojnica. Vraćamo se za 2 dana da je zamenimo."), Done(engine, 3, "Z15", "Treba doći za 2 dana zbog stuba."),
                Done(engine, 3, "Z16", "Treba doći za 20 dana zbog stuba."), new() { Scope = engine.Scope, Title = "Stub", Element = "Z15", CreatedAt = now.AddDays(-1), CreatedBy = "ana" });
            db.Handovers.Add(new() { Scope = engine.Scope, FromUser = "ana", WrittenAt = GridStore.Now.AddDays(-1), Note = "Ekipa 2 treba da obiđe Z21 sutra ujutru." });
            await db.SaveChangesAsync();
        }
        var (_, desk, _) = await SignedAsync(app);
        var view = (await desk.ViewAsync())!;
        Assert.Empty(view.Unread);
        var found = view.Items.Where(p => p.Kind == "promise").ToList();
        Assert.Equal(["Z14", "Z21"], found.Select(p => p.Draft!.Element).Order());
        Assert.DoesNotContain(view.Items, p => p.Kind == "follow" && p.Draft?.Element == "Z14");
        foreach (var p in found) Assert.True((await desk.AcceptAsync(p.Key)) is { Ok: true });
        Assert.DoesNotContain((await desk.ViewAsync())!.Items, p => p.Kind == "promise");
        await using var after = Db(app);
        Assert.Contains(await after.Orders.ToListAsync(), o => o.Element == "Z14" && o.Status != OrderStatus.Done && o.Description.Contains("Vraćamo se"));
    }

    [Fact]
    public async Task A_customer_who_calls_again_after_solved_gets_a_real_check()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using (var db = Db(app))
        {
            foreach (var d in new[] { 40, 20 })
                db.Calls.Add(new() { Scope = engine.Scope, Kind = CallKind.BadVoltage, Station = "Z14", Phone = "064 123 4567", ReceivedAt = now.AddDays(-d), ClosedAt = now.AddDays(-d).AddHours(4), Resolution = "Pritegnut spoj", ReceivedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var (make, desk, _) = await SignedAsync(app);
        var calls = (OutageDesk)make(typeof(OutageDesk), []);
        Assert.Empty(await desk.ReturningAsync());
        var answer = await calls.ReceiveAsync(new() { Kind = CallKind.BadVoltage, Station = "Z14", Phone = "+381641234567", Address = "Lipova 3" });
        Assert.True(answer.Ok);
        Assert.Equal(3, answer.Again!.Calls.Count);
        Assert.Null((await calls.ReceiveAsync(new() { Kind = CallKind.BadVoltage, Station = "Z14", Phone = "0601111111" })).Again);
        var p = Assert.Single((await desk.ViewAsync())!.Items, p => p.Kind == "again");
        Assert.Contains(p.Why, w => w.Contains("Pritegnut spoj"));
        var done = await desk.AcceptAsync(p.Key);
        Assert.True(done.Ok, done.Message);
        // Somebody is working on it now.
        Assert.Empty(await desk.ReturningAsync());
    }

    [Fact]
    public async Task Spare_parts_are_ordered_from_what_was_spent()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using (var db = Db(app))
        {
            var (fast, rare) = (new StockItemRow { Name = "Kablovska spojnica 10 kV", Unit = "kom", Quantity = 6, Minimum = 1 }, new StockItemRow { Name = "Transformator", Unit = "kom", Quantity = 1, Minimum = 1 });
            db.StockItems.AddRange(fast, rare);
            await db.SaveChangesAsync();
            for (var i = 0; i < 30; i++) db.StockMoves.Add(new() { ItemId = fast.Id, Scope = engine.Scope, Quantity = -2, OrderId = i + 1, At = DateTime.UtcNow.AddDays(-3 - 10 * i), User = "ana" });
            // Everything of this one was brought back.
            db.StockMoves.Add(new() { ItemId = fast.Id, Scope = engine.Scope, Quantity = 2, OrderId = 1, At = DateTime.UtcNow.AddDays(-2), User = "ana" });
            db.StockMoves.Add(new() { ItemId = rare.Id, Scope = engine.Scope, Quantity = -1, OrderId = 1, At = DateTime.UtcNow.AddDays(-200), User = "ana" });
            await db.SaveChangesAsync();
        }
        var (make, desk, _) = await SignedAsync(app);
        var stock = (StockDesk)make(typeof(StockDesk), []);
        var view = (await stock.ViewAsync())!;
        var (id, forecast) = Assert.Single(view.Forecasts);
        Assert.Equal(29, forecast.Jobs);
        Assert.True(forecast.OrderNow);
        var p = Assert.Single((await desk.ViewAsync())!.Items, p => p.Kind == "stock");
        Assert.Contains("spojnica", p.Title);
        Assert.Contains(p.Why, w => w.Contains("isporuka traje oko 30"));
        Assert.Contains($"Naruči najmanje {forecast.Order:0.##} kom", p.Draft!.Description);
        Assert.False((await stock.SetLeadDaysAsync(0)).Ok);
        Assert.True((await stock.SetLeadDaysAsync(60)).Ok);
        Assert.True((await stock.TakeLevelAsync(id)).Ok);
        view = (await stock.ViewAsync())!;
        Assert.Equal((60, view.Forecasts[id].Level), (view.LeadDays, view.Items.Single(i => i.Id == id).Minimum));
        Assert.True(view.Forecasts[id].Level > forecast.Level);
        Assert.False((await stock.TakeLevelAsync(view.Items.Single(i => i.Id != id).Id)).Ok);
    }

    [Fact]
    public async Task The_best_time_of_two_weeks_is_found_and_taken()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var from = engine.Snapshot.Time.Date.AddDays(6).AddHours(18);
        var (_, _, orders) = await SignedAsync(app);
        var created = await orders.CreateAsync(new() { Kind = OrderKind.Maintenance, Title = "Remont", Element = "Z13", NeedsIsolation = true, PlannedFrom = from, PlannedTo = from.AddHours(4) });
        Assert.True(created.Ok, created.Message);
        var offered = (await orders.BestTimesAsync(created.Id))!;
        Assert.Equal(WorkTimes.Shown, offered.Best.Count);
        Assert.Equal(from, offered.Present!.From);
        Assert.True(offered.Best[0].Cost <= offered.Present.Cost);
        Assert.All(offered.Best, o => Assert.True(o.From > engine.Snapshot.Time.AddHours(48)));
        Assert.False((await orders.ChooseTimeAsync(created.Id, offered, from.AddMinutes(1))).Ok);
        var taken = await orders.ChooseTimeAsync(created.Id, offered, offered.Best[1].From);
        Assert.True(taken.Ok, taken.Message);
        await using var db = Db(app);
        Assert.Equal(offered.Best[1].From, (await db.Orders.SingleAsync(o => o.Id == created.Id)).PlannedFrom);
        Assert.Equal((1, 1), (await TrainingSet.CountAsync(db)).Single(g => g.Task == "when") is var g ? (g.Judged, g.Corrected) : default);
        Assert.Null(await orders.BestTimesAsync(9999));
    }

    [Fact]
    public async Task The_story_says_where_the_difference_comes_from()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        var station = engine.Model.Buses.First(b => !b.IsSource && b.Customers > 0);
        OutageRow Outage(double days, double hours) => new()
        {
            Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Device = station.Id, Feeder = "Z9", StartedAt = now.AddDays(-days), EndedAt = now.AddDays(-days).AddHours(hours), Cause = OutageCause.Weather,
            Stations = [new() { Station = station.Id, Name = station.Name, Customers = station.Customers, From = now.AddDays(-days), To = now.AddDays(-days).AddHours(hours) }],
        };
        var (make, _, _) = await SignedAsync(app);
        var story = (PeriodStory)make(typeof(PeriodStory), []);
        await using (var db = Db(app))
        {
            db.Outages.AddRange(Outage(2, 1), Outage(1, 6), Outage(9, 1));
            await db.SaveChangesAsync();
            // Nothing is known of the beginning of the earlier period.
            Assert.DoesNotContain("Odakle razlika", (await story.WriteAsync(7))!);
            db.Outages.Add(Outage(13, 1));
            await db.SaveChangesAsync();
        }
        var text = (await story.WriteAsync(7))!;
        Assert.Contains("Odakle razlika", text);
        Assert.Contains("broj prekida 0.0, potrošača po prekidu 0.0", text.Replace(',', '.').Replace("0.0. ", "0.0, "));
        Assert.Contains("pogoršanje od tog jednog prekida", text);
    }
}
