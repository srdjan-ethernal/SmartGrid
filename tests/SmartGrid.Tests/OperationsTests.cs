using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Outages, calls, work orders and crews against a real database.</summary>
public sealed class OperationsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dms-test-").FullName;
    private readonly List<WebApplicationFactory<Program>> _apps = [];

    private WebApplicationFactory<Program> Start()
    {
        var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Database:Path", Path.Combine(_folder, "test.db")).UseEnvironment("Development"));
        _apps.Add(app);
        _ = app.Server;
        return app;
    }

    public void Dispose()
    {
        foreach (var app in _apps) app.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private sealed record Desk(GridEngine Engine, OutageDesk Outages, WorkOrders Orders, OutageReports Reports, IDbContextFactory<DmsDb> Database, WebApplicationFactory<Program> App);

    private static async Task<Desk> OpenAsync(WebApplicationFactory<Program> app, string user = "ana", string role = Roles.Dispatcher)
    {
        var services = app.Services;
        var guard = await WebTests.SignInAsync(app, user, role);
        var (host, feed, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<WorkFeed>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        return new(host.Current, new(guard, host, host.Current, feed, database), new(guard, host, host.Current, feed, database),
            services.GetRequiredService<OutageReports>(), database, app);
    }

    /// <summary>Saving runs in the background.</summary>
    private static async Task<T> EventuallyAsync<T>(Func<Task<T?>> read) where T : class
    {
        for (var i = 0; i < 100; i++)
        {
            if (await read() is { } found) return found;
            await Task.Delay(100);
        }
        throw new TimeoutException("Nothing was saved.");
    }

    private static Task<OutageRow> RunningAsync(Desk desk) =>
        EventuallyAsync(async () => (await desk.Reports.RunningAsync(desk.Engine.Scope)).FirstOrDefault(o => o.Origin != OutageOrigin.Reported));

    private static int Sw(Desk desk, string id) => desk.Engine.Model.SwitchById(id).Index;

    private static void Isolate(Desk desk, string element)
    {
        foreach (var sw in GridElement.Find(desk.Engine.Model, element)!.Boundary(desk.Engine.Model))
            if (desk.Engine.Snapshot.Closed[sw]) Assert.True(desk.Engine.Operate(sw, false, "test").Ok);
        desk.Engine.Advance(TimeSpan.FromHours(1)); // manual ones are opened by a crew
    }

    [Fact]
    public async Task Outage_is_written_by_the_engine_and_described_by_people()
    {
        var app = Start();
        var desk = await OpenAsync(app);
        desk.Engine.InjectFault(desk.Engine.Model.BranchById("Z12-Z13").Index, "test");
        var row = await RunningAsync(desk);
        Assert.Equal((OutageOrigin.Trip, OutageCause.Unknown), (row.Origin, row.Cause));
        Assert.False((await desk.Outages.DescribeAsync(row.Id, OutageCause.Unknown, true, null, "")).Ok);
        Assert.False((await desk.Outages.DescribeAsync(row.Id, OutageCause.Equipment, false, desk.Engine.Snapshot.Time.AddMinutes(-1), "")).Ok);
        var estimate = desk.Engine.Snapshot.Time.AddDays(2);
        Assert.True((await desk.Outages.DescribeAsync(row.Id, OutageCause.Weather, true, estimate, "Grom")).Ok);

        desk.Engine.Advance(TimeSpan.FromMinutes(50));
        row = await EventuallyAsync(async () => await desk.Reports.FindAsync(desk.Engine.Scope, row.Id) is { Section: not null } r ? r : null);
        // The engine must not overwrite what people have entered.
        Assert.Equal((OutageCause.Weather, true, estimate, "Grom"), (row.Cause, row.ForceMajeure, row.EstimatedAt, row.Note));
        Assert.Equal("Z12-Z13", row.Section);
        Assert.Contains(row.Stations, s => s.To is not null);
        await app.DisposeAsync();

        desk = await OpenAsync(Start(), "pera");
        Assert.Equal(row.Id, Assert.Single(await desk.Reports.RunningAsync(desk.Engine.Scope)).Id);
        Assert.Equal(desk.Engine.Snapshot.CustomersOut, (await desk.Reports.FindAsync(desk.Engine.Scope, row.Id))!.CustomersOut);
        Assert.Empty(await desk.Reports.RunningAsync("live"));
    }

    [Fact]
    public async Task Calls_join_the_outage_and_show_personal_data_only_to_operators()
    {
        var desk = await OpenAsync(Start());
        Assert.False((await desk.Outages.ReceiveAsync(new() { Station = "nema" })).Ok);
        var early = await desk.Outages.ReceiveAsync(new() { Station = "z14", Caller = "Mika", Phone = "060" });
        Assert.Contains("ima napon", early.Text);
        desk.Engine.Operate(Sw(desk, "Z13/Z14"), false, "test");
        var outage = await RunningAsync(desk);
        var late = await desk.Outages.ReceiveAsync(new() { Station = "Z14" });
        Assert.Equal(outage.Id, late.Call!.OutageId);
        // The customer who called a moment before the station went dead belongs to the same outage.
        Assert.Equal(2, (await desk.Outages.CallsAsync(false, outage: outage.Id)).Count);

        var viewer = await OpenAsync(desk.App, "gost", Roles.Viewer);
        Assert.All(await viewer.Outages.CallsAsync(false), c => Assert.Equal("", c.Caller + c.Phone));
        Assert.False((await viewer.Outages.ReceiveAsync(new() { Station = "Z14" })).Ok);
        Assert.False((await viewer.Outages.CloseCallsAsync([early.Call!.Id], "x")).Ok);

        Assert.False((await desk.Outages.CloseCallsAsync([early.Call.Id], " ")).Ok);
        Assert.True((await desk.Outages.CloseCallsAsync([early.Call.Id, late.Call.Id], "Vraćen napon")).Ok);
        Assert.Empty(await desk.Outages.CallsAsync(false));
        Assert.Equal(2, (await desk.Outages.CallsAsync(true)).Count);
    }

    [Fact]
    public async Task Low_voltage_outage_is_entered_and_ended_by_people()
    {
        var desk = await OpenAsync(Start());
        desk.Engine.SetClock(false, 1, "test");
        var now = desk.Engine.Snapshot.Time;
        for (var i = 0; i < 3; i++) await desk.Outages.ReceiveAsync(new() { Station = "Z14" });
        Assert.Single(desk.Outages.Suspect(await desk.Outages.CallsAsync(false)));
        Assert.False((await desk.Outages.ReportLocalAsync("Z14", 100000, now.AddMinutes(-30), "")).Ok);
        Assert.False((await desk.Outages.ReportLocalAsync("Z14", 12, now.AddMinutes(1), "")).Ok);
        Assert.True((await desk.Outages.ReportLocalAsync("Z14", 12, now.AddMinutes(-30), "Izvod 3")).Ok);
        Assert.False((await desk.Outages.ReportLocalAsync("Z14", 12, now.AddMinutes(-30), "")).Ok);
        Assert.Empty(desk.Outages.Suspect(await desk.Outages.CallsAsync(false)));

        // The engine knows nothing about this outage and must leave it alone.
        desk.Engine.Operate(Sw(desk, "Z13/Z16"), false, "test");
        await RunningAsync(desk);
        var row = Assert.Single(await desk.Reports.RunningAsync(desk.Engine.Scope), o => o.Origin == OutageOrigin.Reported);
        Assert.False((await desk.Outages.EndLocalAsync(row.Id, now.AddHours(1))).Ok);
        Assert.True((await desk.Outages.EndLocalAsync(row.Id, now)).Ok);
        row = (await desk.Reports.FindAsync(desk.Engine.Scope, row.Id))!;
        Assert.Equal(12 * 30, row.Figures(1000, now).CustomerMinutes, 3);
    }

    [Fact]
    public async Task Report_separates_planned_outages_and_exports_to_excel()
    {
        var desk = await OpenAsync(Start());
        var (engine, start) = (desk.Engine, desk.Engine.Snapshot.Time);
        var order = await desk.Orders.CreateAsync(new() { Title = "Zamena kabla", Element = "Z13-Z16", NeedsIsolation = true, PlannedFrom = start, PlannedTo = start.AddHours(4) });
        engine.Operate(Sw(desk, "Z13/Z16"), false, "test");
        var planned = await RunningAsync(desk);
        Assert.Equal((OutageCause.Planned, order.Id), (planned.Cause, planned.PlannedOrderId));
        engine.Advance(TimeSpan.FromHours(1));
        engine.Operate(Sw(desk, "Z13/Z16"), true, "test");
        await EventuallyAsync(async () => (await desk.Reports.RunningAsync(engine.Scope)).Count == 0 ? "" : null);
        engine.Operate(Sw(desk, "Z13/Z14"), false, "test");
        Assert.Equal(OutageCause.Unknown, (await RunningAsync(desk)).Cause);
        engine.Advance(TimeSpan.FromHours(1));
        engine.SetClock(false, 1, "test");

        var report = await desk.Reports.ComputeAsync(engine.Scope, engine.Model.TotalCustomers, start.Date, start.Date.AddDays(2), engine.Snapshot.Time);
        Assert.Equal(["Neplanirani", "Planirani"], report.ByKind.Select(k => k.Name).Order());
        Assert.Equal(report.Total.Saidi, report.ByKind.Sum(k => k.Figures.Saidi), 6);
        Assert.Equal(engine.Snapshot.Reliability.Saidi, report.Total.Saidi, 3);
        Assert.Equal(engine.Snapshot.Reliability.Saifi, report.Total.Saifi, 6);
        Assert.Empty((await desk.Reports.ComputeAsync(engine.Scope, 1, start.AddDays(-9), start.AddDays(-8), start)).Outages);

        using var book = new XLWorkbook(new MemoryStream(OutageReports.Export(report, "Mreža", "Simulacija")));
        Assert.Equal(["Pokazatelji", "Prekidi", "Stanice", "Podaci"], book.Worksheets.Select(s => s.Name));
        Assert.Equal(3, book.Worksheet("Prekidi").LastRowUsed()!.RowNumber());
        Assert.Equal(report.Total.Saidi, book.Worksheet("Pokazatelji").Cell(2, 3).GetDouble(), 2);
    }

    [Fact]
    public async Task Order_goes_from_crew_to_finish_only_in_a_safe_order()
    {
        var desk = await OpenAsync(Start());
        var orders = desk.Orders;
        Assert.False((await orders.CreateAsync(new() { Title = "Rad", Element = "nema" })).Ok);
        Assert.False((await orders.CreateAsync(new() { Title = "Rad", NeedsIsolation = true })).Ok);
        var id = (await orders.CreateAsync(new() { Title = "Zamena kabla", Element = "z13-z14", NeedsIsolation = true })).Id;
        Assert.True((await orders.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        Assert.False((await orders.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        var crew = (await orders.CrewsAsync()).Single().Id;

        Assert.False((await orders.StartAsync(id)).Ok); // nobody assigned
        Assert.True((await orders.AssignAsync(id, crew)).Ok);
        Assert.False((await orders.SaveCrewAsync(crew, "Ekipa 1", "", "", false)).Ok);
        Assert.True((await orders.DepartAsync(id)).Ok);
        Assert.False((await orders.SecureAsync(id)).Ok); // switches are still closed
        Assert.False((await orders.StartAsync(id)).Ok);
        Isolate(desk, "Z13-Z14");
        Assert.False((await orders.StartAsync(id)).Ok); // open, but not banned
        Assert.True((await orders.SecureAsync(id)).Ok);
        Assert.True((await orders.StartAsync(id)).Ok);

        Assert.False((await orders.ReleaseAsync(id)).Ok); // people are working
        Assert.False((await orders.CancelAsync(id, "ne treba")).Ok);
        Assert.False((await orders.FinishAsync(id, "Zamenjen kabl", 6)).Ok); // steps not confirmed
        var other = (await orders.CreateAsync(new() { Title = "Pregled" })).Id;
        await orders.AssignAsync(other, crew);
        Assert.Contains($"{id}", (await orders.StartAsync(other)).Message); // the same crew cannot be in two places

        foreach (var step in (await orders.FindAsync(id))!.Steps) Assert.True((await orders.SetStepAsync(id, step.Id, true)).Ok);
        // Leaving the place makes the checks worthless.
        Assert.True((await orders.PauseAsync(id, "Nevreme")).Ok);
        Assert.All((await orders.FindAsync(id))!.Steps, s => Assert.Null(s.DoneAt));
        Assert.True((await orders.StartAsync(id)).Ok);
        foreach (var step in (await orders.FindAsync(id))!.Steps) await orders.SetStepAsync(id, step.Id, true);
        Assert.True((await orders.AddMaterialAsync(id, "Kabl", 120, "m")).Ok);
        Assert.True((await orders.FinishAsync(id, "Zamenjen kabl", 6)).Ok);

        Assert.NotEmpty(orders.Banned(id)); // finishing does not lift the bans by itself
        Assert.True((await orders.ReleaseAsync(id)).Ok);
        Assert.Empty(orders.Banned(id));
        var order = (await orders.FindAsync(id))!;
        Assert.Equal((OrderStatus.Done, 6, "Ekipa 1"), (order.Status, order.PersonHours, order.Crew!.Name));
        Assert.Single(order.Materials);
        Assert.Contains(order.Log, l => l.Text.StartsWith("Izdata dozvola"));
        Assert.DoesNotContain(await orders.ListAsync(active: true), o => o.Id == id);
        Assert.Contains(await orders.ListAsync(active: false, text: "kabla"), o => o.Id == id);
    }

    [Fact]
    public async Task Old_form_and_viewer_cannot_change_an_order()
    {
        var desk = await OpenAsync(Start());
        var id = (await desk.Orders.CreateAsync(new() { Title = "Pregled" })).Id;
        Assert.True((await desk.Orders.EditAsync(id, 1, new() { Title = "Pregled stuba" })).Ok);
        Assert.False((await desk.Orders.EditAsync(id, 1, new() { Title = "Staro" })).Ok);
        Assert.Equal("Pregled stuba", (await desk.Orders.FindAsync(id))!.Title);

        var viewer = await OpenAsync(desk.App, "gost", Roles.Viewer);
        Assert.False((await viewer.Orders.CreateAsync(new() { Title = "x" })).Ok);
        Assert.False((await viewer.Orders.CancelAsync(id, "x")).Ok);
        Assert.False((await viewer.Orders.SaveCrewAsync(0, "x", "", "", true)).Ok);
        Assert.NotNull(await viewer.Orders.FindAsync(id));
    }

    [Fact]
    public async Task Orders_and_bans_follow_a_network_with_a_new_name()
    {
        var app = Start();
        var desk = await OpenAsync(app);
        var id = (await desk.Orders.CreateAsync(new() { Title = "Rad", Element = "Z13-Z14", NeedsIsolation = true })).Id;
        Isolate(desk, "Z13-Z14");
        Assert.True((await desk.Orders.SecureAsync(id)).Ok);
        var outage = await RunningAsync(desk);

        var model = SampleGrid.Create();
        var renamed = new GridModel
        {
            Name = "Nova", NominalKv = model.NominalKv, Diagram = model.Diagram, Branches = model.Branches, Switches = model.Switches, Substations = model.Substations, Feeders = model.Feeders,
            Buses = [.. model.Buses.Select(b => b.Index == 5 ? b with { PeakKw = b.PeakKw + 10 } : b)],
        };
        var networks = new NetworkAdministration(await WebTests.SignInAsync(app, "admin", Roles.Administrator), app.Services.GetRequiredService<GridHost>(),
            app.Services.GetRequiredService<GridHandover>(), desk.Database);
        Assert.True((await networks.ImportAsync(renamed, "nova.xlsx")).Ok);
        Assert.False((await desk.Orders.ReleaseAsync(id)).Ok); // a page of the old network

        var next = await OpenAsync(app, "pera");
        Assert.Equal(outage.Id, Assert.Single(await next.Reports.RunningAsync(next.Engine.Scope)).Id);
        Assert.NotEmpty(next.Orders.Banned(id));
        Assert.True((await next.Orders.ReleaseAsync(id)).Ok);
        Assert.Empty(next.Orders.Banned(id));
    }
}
