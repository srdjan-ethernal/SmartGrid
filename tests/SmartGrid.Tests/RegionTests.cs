using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The centre and its regions, each with its own database.</summary>
public sealed class RegionTests : AppTest
{
    private static readonly int Tagged = SampleGrid.Create().SwitchById("I13/I14").Index;

    /// <summary>The connection of one region, which can be cut.</summary>
    private sealed class Line(WebApplicationFactory<Program> center) : DelegatingHandler(center.Server.CreateHandler())
    {
        public volatile bool Cut;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Cut ? throw new HttpRequestException("cut") : base.SendAsync(request, cancel);
    }

    private sealed record Center(WebApplicationFactory<Program> App, AccessGuard Admin)
    {
        public CenterDesk Desk(AccessGuard? guard = null) => new(guard ?? Admin, App.Services.GetRequiredService<IDbContextFactory<DmsDb>>(),
            App.Services.GetRequiredService<IAuditLog>(), TimeProvider.System);

        public async Task<string> AddAsync(string code)
        {
            var result = await Desk().AddRegionAsync(code, "Oblast " + code, "https://" + code.ToLowerInvariant() + ".test");
            Assert.True(result.Ok, result.Message);
            return result.Key!;
        }

        public async Task<RegionView> ViewAsync(string code) => (await Desk().RegionsAsync()).Single(r => r.Code == code);

        public async Task<string> UserIdAsync(string name)
        {
            await using var db = App.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext();
            return (await db.Users.SingleAsync(u => u.UserName == name)).Id;
        }
    }

    private async Task<Center> StartCenterAsync()
    {
        var app = Start("center", b => b.UseSetting("Node:Role", "Center"));
        return new(app, await WebTests.SignInAsync(app, "sefica", Roles.Administrator));
    }

