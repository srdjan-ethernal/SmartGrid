using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Warnings when work gets stuck, and the important customers of an outage.</summary>
public sealed class StuckWorkTests : AppTest
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0);
    private static readonly StuckLimits Limits = new();

    private static Dictionary<string, (Severity Severity, string Text)> Find(
        IEnumerable<OutageRow>? running = null, IReadOnlyDictionary<int, RestorationEstimate?>? estimates = null, IEnumerable<OrderRow>? orders = null,
        IEnumerable<(OrderRow, WorkPlanStatus)>? planned = null, IEnumerable<UntoldOutage>? untold = null, StuckLimits? limits = null) =>
        StuckWork.Find(Now, limits ?? Limits, running ?? [], estimates ?? new Dictionary<int, RestorationEstimate?>(), orders ?? [], planned ?? [], untold ?? []);

    [Fact]
    public void An_outage_is_late_only_some_time_after_its_estimate()
    {
        var mine = new OutageRow { Id = 1, StartedAt = Now.AddHours(-2), EstimatedAt = Now.AddMinutes(-20) };
        var fresh = new OutageRow { Id = 2, StartedAt = Now.AddHours(-1), EstimatedAt = Now.AddMinutes(-5) };
        var system = new OutageRow { Id = 3, StartedAt = Now.AddHours(-3) };
        var planned = new OutageRow { Id = 4, StartedAt = Now.AddHours(-3), EstimatedAt = Now.AddHours(-1), Cause = OutageCause.Planned };
        var estimates = new Dictionary<int, RestorationEstimate?> { [3] = new(Now.AddMinutes(-30), Now.AddHours(-1), Now, 6, "", "") };
        var found = Find([mine, fresh, system, planned], estimates);
        Assert.Equal(["outage:1", "outage:3"], found.Keys.Order());
        Assert.Contains("procene dispečera (11:40)", found["outage:1"].Text);
        Assert.Contains("procene sistema (11:30)", found["outage:3"].Text);
        // Zero turns the check off.
        Assert.Empty(Find([mine], limits: Limits with { OverEstimate = 0 }));
    }

    [Fact]
    public void Orders_without_a_crew_a_crew_waiting_for_permission_and_planned_work_past_its_time_are_warned_about()
    {
        OrderRow[] orders =
        [
            new() { Id = 1, Title = "Kvar", Status = OrderStatus.Open, OutageId = 9, CreatedAt = Now.AddMinutes(-20) },
            new() { Id = 2, Title = "Hitno", Status = OrderStatus.Open, Priority = OrderPriority.Urgent, CreatedAt = Now.AddMinutes(-16) },
            new() { Id = 3, Title = "Pregled", Status = OrderStatus.Open, CreatedAt = Now.AddHours(-5) },
            new() { Id = 4, Title = "Kvar", Status = OrderStatus.Open, OutageId = 9, CreatedAt = Now.AddMinutes(-5) },
            new() { Id = 5, Title = "Rad", Status = OrderStatus.EnRoute, PermissionAskedAt = Now.AddMinutes(-12), Crew = new() { Name = "Ekipa 2" } },
            new() { Id = 6, Title = "Rad", Status = OrderStatus.Assigned, PermissionAskedAt = Now.AddMinutes(-3) },
        ];
        var late = new OrderRow { Id = 7, Title = "Zamena", Status = OrderStatus.Working, PlannedTo = Now.AddMinutes(-30) };
        var approved = new OrderRow { Id = 8, Title = "Zamena", Status = OrderStatus.Assigned, PlannedTo = Now.AddMinutes(-30) };
        var found = Find(orders: orders, planned: [(late, WorkPlanStatus.Active), (approved, WorkPlanStatus.Approved)]);

        Assert.Equal(["crew:1", "crew:2", "overrun:7", "permission:5"], found.Keys.Order());
        Assert.Equal(Severity.Critical, found["crew:2"].Severity);
        Assert.Equal(Severity.Warning, found["crew:1"].Severity);
        Assert.Equal("Ekipa 2 od 11:48 čeka dozvolu za rad na nalogu 5.", found["permission:5"].Text);
        Assert.Contains("najavljen do 11:30", found["overrun:7"].Text);

        var untold = Find(untold: [new(9, 2, Now.AddMinutes(-20)), new(10, 1, Now.AddMinutes(-5)), new(11, 0, Now.AddHours(-1))]);
        Assert.Equal(["notify:9"], untold.Keys);
        Assert.Contains("(2)", untold["notify:9"].Text);
    }

    [Fact]
    public void The_engine_raises_stuck_alarms_keeps_them_while_nobody_has_looked_and_clears_them_when_the_cause_is_gone()
    {
        var engine = new GridEngine(SampleGrid.Create(), Now);
        engine.SetStuckAlarms(new Dictionary<string, (Severity, string)> { ["crew:1"] = (Severity.Warning, "Nalog 1 je bez ekipe od 11:40.") });
        var alarm = Assert.Single(engine.Snapshot.Alarms, a => a.Key == GridEngine.StuckPrefix + "crew:1");
        Assert.True(alarm.Active);
        Assert.Contains(engine.Snapshot.Events, e => e.Text == "Nalog 1 je bez ekipe od 11:40.");

        engine.SetStuckAlarms(new Dictionary<string, (Severity, string)>());
        Assert.False(engine.Snapshot.Alarms.Single(a => a.Key == GridEngine.StuckPrefix + "crew:1").Active);
    }

    [Fact]
    public async Task The_dispatcher_records_whom_he_told_and_the_watch_warns_while_nobody_has_been_told()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var now = engine.Snapshot.Time;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        int id;
        await using (var db = await database.CreateDbContextAsync())
        {
            db.KeyCustomers.AddRange(
                new() { Station = "Z13", Name = "Dom zdravlja", Kind = KeyCustomerKind.Health, Contact = "011 111" },
                new() { Station = "Z14", Name = "Vodovod", Kind = KeyCustomerKind.Water, Contact = "011 222" },
                new() { Station = "Z20", Name = "Škola", Kind = KeyCustomerKind.School, Contact = "011 333" });
            var outage = new OutageRow
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Equipment, StartedAt = now.AddMinutes(-30), Device = "Z13",
                Stations = [new() { Station = "Z13", Name = "TS Z13", Customers = 10, From = now.AddMinutes(-30) }, new() { Position = 1, Station = "Z14", Name = "TS Z14", Customers = 10, From = now.AddMinutes(-30), To = now.AddMinutes(-10) }],
            };
            db.Outages.Add(outage);
            await db.SaveChangesAsync();
            id = outage.Id;
        }
        var watch = new StuckWatch(host, database, new StuckLimits(), Microsoft.Extensions.Logging.Abstractions.NullLogger<StuckWatch>.Instance);
        var key = GridEngine.StuckPrefix + $"notify:{id}";

        var outageRow = await app.Services.GetRequiredService<OutageReports>().FindAsync(engine.Scope, id);
        await using (var db = await database.CreateDbContextAsync())
        {
            var key2 = await KeyContacts.OfAsync(db, outageRow!);
            Assert.Equal(["Dom zdravlja", "Vodovod"], key2.Select(k => k.Customer.Name));
            Assert.True(key2[0] is { Dark: true, Waiting: true });
            // The supply came back to the water works before anybody called; it does not have to hear of it any more.
            Assert.True(key2[1] is { Dark: false, Waiting: false });
            Assert.Equal([new UntoldOutage(id, 1, now.AddMinutes(-30))], await KeyContacts.UntoldAsync(db, [outageRow!]));
        }
        await watch.CheckAsync(engine);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == key && a.Active);

        var desk = new OutageDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, engine, app.Services.GetRequiredService<WorkFeed>(), database);
        Assert.False((await desk.TellAsync(id, "Z13", "Dom zdravlja", ContactKind.Restored, "")).Ok);
        Assert.False((await desk.TellAsync(id, "Z20", "Škola", ContactKind.Outage, "")).Ok);
        Assert.True((await desk.TellAsync(id, "Z13", "Dom zdravlja", ContactKind.Outage, "imaju agregat")).Ok);
        await watch.CheckAsync(engine);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == key && a.Active);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "pera", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "pera", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/prekidi/{id}"));
        Assert.Contains("Važni potrošači", page);
        Assert.Contains("011 111", page);
        Assert.Contains("o prekidu u", page);
        Assert.Contains("Obavešten o povratku", page);
    }
}
