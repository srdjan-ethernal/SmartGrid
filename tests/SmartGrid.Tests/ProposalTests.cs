using System.Text.Json;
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

/// <summary>What the system proposes, why, and what becomes of the decision of a person.</summary>
public class ProposalTests : AppTest
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    private static async Task<(ProposalDesk Desk, AccessGuard Guard, IServiceProvider Services)> DeskAsync(WebApplicationFactory<Program> app, string name = "ana", string role = Roles.Dispatcher)
    {
        var (services, guard) = (app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, name, role));
        T Make<T>(params object[] more) => ActivatorUtilities.CreateInstance<T>(services, [guard, .. more]);
        var orders = Make<WorkOrders>();
        return (Make<ProposalDesk>(orders, Make<OutageDesk>(), Make<AssetDesk>(orders), Make<RiskDesk>(), Make<MeterCheckDesk>(orders), Make<PhaseBalanceDesk>(orders)), guard, services);
    }

    private static ModelAnswerRow Read(string scope, string task, int subject, string answer) => new()
    { Scope = scope, Model = LanguageTasks.Name, Task = task, Subject = subject.ToString(), Input = "x", Answer = answer, Confidence = 0.9, At = DateTime.UtcNow };

    [Fact]
    public async Task Danger_comes_first_and_an_accepted_proposal_opens_the_order()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var station = engine.Model.Buses.First(b => !b.IsSource);
        int call;
        await using (var db = Db(app))
        {
            // Entered as an ordinary call, but the words say something else.
            var row = new CallRow { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = station.Id, Note = "nema struje, visi žica preko puta" };
            db.Calls.Add(row);
            db.StockItems.Add(new() { Name = "Kablovska spojnica 10 kV", Quantity = 1, Minimum = 4 });
            await db.SaveChangesAsync();
            call = row.Id;
            db.ModelAnswers.Add(Read(engine.Scope, "call", call, "{\"kind\":\"no_supply\",\"signs\":[\"wire_down\"]}"));
            await db.SaveChangesAsync();
        }
        var (desk, _, _) = await DeskAsync(app);
        var view = (await desk.ViewAsync())!;
        Assert.Empty(view.Unread);
        Assert.Equal(("danger", ProposalLevel.Now), (view.Items[0].Kind, view.Items[0].Level));
        Assert.Contains(view.Items[0].Why, w => w.Contains("visi žica"));
        Assert.Contains(view.Items, p => p.Kind == "stock" && p.Title.Contains("spojnica"));

        Assert.True((await desk.AcceptAsync(view.Items[0].Key)).Ok);
        await using (var db = Db(app))
        {
            var order = await db.Orders.SingleAsync();
            Assert.Equal((OrderPriority.Urgent, OrderKind.Repair, station.Id), (order.Priority, order.Kind, order.Element));
            Assert.Equal(order.Id, (await db.Calls.SingleAsync(c => c.Id == call)).OrderId);
            var kept = await db.Proposals.SingleAsync();
            Assert.Equal((ProposalDecision.Accepted, order.Id, "ana"), (kept.Decision, kept.OrderId, kept.User));
        }
        // The same thing is neither proposed nor opened again.
        Assert.False((await desk.AcceptAsync(view.Items[0].Key)).Ok);
        Assert.DoesNotContain((await desk.ViewAsync(again: true))!.Items, p => p.Kind == "danger");
    }

    [Fact]
    public async Task Danger_is_seen_before_the_call_is_read_in_the_background()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using (var db = Db(app))
        {
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = engine.Model.Buses.First(b => !b.IsSource).Id, Note = "nema struje, visi žica i varniči" });
            db.Calls.Add(new() { Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = "ana", Kind = CallKind.NoSupply, Station = engine.Model.Buses.Last(b => !b.IsSource).Id, Note = "nema struje" });
            await db.SaveChangesAsync();
            Assert.False(await db.ModelAnswers.AnyAsync());
        }
        var (desk, _, _) = await DeskAsync(app);
        Assert.Single((await desk.ViewAsync())!.Items, p => p.Kind == "danger");
    }

    [Fact]
    public async Task A_rejection_needs_a_reason_hides_the_proposal_and_stays_as_an_example()
    {
        var app = Start();
        await using (var db = Db(app))
        {
            db.StockItems.AddRange(new StockItemRow { Name = "Osigurač 16 A", Quantity = 2, Minimum = 5 }, new StockItemRow { Name = "Izolator", Quantity = 0, Minimum = 3 }, new StockItemRow { Name = "Uže", Quantity = 9, Minimum = 3 });
            await db.SaveChangesAsync();
        }
        var (desk, _, _) = await DeskAsync(app);
        var stock = (await desk.ViewAsync())!.Items.Where(p => p.Kind == "stock").ToList();
        Assert.Equal(2, stock.Count);
        Assert.False((await desk.RejectAsync(stock[0].Key, "")).Ok);
        Assert.True((await desk.RejectAsync(stock[0].Key, "known", "zovi 011/234-5678")).Ok);
        Assert.True((await desk.LaterAsync(stock[1].Key)).Ok);
        Assert.DoesNotContain((await desk.ViewAsync())!.Items, p => p.Kind == "stock");
        var stat = Assert.Single((await desk.StatsAsync()).Kinds);
        Assert.Equal(("stock", 0, 1, 1, "known"), (stat.Kind, stat.Accepted, stat.Later, stat.Rejected, stat.Reason));

        // What was put off comes back, what was rejected does not.
        await using (var db = Db(app)) await db.Proposals.ExecuteUpdateAsync(u => u.SetProperty(p => p.At, p => p.At.AddHours(-13)));
        Assert.Equal(stock[1].Key, Assert.Single((await desk.ViewAsync())!.Items, p => p.Kind == "stock").Key);

        var models = ActivatorUtilities.CreateInstance<ModelDesk>(app.Services.CreateScope().ServiceProvider, await WebTests.SignInAsync(app, "admin", Roles.Administrator), Get<GridHost>(app).Current);
        var set = (await models.ExamplesAsync()).Single(e => e.Task == "advice");
        Assert.Equal((2, 1, 2), (set.Judged, set.Corrected, set.Simulated));
        var lines = (await models.ExportAsync())!.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("answer")).ToList();
        Assert.Equal(["rejected", "later"], lines.Select(l => l.GetProperty("decision").GetString()));
        Assert.Equal(("known", "zovi [tel]"), (lines[0].GetProperty("reason").GetString(), lines[0].GetProperty("note").GetString()));
    }

    [Fact]
    public async Task The_note_of_a_crew_gives_a_lasting_repair_and_the_cause()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var section = engine.Model.Branches.First(b => !b.Coupler).Id;
        int outage;
        await using (var db = Db(app))
        {
            var now = engine.Snapshot.Time;
            var row = new OutageRow { Key = Guid.NewGuid(), Scope = engine.Scope, StartedAt = now.AddDays(-3), EndedAt = now.AddDays(-3).AddHours(2), Section = section, Feeder = engine.Model.Feeders[0].Id };
            db.Outages.Add(row);
            await db.SaveChangesAsync();
            outage = row.Id;
            var order = new OrderRow { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, OutageId = outage, Element = section, Title = "Kvar", Result = "privremeno premošćena spojnica, ušla vlaga", CreatedAt = now.AddDays(-3), FinishedAt = now.AddDays(-3) };
            db.Orders.Add(order);
            await db.SaveChangesAsync();
            db.ModelAnswers.Add(Read(engine.Scope, "note", order.Id, "{\"cause\":\"equipment\",\"part\":\"joint\",\"state\":\"temporary\",\"follow\":true}"));
            await db.SaveChangesAsync();
        }
        var (desk, _, _) = await DeskAsync(app);
        var items = (await desk.ViewAsync())!.Items;
        Assert.True((await desk.AcceptAsync(Assert.Single(items, p => p.Kind == "follow").Key)).Ok);
        Assert.True((await desk.AcceptAsync(Assert.Single(items, p => p.Kind == "cause").Key)).Ok);
        await using (var db = Db(app))
        {
            Assert.Equal(OutageCause.Equipment, (await db.Outages.SingleAsync(o => o.Id == outage)).Cause);
            Assert.Contains("ušla vlaga", (await db.Orders.SingleAsync(o => o.Kind == OrderKind.Maintenance)).Description);
        }
        // With the new order open there is nothing left to propose, also when the decision is forgotten.
        await using (var db = Db(app)) await db.Proposals.ExecuteDeleteAsync();
        Assert.DoesNotContain((await desk.ViewAsync(again: true))!.Items, p => p.Kind is "follow" or "cause");
    }

    [Fact]
    public async Task Only_those_who_operate_see_and_decide()
    {
        var app = Start();
        var (desk, _, _) = await DeskAsync(app, "gost", Roles.Viewer);
        Assert.Null(await desk.ViewAsync());
        Assert.False((await desk.AcceptAsync("stock:1")).Ok);
        Assert.Empty((await desk.StatsAsync()).Kinds);
    }

    [Fact]
    public async Task Similar_faults_say_the_usual_cause_the_time_and_what_to_take_along()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var (now, section, other) = (engine.Snapshot.Time, engine.Model.Branches.First(b => !b.Coupler).Id, engine.Model.Branches.Last(b => !b.Coupler).Id);
        await using var db = Db(app);
        OutageRow Add(int daysAgo, double hours, OutageCause cause, string place, string feeder, string? material = null)
        {
            var row = new OutageRow { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, StartedAt = now.AddDays(-daysAgo), EndedAt = hours > 0 ? now.AddDays(-daysAgo).AddHours(hours) : null, Section = place, Feeder = feeder, Cause = cause };
            db.Outages.Add(row);
            db.SaveChanges();
            if (material is not null)
                db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, OutageId = row.Id, StartedAt = row.StartedAt.AddHours(1), FinishedAt = row.EndedAt, Result = "zamenjena spojnica", Materials = [new() { Name = material, Quantity = 1, Unit = "kom" }] });
            db.SaveChanges();
            return row;
        }
        db.StockItems.Add(new() { Name = "Spojnica 10 kV", Quantity = 0, Minimum = 0 });
        Add(30, 2, OutageCause.Equipment, section, "A", "Spojnica 10 kV");
        Add(400, 3, OutageCause.Equipment, section, "A", "spojnica 10 kV");
        Add(700, 4, OutageCause.Animals, section, "A");
        Add(50, 9, OutageCause.Weather, other, "B");
        var view = (await FaultMemory.FindAsync(db, engine, Add(0, 0, OutageCause.Unknown, section, "A")))!;
        Assert.Equal(3, view.Compared);
        Assert.Equal((OutageCause.Equipment, 2, 3), view.Cause);
        Assert.Equal(TimeSpan.FromHours(3), view.Length);
        var take = Assert.Single(view.Take);
        Assert.Equal((2, 1d, true), (take.Cases, take.Quantity, take.Missing));
        Assert.Null(await FaultMemory.FindAsync(db, engine, new() { Scope = engine.Scope, StartedAt = now, Section = "nema", Feeder = "C" }));
    }

    [Fact]
    public async Task The_draft_of_a_handover_says_what_waits_and_stays_beside_the_final_note()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        await using (var db = Db(app))
        {
            var row = new OutageRow { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Feeder = "I77", StartedAt = engine.Snapshot.Time.AddHours(-1), Stations = [new() { Station = "X", Name = "X", Customers = 120, From = engine.Snapshot.Time.AddHours(-1) }] };
            db.Outages.Add(row);
            db.StockItems.Add(new() { Name = "Izolator", Quantity = 0, Minimum = 3 });
            await db.SaveChangesAsync();
        }
        var (desk, guard, services) = await DeskAsync(app);
        var writer = ActivatorUtilities.CreateInstance<HandoverWriter>(services, guard, desk);
        var draft = (await writer.DraftAsync())!;
        Assert.Contains("I77", draft);
        Assert.Contains("120", draft);
        Assert.Contains("nalog nije otvoren", draft);
        var duty = ActivatorUtilities.CreateInstance<DutyDesk>(services, guard);
        Assert.True((await duty.StartAsync()).Ok);
        Assert.True((await duty.OfferAsync(draft + "\nJavi se bolnici.", draft)).Ok);
        await using var read = Db(app);
        var set = (await TrainingSet.CountAsync(read)).Single(e => e.Task == "handover");
        Assert.Equal((1, 1, 1), (set.Judged, set.Corrected, set.Simulated));
        var (viewer, _, _) = await DeskAsync(app, "gost", Roles.Viewer);
        Assert.Null(await ActivatorUtilities.CreateInstance<HandoverWriter>(services, await WebTests.SignInAsync(app, "gost2", Roles.Viewer), viewer).DraftAsync());
    }

    [Fact]
    public void Alarms_of_one_fault_are_one_event_and_none_is_lost()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        Assert.Empty(AlarmEvents.Group(model, engine.Snapshot));
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z13-Z14").Index, "test").Ok);
        Assert.True(engine.InjectEarthFault(model.Branches.Last(b => !b.Coupler).Index, "test").Ok);
        engine.Advance(TimeSpan.FromSeconds(10));
        var s = engine.Snapshot;
        var events = AlarmEvents.Group(model, s);
        Assert.Equal(s.Alarms.Select(a => a.Key).Order(), events.SelectMany(e => e.Alarms).Select(a => a.Key).Order());
        var fault = Assert.Single(events, e => e.Key.StartsWith("fault:"));
        Assert.Equal(events[0], fault);
        if (s.CustomersOut > 0)
        {
            Assert.Contains(fault.Alarms, a => a.Key == "outage");
            Assert.Equal(s.CustomersOut, fault.Customers);
        }
        Assert.NotEmpty(fault.Next);
        Assert.Contains(events, e => e.Key.StartsWith("earth:") && e.Link == "/kvar/zemljospoj");
    }

    [Fact]
    public void A_trouble_somewhere_else_is_not_put_on_the_fault()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z13-Z14").Index, "test").Ok);
        var s = engine.Snapshot;
        var normal = Topology.Trace(model, model.NormalState());
        var hit = model.Feeders.First(f => f.HeadSwitch == s.Faults[0].TrippedBreaker);
        var other = model.Buses.First(b => !b.IsSource && normal.NodeFeeder[b.Index] >= 0 && model.Feeders[normal.NodeFeeder[b.Index]].Substation != hit.Substation);
        var own = model.Buses.First(b => !b.IsSource && normal.NodeFeeder[b.Index] == hit.Index);
        Alarm Volt(Bus b, double minutes) => new($"volt:{b.Id}", Severity.Warning, "napon " + b.Id, s.Time.AddMinutes(minutes), null, false);
        var events = AlarmEvents.Group(model, s with { Alarms = [.. s.Alarms, Volt(other, 1), Volt(own, 1)] });
        Assert.Contains(events.First(e => e.Key.StartsWith("fault:")).Alarms, a => a.Key == $"volt:{own.Id}");
        Assert.Contains(events, e => e.Key == $"volt:{other.Id}" && e.Link == "/napon");
        // What was wrong an hour before the fault does not follow from it.
        Assert.Contains(AlarmEvents.Group(model, s with { Alarms = [.. s.Alarms, Volt(own, -60)] }), e => e.Key == $"volt:{own.Id}");
    }

    [Fact]
    public void Unusual_consumption_is_measured_against_the_forecast_of_that_feeder()
    {
        var from = new DateOnly(2026, 10, 1);
        var today = from.AddDays(60);
        List<LoadDay> Feeder(int seed, Func<LoadDay, LoadDay>? change = null) => [.. LoadForecastTests.Days(60, 800, seed: seed, from: from, heating: 0).Select(d => change is null ? d : change(d))];
        (string, LoadDay)[] days =
        [
            .. Feeder(1).Select(d => ("miran", d)),
            .. Feeder(2, d => d.Day >= today.AddDays(-2) ? d with { Kw = [.. d.Kw.Select(k => k * 0.4)] } : d).Select(d => ("manje", d)),
            .. Feeder(3, d => d.Day == today.AddDays(-1) ? d with { Kw = [.. d.Kw.Select(k => k * 1.8)] } : d).Select(d => ("više", d)),
            .. Feeder(4, d => d.Day == today.AddDays(-1) ? d with { Kw = [.. d.Kw.Select((k, h) => h < 8 ? 500 : k)] } : d).Select(d => ("stoji", d)),
        ];
        var forecast = LoadForecast.Learn(days, new Dictionary<DateOnly, double>());
        var found = UnusualLoads.Find(forecast, days, today).ToDictionary(u => u.Feeder);
        Assert.Equal(["manje", "stoji", "više"], found.Keys.Order(StringComparer.Ordinal));
        Assert.Equal((UnusualKind.Less, 2), (found["manje"].Kind, found["manje"].Days));
        Assert.InRange(found["manje"].Deviation, -0.65, -0.5);
        Assert.Equal((UnusualKind.More, 1), (found["više"].Kind, found["više"].Days));
        Assert.Equal((UnusualKind.Frozen, 8), (found["stoji"].Kind, found["stoji"].FrozenHours));
        // Old measurements say nothing about today.
        Assert.Empty(UnusualLoads.Find(forecast, days, today.AddDays(5)));
    }
}