    private (WebApplicationFactory<Program> App, Line Line) StartRegion(Center center, string code, string key, string? database = null)
    {
        var line = new Line(center.App);
        return (Start(database ?? code, b => b.UseSetting("Region:Code", code).UseSetting("Region:Center", "http://localhost").UseSetting("Region:Key", key)
            .ConfigureTestServices(s => s.AddHttpClient(RegionLink.Client).ConfigurePrimaryHttpMessageHandler(() => line).SetHandlerLifetime(Timeout.InfiniteTimeSpan))), line);
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await condition()) return;
            await Task.Delay(100);
        }
        Assert.Fail("It did not happen in 30 s.");
    }

    private static Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private static async Task<DmsUser?> CopyAsync(WebApplicationFactory<Program> region, string name)
    {
        await using var db = region.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext();
        return await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.UserName == name);
    }

    private static GridEngine Engine(WebApplicationFactory<Program> region) => region.Services.GetRequiredService<GridHost>().Current;

    private static Task<CommandResult> TagAsync(WebApplicationFactory<Program> region, AccessGuard guard) =>
        new OperatorConsole(Engine(region), guard).OperateAsync((e, user) => e.SetTag(Tagged, "Radovi", user));

    [Fact]
    public async Task Rights_given_in_the_centre_hold_only_in_that_region()
    {
        var center = await StartCenterAsync();
        var (ns, _) = StartRegion(center, "NS", await center.AddAsync("NS"));
        var (kg, _) = StartRegion(center, "KG", await center.AddAsync("KG"));
        var password = Guid.NewGuid().ToString("N");
        await WebTests.SignInAsync(center.App, "ana", Roles.RegionsOnly, password: password);
        var ana = await center.UserIdAsync("ana");
        Assert.True((await center.Desk().SetAccessAsync(ana, "NS", Roles.Dispatcher)).Ok);
        Assert.True((await center.Desk().SetAccessAsync(ana, "KG", Roles.Viewer)).Ok);
        await UntilAsync(async () => await CopyAsync(ns, "ana") is not null && await CopyAsync(kg, "ana") is not null);
        Assert.Null(await CopyAsync(ns, "sefica"));

        var inNs = await WebTests.OpenPageAsync(ns, "ana");
        var inKg = await WebTests.OpenPageAsync(kg, "ana");
        Assert.True((await TagAsync(ns, inNs)).Ok);
        Assert.False((await TagAsync(kg, inKg)).Ok);
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(ns.CreateClient(new() { AllowAutoRedirect = false }), "ana", password)).StatusCode);

        // Another role ends what is open and starts to hold at the next sign-in.
        Assert.True((await center.Desk().SetAccessAsync(ana, "KG", Roles.Dispatcher)).Ok);
        await UntilAsync(async () => (await CopyAsync(kg, "ana"))!.Role == Roles.Dispatcher);
        Assert.Null(await inKg.RequireAsync(Roles.All));
        Assert.True((await TagAsync(kg, await WebTests.OpenPageAsync(kg, "ana"))).Ok);

        Assert.True((await center.Desk().SetAccessAsync(ana, "NS", "")).Ok);
        await UntilAsync(async () => !(await CopyAsync(ns, "ana"))!.Active);
        Assert.False((await TagAsync(ns, inNs)).Ok);
        Assert.Null((await CopyAsync(ns, "ana"))!.PasswordHash);

        // Leaving the company ends everything.
        var accounts = new UserAdministration(center.Admin, center.App.Services.GetRequiredService<IServiceScopeFactory>(), center.App.Services.GetRequiredService<IAuditLog>(), center.App.Services.GetRequiredService<NodeOptions>());
        Assert.True((await accounts.SetActiveAsync(ana, false)).Ok);
        await UntilAsync(async () => !(await CopyAsync(kg, "ana"))!.Active);
    }

    [Fact]
    public async Task Region_works_without_the_centre_and_then_sends_everything_once()
    {
        var center = await StartCenterAsync();
        var (region, line) = StartRegion(center, "NS", await center.AddAsync("NS"));
        await WebTests.SignInAsync(center.App, "ana", Roles.RegionsOnly);
        await center.Desk().SetAccessAsync(await center.UserIdAsync("ana"), "NS", Roles.Dispatcher);
        await UntilAsync(async () => await CopyAsync(region, "ana") is not null);
        await UntilAsync(async () => (await center.ViewAsync("NS")).Status is { Stations: > 0, Customers: > 0 });

        line.Cut = true;
        var link = region.Services.GetRequiredService<RegionLink>();
        await UntilAsync(() => link.AwaySince is not null);
        var ana = await WebTests.OpenPageAsync(region, "ana");
        for (var i = 0; i < 700; i++) Engine(region).Audit("proba", $"Zapis {i}");
        Assert.True((await TagAsync(region, ana)).Ok);
        Engine(region).InjectFault(Engine(region).Model.BranchById("Z12-Z13").Index, "test");
        await UntilAsync(() => Engine(region).Snapshot.CustomersOut > 0);

        line.Cut = false;
        await UntilAsync(() => link.AwaySince is null);
        await UntilAsync(async () => (await center.ViewAsync("NS")).Status!.Faults == 1);
        async Task<List<string>> ReceivedAsync()
        {
            await using var db = center.App.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext();
            return await db.RegionEvents.Where(e => e.Region == "NS" && e.Source == "proba").OrderBy(e => e.SourceId).Select(e => e.Text).ToListAsync();
        }
        await UntilAsync(async () => (await ReceivedAsync()).Count >= 700);
        Assert.Equal(Enumerable.Range(0, 700).Select(i => $"Zapis {i}"), await ReceivedAsync());

        // After a restart it goes on where it stopped.
        await region.DisposeAsync();
        var (again, _) = StartRegion(center, "NS", (await center.Desk().NewKeyAsync("NS")).Key!);
        Engine(again).Audit("proba", "Posle ponovnog pokretanja");
        await UntilAsync(async () => (await ReceivedAsync()).Contains("Posle ponovnog pokretanja"));
        Assert.Equal(701, (await ReceivedAsync()).Count);
    }

    [Fact]
    public async Task One_region_down_does_not_touch_the_others()
    {
        var center = await StartCenterAsync();
        var codes = new[] { "BG", "NS", "KG", "NI", "KV" };
        var regions = new List<WebApplicationFactory<Program>>();
        foreach (var code in codes) regions.Add(StartRegion(center, code, await center.AddAsync(code)).App);
        await UntilAsync(async () => (await center.Desk().RegionsAsync()).All(r => r.Online));
        Engine(regions[1]).InjectFault(Engine(regions[1]).Model.BranchById("Z12-Z13").Index, "test");
        await UntilAsync(async () => (await center.ViewAsync("NS")).Status!.CustomersOut > 0);
        Assert.Equal(0, (await center.ViewAsync("KG")).Status!.CustomersOut);

        await regions[0].DisposeAsync();
        await UntilAsync(async () => !(await center.ViewAsync("BG")).Online);
        Assert.Equal(4, (await center.Desk().RegionsAsync()).Count(r => r.Online));
        Assert.NotNull((await center.ViewAsync("BG")).Status);
        foreach (var region in regions.Skip(1)) Assert.True((await TagAsync(region, await WebTests.SignInAsync(region, "lokalni", Roles.Dispatcher))).Ok);
    }

    [Fact]
    public async Task Centre_refuses_a_wrong_key_and_a_second_server()
    {
        var center = await StartCenterAsync();
        var key = await center.AddAsync("NS");
        var client = center.App.CreateClient();
        async Task<HttpStatusCode> SendAsync(string? code, string? sent, Guid instance)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Exchange.Path) { Content = JsonContent.Create(new RegionReport(instance, new(), [], null)) };
            if (code is not null) request.Headers.Add(Exchange.CodeHeader, code);
            if (sent is not null) request.Headers.Add(Exchange.KeyHeader, sent);
            var response = await client.SendAsync(request);
            return response.StatusCode;
        }
        var instance = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(null, null, instance));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync("NS", new string('0', 64), instance));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync("KG", key, instance));
        Assert.Equal(HttpStatusCode.OK, await SendAsync("NS", key, instance));
        Assert.Equal(HttpStatusCode.Conflict, await SendAsync("NS", key, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.OK, await SendAsync("NS", key, instance));
        Assert.True((await center.Desk().SetRegionActiveAsync("NS", false)).Ok);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync("NS", key, instance));
    }

    [Fact]
    public async Task Local_account_is_never_replaced_and_a_central_one_cannot_be_changed_in_the_region()
    {
        var center = await StartCenterAsync();
        var (region, line) = StartRegion(center, "NS", await center.AddAsync("NS"));
        var local = await WebTests.SignInAsync(region, "ana", Roles.Administrator);
        foreach (var name in new[] { "ana", "marko", "nova" })
        {
            await WebTests.SignInAsync(center.App, name, Roles.RegionsOnly, mustChange: name == "nova");
            await center.Desk().SetAccessAsync(await center.UserIdAsync(name), "NS", Roles.Dispatcher);
        }
        await UntilAsync(async () => await CopyAsync(region, "marko") is not null);
        await UntilAsync(async () => (await center.ViewAsync("NS")).Status!.NameConflicts.Contains("ana"));
        Assert.Equal((false, Roles.Administrator), ((await CopyAsync(region, "ana"))!.Central, (await CopyAsync(region, "ana"))!.Role));
        // The first password is known to the administrator, so it opens nothing until it is replaced.
        Assert.Equal((false, null), ((await CopyAsync(region, "nova"))!.Active, (await CopyAsync(region, "nova"))!.PasswordHash));

        var accounts = new UserAdministration(local, region.Services.GetRequiredService<IServiceScopeFactory>(), region.Services.GetRequiredService<IAuditLog>());
        var marko = (await CopyAsync(region, "marko"))!;
        Assert.False((await accounts.SetRoleAsync(marko.Id, Roles.Administrator)).Ok);
        Assert.False((await accounts.ResetPasswordAsync(marko.Id)).Ok);
        Assert.Equal(Roles.Dispatcher, (await CopyAsync(region, "marko"))!.Role);
    }

    [Fact]
    public async Task Everybody_in_the_centre_sees_only_what_they_may()
    {
        var center = await StartCenterAsync();
        await center.AddAsync("NS");
        await center.AddAsync("KG");
        var ana = await WebTests.SignInAsync(center.App, "ana", Roles.RegionsOnly);
        var viewer = await WebTests.SignInAsync(center.App, "pera", Roles.Viewer);
        await center.Desk().SetAccessAsync(await center.UserIdAsync("ana"), "NS", Roles.Viewer);

        Assert.Equal(["NS"], (await center.Desk(ana).RegionsAsync()).Select(r => r.Code));
        Assert.Equal(2, (await center.Desk(viewer).RegionsAsync()).Count);
        Assert.Empty((await center.Desk(ana).JournalAsync(null, "", true, 0)).Rows);
        Assert.Contains((await center.Desk(viewer).JournalAsync(null, "ana", true, 0)).Rows, e => e.Text.Contains("NS"));
        foreach (var guard in new[] { ana, viewer })
        {
            Assert.Empty(await center.Desk(guard).AccountsAsync());
            Assert.False((await center.Desk(guard).AddRegionAsync("BG", "Beograd", "https://bg.test")).Ok);
            Assert.False((await center.Desk(guard).NewKeyAsync("NS")).Ok);
            Assert.False((await center.Desk(guard).SetAccessAsync(await center.UserIdAsync("ana"), "KG", Roles.Administrator)).Ok);
        }
        Assert.False((await center.Desk().AddRegionAsync("ns", "Novi Sad", "https://ns.test")).Ok);
        Assert.False((await center.Desk().AddRegionAsync("BG", "Beograd", "javascript:alert(1)")).Ok);
    }

    [Fact]
    public async Task Pages_of_the_centre_and_of_a_region_do_not_mix()
    {
        async Task<HttpClient> SignedInAsync(WebApplicationFactory<Program> app)
        {
            var password = Guid.NewGuid().ToString("N");
            await WebTests.SignInAsync(app, "vesna", Roles.Administrator, password: password);
            var client = app.CreateClient(new() { AllowAutoRedirect = false });
            Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "vesna", password)).StatusCode);
            return client;
        }
        var center = await SignedInAsync(Start("center", b => b.UseSetting("Node:Role", "Center")));
        var region = await SignedInAsync(Start());
        Assert.Equal("/centar", (await center.GetAsync("/")).Headers.Location?.ToString());
        foreach (var path in new[] { "/centar", "/centar/dnevnik", "/centar/korisnici", "/centar/podesavanje" })
        {
            Assert.Equal(HttpStatusCode.OK, (await center.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await region.GetAsync(path)).StatusCode);
        }
        foreach (var path in new[] { "/alarmi", "/scada", "/nalozi", "/smena", "/oprema/spisak.xlsx", "/korisnici" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await center.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await region.GetAsync(path)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, (await center.GetAsync("/nalog/lozinka")).StatusCode);
        Assert.False((await region.PostAsync(Exchange.Path, JsonContent.Create(new { }))).IsSuccessStatusCode);
    }

    [Theory]
    [InlineData("NS", "http://centar.firma.rs", "k", false)]
    [InlineData("NS", "https://centar.firma.rs", "k", true)]
    [InlineData("NS", "http://localhost:5340", "k", true)]
    [InlineData("NS", "https://centar.firma.rs", "", false)]
    [InlineData("", "https://centar.firma.rs", "k", false)]
    [InlineData("ns", "", "", false)]
    [InlineData("NS", "", "", true)]
    [InlineData("", "", "", true)]
    public void Wrong_settings_stop_the_start(string code, string center, string key, bool right)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Region:Code"] = code, ["Region:Center"] = center, ["Region:Key"] = key }).Build();
        if (right) NodeOptions.Read(configuration);
        else Assert.Throws<InvalidOperationException>(() => NodeOptions.Read(configuration));
    }

    private static DutyDesk Duty(WebApplicationFactory<Program> app, AccessGuard guard) =>
        new(guard, app.Services.GetRequiredService<DutyRoster>(), app.Services.GetRequiredService<GridHost>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());

    [Fact]
    public async Task Only_the_dispatcher_on_duty_gives_commands()
    {
        var app = Start();
        var (ana, marko) = (await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), await WebTests.SignInAsync(app, "marko", Roles.Dispatcher));
        var (admin, viewer) = (await WebTests.SignInAsync(app, "vesna", Roles.Administrator), await WebTests.SignInAsync(app, "pera", Roles.Viewer));
        // Nothing changes for those who do not use shifts.
        Assert.True((await TagAsync(app, marko)).Ok);

        Assert.False((await Duty(app, ana).RequireAsync(true)).Ok);
        Assert.True((await Duty(app, admin).RequireAsync(true)).Ok);
        Assert.Contains("smeni", (await TagAsync(app, ana)).Message);
        Assert.False((await TagAsync(app, admin)).Ok);
        Assert.False((await Duty(app, viewer).StartAsync()).Ok);
        Assert.True((await Duty(app, ana).StartAsync()).Ok);
        Assert.True((await TagAsync(app, ana)).Ok);
        Assert.False((await TagAsync(app, marko)).Ok);

        // The duty goes over only when the other one accepts.
        Assert.False((await Duty(app, ana).OfferAsync(" ")).Ok);
        Assert.True((await Duty(app, ana).OfferAsync("Radovi kod I13")).Ok);
        Assert.True((await TagAsync(app, ana)).Ok);
        var roster = app.Services.GetRequiredService<DutyRoster>();
        var offer = roster.State.Offer!.Id;
        Assert.False((await Duty(app, marko).StartAsync()).Ok);
        Assert.False((await Duty(app, ana).AcceptAsync(offer)).Ok);
        Assert.False((await Duty(app, marko).WithdrawAsync(offer)).Ok);
        Assert.True((await Duty(app, marko).AcceptAsync(offer)).Ok);
        Assert.False((await Duty(app, marko).AcceptAsync(offer)).Ok);
        Assert.True((await TagAsync(app, marko)).Ok);
        Assert.False((await TagAsync(app, ana)).Ok);
        Assert.Equal("marko", Assert.Single(roster.State.OnDuty).UserName);

        var handover = Assert.Single(await Duty(app, ana).HistoryAsync(10));
        Assert.Equal(("ana", "marko", "Radovi kod I13"), (handover.FromUser, handover.AcceptedBy, handover.Note));
        var bans = JsonSerializer.Deserialize<List<HandoverSection>>(handover.StateJson)!.Single(s => s.Title == "Zabrane manipulacije");
        Assert.Equal("I13/I14: Radovi", Assert.Single(bans.Lines));

        // A colleague may join and leave, but somebody has to stay.
        Assert.False((await Duty(app, marko).LeaveAsync()).Ok);
        Assert.True((await Duty(app, ana).StartAsync()).Ok);
        Assert.True((await Duty(app, marko).LeaveAsync()).Ok);

        Assert.False((await Duty(app, marko).TakeWithoutHandoverAsync("")).Ok);
        Assert.True((await Duty(app, marko).TakeWithoutHandoverAsync("Pozlilo joj je")).Ok);
        Assert.False((await TagAsync(app, ana)).Ok);

        // The roster survives a restart.
        await app.DisposeAsync();
        app = Start();
        Assert.Equal("marko", Assert.Single(app.Services.GetRequiredService<DutyRoster>().State.OnDuty).UserName);
        Assert.False((await TagAsync(app, await WebTests.OpenPageAsync(app, "ana"))).Ok);
        Assert.True((await TagAsync(app, await WebTests.OpenPageAsync(app, "marko"))).Ok);
    }

    [Fact]
    public async Task Anyone_who_may_operate_can_stop_the_control_off_duty()
    {
        var app = Start();
        await Duty(app, await WebTests.SignInAsync(app, "vesna", Roles.Administrator)).RequireAsync(true);
        var ana = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        Assert.Null((await ana.OperatorAsync()).User);
        Assert.NotNull((await ana.OperatorAsync(offDuty: true)).User);
        Assert.Null((await (await WebTests.SignInAsync(app, "pera", Roles.Viewer)).OperatorAsync(offDuty: true)).User);
    }

    [PostgresFact]
    public void Second_server_without_standby_on_the_same_database_does_not_start()
    {
        Start();
        var failure = Assert.ThrowsAny<Exception>(() => Start(configure: b => b.UseSetting("Failover:Standby", "false")));
        Assert.Contains("Another server", failure.ToString());
    }

    // ---- outages, orders and equipment in the centre ------------------------------------------------------

    private static CenterWork Work(Center center, AccessGuard? guard = null) =>
        new(center.Desk(guard), center.App.Services.GetRequiredService<IDbContextFactory<DmsDb>>());

    private static async Task<OutageRow> RegionOutageAsync(WebApplicationFactory<Program> region)
    {
        var reports = region.Services.GetRequiredService<OutageReports>();
        OutageRow? outage = null;
        await UntilAsync(async () => (outage = (await reports.RunningAsync(Engine(region).Scope)).FirstOrDefault()) is not null);
        return outage!;
    }

    [Fact]
    public async Task Outages_orders_and_equipment_reach_the_centre()
    {
        var center = await StartCenterAsync();
        var (ns, line) = StartRegion(center, "NS", await center.AddAsync("NS"));
        var engine = Engine(ns);
        engine.InjectFault(engine.Model.BranchById("Z12-Z13").Index, "test");
        var outage = await RegionOutageAsync(ns);
        var work = Work(center);
        await UntilAsync(async () => (await work.RunningAsync()).Any(o => o.Outage.Key == outage.Key && o.Outage.CustomersOut > 0));
        var copy = (await work.RunningAsync()).Single(o => o.Outage.Key == outage.Key);
        Assert.Equal(("NS", outage.Id, engine.Scope), (copy.Region.Code, copy.Outage.SourceId, copy.Outage.Scope));

        // A change made while the centre is away arrives when it answers again.
        line.Cut = true;
        var feed = ns.Services.GetRequiredService<WorkFeed>();
        var host = ns.Services.GetRequiredService<GridHost>();
        var desk = new OutageDesk(await WebTests.SignInAsync(ns, "ana", Roles.Dispatcher), host, engine, feed, ns.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
        Assert.True((await desk.DescribeAsync(outage.Id, OutageCause.Weather, true, null, "Lična napomena")).Ok);
        await using (var db = ns.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext())
        {
            var now = engine.Snapshot.Time;
            db.Orders.Add(new OrderRow
            {
                Scope = engine.Scope, Kind = OrderKind.Repair, Priority = OrderPriority.Urgent, Title = "Zamena spojnice", Description = "Ključ kod komšije Petrovića",
                Element = "Z12-Z13", PlannedTo = now.AddHours(-1), CreatedAt = now.AddHours(-3), CreatedBy = "ana",
            });
            await db.SaveChangesAsync();
        }
        feed.Notify();
        await Task.Delay(500);
        Assert.Equal(OutageCause.Unknown, (await work.RunningAsync()).Single(o => o.Outage.Key == outage.Key).Outage.Cause);
        line.Cut = false;
        await UntilAsync(async () => (await work.RunningAsync()).Single(o => o.Outage.Key == outage.Key).Outage.Cause == OutageCause.Weather);
        await UntilAsync(async () => (await work.OrdersAsync()).Count == 1);
        var order = Assert.Single(await work.OrdersAsync());
        Assert.Equal(("Zamena spojnice", OrderPriority.Urgent, true), (order.Order.Title, order.Order.Priority, order.Late));
        await using (var db = center.App.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext())
        {
            var stored = await db.CenterOutages.SingleAsync();
            Assert.True(stored.ForceMajeure);
            Assert.DoesNotContain("Petrović", System.Text.Json.JsonSerializer.Serialize(await db.CenterOrders.SingleAsync()));
        }

        // Reliability of the whole distribution, counted with the region's customers and the region's time.
        engine.Advance(TimeSpan.FromMinutes(10));
        var today = DateOnly.FromDateTime(engine.Snapshot.Time);
        await UntilAsync(async () => (await work.ReliabilityAsync(today.AddDays(-1), today.AddDays(1))).Total!.Figures.CustomerMinutes > 0);
        var report = await work.ReliabilityAsync(today.AddDays(-1), today.AddDays(1));
        var region = Assert.Single(report.Regions);
        Assert.Equal((engine.Model.TotalCustomers, 1), (region.Figures.TotalCustomers, region.Count));
        Assert.Equal(region.Figures.Saidi, report.Total!.Figures.Saidi, 6);
        Assert.NotEmpty(CenterWork.Export(report));

        // The same report as a file, for a signed-in user of the centre.
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(center.App, "pera", Roles.Viewer, password: password);
        var client = center.App.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "pera", password)).StatusCode);
        var file = await client.GetAsync($"/centar/prekidi/izvestaj.xlsx?od={today.AddDays(-1):yyyy-MM-dd}&do={today.AddDays(1):yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await center.App.CreateClient(new() { AllowAutoRedirect = false }).GetAsync("/centar/prekidi/izvestaj.xlsx?od=2026-01-01&do=2026-01-02")).StatusCode);

        var status = (await center.ViewAsync("NS")).Status!;
        Assert.Equal(engine.Scope, status.Scope);
        Assert.NotNull(status.Assets);
    }

    /// <summary>A database made from an older copy knows nothing of them, so nobody would ever end them in the centre.</summary>
    [Fact]
    public async Task Outages_and_orders_that_a_restored_region_no_longer_has_do_not_stay_open_in_the_centre()
    {
        var center = await StartCenterAsync();
        var key = await center.AddAsync("NS");
        var (ns, _) = StartRegion(center, "NS", key);
        var engine = Engine(ns);
        engine.InjectFault(engine.Model.BranchById("Z12-Z13").Index, "test");
        await RegionOutageAsync(ns);
        await using (var db = ns.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContext())
        {
            db.Orders.Add(new OrderRow { Scope = engine.Scope, Title = "Zamena spojnice", CreatedAt = engine.Snapshot.Time, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }
        ns.Services.GetRequiredService<WorkFeed>().Notify();
        var work = Work(center);
        await UntilAsync(async () => (await work.RunningAsync()).Count > 0 && (await work.OrdersAsync()).Count == 1);
        ns.Dispose();

        StartRegion(center, "NS", key, database: "older");
        await UntilAsync(async () => (await work.RunningAsync()).Count == 0 && (await work.OrdersAsync()).Count == 0);
    }

    [Fact]
    public async Task The_centre_shows_outages_only_of_the_regions_one_may_see()
    {
        var center = await StartCenterAsync();
        var (ns, _) = StartRegion(center, "NS", await center.AddAsync("NS"));
        var (kg, _) = StartRegion(center, "KG", await center.AddAsync("KG"));
        foreach (var region in new[] { ns, kg }) Engine(region).InjectFault(Engine(region).Model.BranchById("Z12-Z13").Index, "test");
        var all = Work(center);
        await UntilAsync(async () => (await all.RunningAsync()).Select(o => o.Region.Code).Distinct().Count() == 2);

        await WebTests.SignInAsync(center.App, "ana", Roles.RegionsOnly);
        Assert.True((await center.Desk().SetAccessAsync(await center.UserIdAsync("ana"), "KG", Roles.Dispatcher)).Ok);
        var ana = Work(center, await WebTests.OpenPageAsync(center.App, "ana"));
        Assert.Equal(["KG"], (await ana.RunningAsync()).Select(o => o.Region.Code).Distinct());
        var today = DateOnly.FromDateTime(DateTime.Today);
        Assert.Equal(["KG"], (await ana.ReliabilityAsync(today.AddDays(-2), today.AddDays(2))).Regions.Select(r => r.Region.Code));
    }
}
