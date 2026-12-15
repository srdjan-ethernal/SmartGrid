using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Other systems of the utility: billing, smart meters and the contact centre.</summary>
public sealed class IntegrationTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static async Task<IntegrationDesk> DeskAsync(WebApplicationFactory<Program> app, string user = "admin", string role = Roles.Administrator) =>
        new(await WebTests.SignInAsync(app, user, role), Get<GridHost>(app), Get<WorkFeed>(app), Get<IDbContextFactory<DmsDb>>(app), TimeProvider.System);

    private static async Task<OutageDesk> OutagesAsync(WebApplicationFactory<Program> app)
    {
        var host = Get<GridHost>(app);
        return new(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, host.Current, Get<WorkFeed>(app), Get<IDbContextFactory<DmsDb>>(app));
    }

    private static async Task<HttpClient> ConnectAsync(WebApplicationFactory<Program> app, IntegrationDesk desk, string name, SystemKind kind)
    {
        var result = await desk.AddAsync(name, kind, kind.DefaultStaleMinutes());
        Assert.True(result.Ok, result.Message);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, result.Key);
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    private static object[] Points(params (string Number, string Station)[] points) => [.. points.Select(p => new { broj = p.Number, stanica = p.Station })];

    private static object Event(string number, string what, DateTimeOffset at) => new { broj = number, dogadjaj = what, vreme = at };

    [Fact]
    public async Task A_key_is_needed_and_works_only_for_its_kind_of_data()
    {
        var app = Start();
        var desk = await DeskAsync(app);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/api/v1/stanje")).StatusCode);

        var billing = await ConnectAsync(app, desk, "Obračun", SystemKind.Billing);
        var hello = await JsonAsync(await billing.GetAsync("/api/v1/stanje"));
        Assert.Equal(("Obračun", "simulacija"), (hello.GetProperty("sistem").GetString(), hello.GetProperty("rezim").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await billing.PostAsJsonAsync("/api/v1/brojila/dogadjaji", Array.Empty<object>())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await billing.GetAsync("/api/v1/prekidi")).StatusCode);

        var id = Assert.Single(await desk.SystemsAsync()).System.Id;
        Assert.True((await desk.SetActiveAsync(id, false)).Ok);
        Assert.Equal(HttpStatusCode.Unauthorized, (await billing.GetAsync("/api/v1/stanje")).StatusCode);
        Assert.True((await desk.SetActiveAsync(id, true)).Ok);
        Assert.Equal(HttpStatusCode.OK, (await billing.GetAsync("/api/v1/stanje")).StatusCode);
        var renewed = await desk.NewKeyAsync(id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await billing.GetAsync("/api/v1/stanje")).StatusCode);
        billing.DefaultRequestHeaders.Remove(ExternalApi.KeyHeader);
        billing.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, renewed.Key);
        Assert.Equal(HttpStatusCode.OK, (await billing.GetAsync("/api/v1/stanje")).StatusCode);

        Assert.False((await desk.AddAsync("Obračun", SystemKind.Meters, 60)).Ok);
        var dispatcher = await DeskAsync(app, "ana", Roles.Dispatcher);
        Assert.False((await dispatcher.AddAsync("Brojila", SystemKind.Meters, 60)).Ok);
        Assert.Single(await dispatcher.SystemsAsync());
        await using var db = OpenDatabase();
        Assert.DoesNotContain(renewed.Key!, (await db.ExternalSystems.SingleAsync()).KeyHash);
    }

    [Fact]
    public async Task The_billing_system_replaces_the_list_of_metering_points()
    {
        var app = Start();
        var desk = await DeskAsync(app);
        var billing = await ConnectAsync(app, desk, "Obračun", SystemKind.Billing);

        var result = await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Points(("100", "Z13"), ("101", "z13"), ("102", "Z14"), ("200", "NEMA"))));
        Assert.Equal((3, 1, "NEMA"), (result.GetProperty("uvezeno").GetInt32(), result.GetProperty("bezStanice").GetInt32(), result.GetProperty("nepoznateStanice")[0].GetString()));
        var picture = await desk.MetersAsync();
        Assert.Equal((3, 2, 1), (picture.Points, picture.Of("Z13").Meters, picture.Of("Z14").Meters));

        var refused = await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Points(("100", "Z13"), ("100", "Z14"))), HttpStatusCode.BadRequest);
        Assert.Contains("ponavlja", refused.GetProperty("poruka").GetString());
        await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Array.Empty<object>()), HttpStatusCode.BadRequest);
        var health = Assert.Single(await desk.SystemsAsync());
        Assert.Contains("prazan", health.System.LastError);
        Assert.Equal(3, health.System.LastCount);
        Assert.Equal(3, (await desk.MetersAsync()).Points);

        // A meter that moved to another station takes its state along. One that is gone leaves nothing behind.
        var meters = await ConnectAsync(app, desk, "Brojila", SystemKind.Meters);
        var now = DateTimeOffset.Now;
        await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("100", "nestanak", now), Event("101", "nestanak", now) }));
        await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Points(("101", "Z14"), ("102", "Z14"))));
        await using var db = OpenDatabase();
        Assert.Equal(("101", "Z14"), (await db.MeterStates.SingleAsync()) is var s ? (s.Number, s.Station) : default);
        Assert.Equal(2, (await db.MeteringPoints.CountAsync()));
    }

    [Fact]
    public async Task Dark_meters_in_a_station_with_voltage_point_to_the_low_voltage_network()
    {
        var app = Start();
        var desk = await DeskAsync(app);
        var billing = await ConnectAsync(app, desk, "Obračun", SystemKind.Billing);
        var meters = await ConnectAsync(app, desk, "Brojila", SystemKind.Meters);
        await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Points([.. Enumerable.Range(1, 5).Select(i => ($"{i}", "Z15")), ("6", "Z11")])));
        var at = DateTimeOffset.Now.AddMinutes(-10);

        var answer = await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji",
            new[] { Event("1", "nestanak", at), Event("2", "NESTANAK", at), Event("999", "nestanak", at) }));
        Assert.Equal((2, 1), (answer.GetProperty("primljeno").GetInt32(), answer.GetProperty("nepoznataMernaMesta").GetInt32()));
        Assert.Empty((await desk.AlertsAsync()).Alerts);   // two may be their own fuses

        await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("3", "nestanak", at.AddMinutes(1)) }));
        var alert = Assert.Single((await desk.AlertsAsync()).Alerts);
        Assert.Equal((-1, 3, "Z15"), (alert.Switch, alert.Dark, Get<GridHost>(app).Current.Model.Buses[alert.Stations[0]].Id));

        // A message about something older that arrives late does not change what is known.
        await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("1", "povratak", at.AddMinutes(-5)) }));
        Assert.Equal(3, Assert.Single((await desk.AlertsAsync()).Alerts).Dark);
        var refused = await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("1", "povratak", DateTimeOffset.Now.AddHours(1)) }), HttpStatusCode.BadRequest);
        Assert.Contains("budućnosti", refused.GetProperty("poruka").GetString());
        await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("1", "kvar", at) }), HttpStatusCode.BadRequest);
        await using (var db = OpenDatabase()) Assert.Equal(4, await db.MeterEvents.CountAsync());

        // Once the outage is recorded, the meters have nothing new to say.
        var outages = await OutagesAsync(app);
        var engine = Get<GridHost>(app).Current;
        var recorded = await outages.ReportLocalAsync("Z15", 3, engine.Snapshot.Time.AddMinutes(-5), "");
        Assert.True(recorded.Ok, recorded.Message);
        Assert.Empty((await desk.AlertsAsync()).Alerts);

        // Restored: whatever is still dark after the end of the outage is a hidden fault of its own.
        await JsonAsync(await meters.PostAsJsonAsync("/api/v1/brojila/dogadjaji", new[] { Event("1", "povratak", DateTimeOffset.Now), Event("2", "povratak", DateTimeOffset.Now) }));
        var outage = (await Get<OutageReports>(app).RunningAsync(engine.Scope)).Single(o => o.Origin == OutageOrigin.Reported);
        Assert.True((await outages.EndLocalAsync(outage.Id, engine.Snapshot.Time)).Ok);
        outage = (await Get<OutageReports>(app).FindAsync(engine.Scope, outage.Id))!;
        var still = await desk.StillDarkAsync(outage);
        Assert.Equal("3", Assert.Single(still).Number);
    }

    [Fact]
    public async Task The_contact_centre_records_calls_and_learns_about_outages()
    {
        var app = Start();
        var desk = await DeskAsync(app);
        var billing = await ConnectAsync(app, desk, "Obračun", SystemKind.Billing);
        var centre = await ConnectAsync(app, desk, "Kontakt centar", SystemKind.ContactCenter);
        var engine = Get<GridHost>(app).Current;
        engine.InjectFault(engine.Model.BranchById("Z12-Z13").Index, "test");
        var dark = engine.Model.Buses.First(b => !b.IsSource && !engine.Snapshot.Topology.IsLive(b.Index));
        var lit = engine.Model.Buses.First(b => !b.IsSource && engine.Snapshot.Topology.IsLive(b.Index));
        await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", Points(("A-1", dark.Id), ("B-1", lit.Id))));
        var reports = Get<OutageReports>(app);
        OutageRow? outage = null;
        for (var i = 0; i < 100 && outage is null; i++, await Task.Delay(100)) outage = (await reports.RunningAsync(engine.Scope)).FirstOrDefault();
        Assert.NotNull(outage);

        var call = await JsonAsync(await centre.PostAsJsonAsync("/api/v1/prijave", new { vrsta = "bez-napona", mernoMesto = "A-1", telefon = "011 123" }));
        Assert.Equal((dark.Id, outage.Id), (call.GetProperty("stanica").GetString(), call.GetProperty("prekid").GetInt32()));
        Assert.Contains($"Prekid {outage.Id}", call.GetProperty("odgovor").GetString());
        await using (var db = OpenDatabase())
        {
            var row = await db.Calls.SingleAsync();
            Assert.Equal((dark.Id, "Kontakt centar", "011 123", outage.Id), (row.Station, row.ReceivedBy, row.Phone, row.OutageId));
            Assert.Equal(("A-1", ""), (row.MeteringPoint, row.Note));
        }
        await JsonAsync(await centre.PostAsJsonAsync("/api/v1/prijave", new { vrsta = "struja", stanica = dark.Id }), HttpStatusCode.BadRequest);
        await JsonAsync(await centre.PostAsJsonAsync("/api/v1/prijave", new { vrsta = "bez-napona", mernoMesto = "nema" }), HttpStatusCode.BadRequest);
        var byStation = await JsonAsync(await centre.PostAsJsonAsync("/api/v1/prijave", new { vrsta = "opasnost", stanica = lit.Id }));
        Assert.Contains("udalje", byStation.GetProperty("odgovor").GetString());

        var supply = await JsonAsync(await centre.GetAsync("/api/v1/napajanje?mernoMesto=A-1"));
        Assert.Equal((false, false, outage.Id), (supply.GetProperty("napon").GetBoolean(), supply.GetProperty("stanicaImaNapon").GetBoolean(),
            supply.GetProperty("prekid").GetProperty("broj").GetInt32()));
        Assert.True((await JsonAsync(await centre.GetAsync("/api/v1/napajanje?mernoMesto=B-1"))).GetProperty("napon").GetBoolean());

        var list = await JsonAsync(await centre.GetAsync("/api/v1/prekidi"));
        var first = list.GetProperty("prekidi")[0];
        Assert.Equal((outage.Id, "neplanirani"), (first.GetProperty("broj").GetInt32(), first.GetProperty("vrsta").GetString()));
        Assert.Contains(first.GetProperty("stanice").EnumerateArray(), s => s.GetProperty("stanica").GetString() == dark.Id);
        await JsonAsync(await centre.GetAsync("/api/v1/prekidi?sati=1000"), HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.Forbidden, (await centre.PutAsJsonAsync("/api/v1/merna-mesta", Points(("X", dark.Id)))).StatusCode);
    }

    [Fact]
    public async Task Planned_work_is_announced_with_the_stations_it_leaves_without_supply()
    {
        var app = Start();
        var desk = await DeskAsync(app);
        var centre = await ConnectAsync(app, desk, "Kontakt centar", SystemKind.ContactCenter);
        var engine = Get<GridHost>(app).Current;
        var now = engine.Snapshot.Time;
        await using (var db = OpenDatabase())
        {
            db.Orders.AddRange(
                new OrderRow { Scope = engine.Scope, Kind = OrderKind.Maintenance, Title = "Zamena transformatora", Element = "Z14", NeedsIsolation = true, PlannedFrom = now.AddDays(1), PlannedTo = now.AddDays(1).AddHours(4), CreatedAt = now, CreatedBy = "ana" },
                new OrderRow { Scope = engine.Scope, Kind = OrderKind.Maintenance, Title = "Daleko", Element = "Z14", NeedsIsolation = true, PlannedFrom = now.AddDays(30), CreatedAt = now, CreatedBy = "ana" },
                new OrderRow { Scope = engine.Scope, Kind = OrderKind.Inspection, Title = "Pregled", Element = "Z14", PlannedFrom = now.AddDays(1), CreatedAt = now, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        var notice = Assert.Single((await JsonAsync(await centre.GetAsync("/api/v1/najave?dana=7"))).GetProperty("najave").EnumerateArray());
        Assert.Equal("Zamena transformatora", notice.GetProperty("opis").GetString());
        Assert.Contains(notice.GetProperty("stanice").EnumerateArray(), s => s.GetProperty("stanica").GetString() == "Z14");

        // Once there is a program, only an approved one is announced, with exactly the stations it leaves without supply.
        var (program, _) = engine.PlanWork(GridElement.Find(engine.Model, "Z13")!, now.AddDays(2), now.AddDays(2).AddHours(4), []);
        var plan = new WorkPlanRow { Scope = engine.Scope, Status = WorkPlanStatus.Submitted };
        plan.Keep(program!);
        await using (var db = OpenDatabase())
        {
            var order = db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Maintenance, Title = "Remont", Element = "Z13", NeedsIsolation = true, PlannedFrom = program!.From, PlannedTo = program.To, CreatedAt = now, CreatedBy = "ana" }).Entity;
            await db.SaveChangesAsync();
            plan.OrderId = order.Id;
            db.WorkPlans.Add(plan);
            await db.SaveChangesAsync();
        }
        Assert.Single((await JsonAsync(await centre.GetAsync("/api/v1/najave?dana=7"))).GetProperty("najave").EnumerateArray());
        await using (var db = OpenDatabase()) await db.WorkPlans.ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, WorkPlanStatus.Approved));
        notice = (await JsonAsync(await centre.GetAsync("/api/v1/najave?dana=7"))).GetProperty("najave").EnumerateArray().Single(n => n.GetProperty("opis").GetString() == "Remont");
        string[] Stations(string name) => [.. notice.GetProperty(name).EnumerateArray().Select(x => x.GetProperty("stanica").GetString()!).Order()];
        Assert.Equal(["Z13"], Stations("stanice"));
        Assert.Equal(["Z14", "Z15", "Z16", "Z17"], Stations("kratkiPrekidi"));
    }

    [Fact]
    public void A_system_is_silent_only_when_something_is_expected_from_it()
    {
        var now = new DateTime(2027, 1, 15, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(SystemHealth.Of(new() { StaleMinutes = 60 }, now).Silent);
        Assert.False(SystemHealth.Of(new() { StaleMinutes = 60, LastSeenAt = now.AddMinutes(-30) }, now).Silent);
        Assert.True(SystemHealth.Of(new() { StaleMinutes = 60, LastSeenAt = now.AddMinutes(-90) }, now).Silent);
        Assert.False(SystemHealth.Of(new() { StaleMinutes = 0, LastSeenAt = now.AddDays(-9) }, now).Silent);
        Assert.False(SystemHealth.Of(new() { StaleMinutes = 60, Active = false }, now).Silent);
    }

    [Fact]
    public void Metering_points_go_through_Excel_and_back()
    {
        var file = ExcelMeteringPoints.Export([new(2, "1001", "Z13", "3"), new(3, "1002", "Z14")]);
        var (lines, messages) = ExcelMeteringPoints.Import(new MemoryStream(file));
        Assert.Empty(messages);
        Assert.Equal([("1001", "Z13", "3"), ("1002", "Z14", "")], lines!.Select(l => (l.Number, l.Station, l.Feeder)));
        var twice = ExcelMeteringPoints.Export([new(2, "1001", "Z13"), new(3, "1001", "Z14")]);
        var (none, problems) = ExcelMeteringPoints.Import(new MemoryStream(twice));
        Assert.Null(none);
        Assert.Contains(problems, p => p.Text.Contains("već postoji"));
    }
}
