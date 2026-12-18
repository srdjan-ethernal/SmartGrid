using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Components.Field;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Crews with a phone, through real requests.</summary>
public sealed class FieldTests : AppTest
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    private sealed record Scene(WebApplicationFactory<Program> App, GridEngine Engine, WorkOrders Dispatcher, int First, int Second)
    {
        public IDbContextFactory<DmsDb> Database => App.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
    }

    private static WorkOrders Orders(WebApplicationFactory<Program> app, AccessGuard guard)
    {
        var host = app.Services.GetRequiredService<GridHost>();
        return new(guard, host, host.Current, app.Services.GetRequiredService<WorkFeed>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
    }

    private async Task<Scene> OpenAsync()
    {
        var app = Start();
        var orders = Orders(app, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        foreach (var name in new[] { "Ekipa 1", "Ekipa 2" }) Assert.True((await orders.SaveCrewAsync(0, name, "", "", true)).Ok);
        var crews = await orders.CrewsAsync();
        return new(app, app.Services.GetRequiredService<GridHost>().Current, orders, crews.Single(c => c.Name == "Ekipa 1").Id, crews.Single(c => c.Name == "Ekipa 2").Id);
    }

    private static async Task<string> CrewMemberAsync(Scene scene, string name, int? crew)
    {
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(scene.App, name, Roles.Crew, password: password);
        await using var db = scene.Database.CreateDbContext();
        await db.Users.Where(u => u.UserName == name).ExecuteUpdateAsync(u => u.SetProperty(x => x.CrewId, crew));
        return password;
    }

    private static async Task<HttpClient> PhoneAsync(Scene scene, string name, int? crew)
    {
        var password = await CrewMemberAsync(scene, name, crew);
        var client = scene.App.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, name, password)).StatusCode);
        return client;
    }

    private static async Task<int> OrderAsync(Scene scene, int crew, OrderInput input)
    {
        var created = await scene.Dispatcher.CreateAsync(input);
        Assert.True(created.Ok, created.Message);
        Assert.True((await scene.Dispatcher.AssignAsync(created.Id, crew)).Ok);
        return created.Id;
    }

    private static string Token(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;

    /// <summary>Sends a form from the page as it is now, or as it was at an older version.</summary>
    private static async Task<(bool Ok, string Text)> DoAsync(HttpClient phone, int order, string action, int? version = null, params (string Name, string Value)[] fields)
    {
        var page = await phone.GetStringAsync($"/teren/nalozi/{order}");
        var form = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page), ["radnja"] = action,
            ["verzija"] = version?.ToString() ?? Regex.Match(page, "name=\"verzija\" value=\"([0-9]+)\"").Groups[1].Value,
        };
        foreach (var (name, value) in fields) form[name] = value;
        return await ReadAsync(await phone.PostAsync($"/teren/nalozi/{order}/radnja", new FormUrlEncodedContent(form)));
    }

    private static async Task<(bool Ok, string Text)> ReadAsync(HttpResponseMessage response)
    {
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(response.IsSuccessStatusCode, answer.GetProperty("ok").GetBoolean());
        return (response.IsSuccessStatusCode, answer.GetProperty("poruka").GetString()!);
    }

    private static async Task<JsonElement> StateAsync(HttpClient phone, int order) =>
        JsonDocument.Parse(await phone.GetStringAsync($"/teren/nalozi/{order}/stanje")).RootElement;

    private static void Isolate(GridEngine engine, string element)
    {
        foreach (var sw in GridElement.Find(engine.Model, element)!.Boundary(engine.Model))
            if (engine.Snapshot.Closed[sw]) Assert.True(engine.Operate(sw, false, "test").Ok);
        engine.Advance(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task A_crew_reaches_only_its_own_orders_and_nothing_of_the_region()
    {
        var scene = await OpenAsync();
        var mine = await OrderAsync(scene, scene.First, new() { Title = "Zamena osigurača" });
        var other = await OrderAsync(scene, scene.Second, new() { Title = "Tudji posao" });
        var phone = await PhoneAsync(scene, "pera", scene.First);

        var list = await phone.GetStringAsync("/teren");
        Assert.Contains($"/teren/nalozi/{mine}", list);
        Assert.DoesNotContain("Tudji posao", list);
        Assert.DoesNotMatch("<script[^>]+blazor", list);
        Assert.Matches("<script[^>]+teren", list);
        foreach (Match asset in Regex.Matches(list, "(?:src|href)=\"((?:teren|app)[^\"]*\\.(?:js|css))\"")) Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/" + asset.Groups[1].Value)).StatusCode);
        Assert.DoesNotContain("Tudji posao", await phone.GetStringAsync($"/teren/nalozi/{other}"));
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync($"/teren/nalozi/{other}/stanje")).StatusCode);
        Assert.False((await DoAsync(phone, mine, "nepoznato")).Ok);

        // Every page and every file of the region, whatever is added later.
        var paths = scene.App.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is null)
            .Select(e => "/" + Regex.Replace(e.RoutePattern.RawText!.TrimStart('/'), "{[^}]+}", "1")).Distinct()
            .Where(p => !p.StartsWith("/teren") && !p.StartsWith("/nalog/") && !p.Contains("/slike/")).ToList();
        Assert.Contains("/scada", paths);
        Assert.Contains("/oprema/spisak.xlsx", paths);
        Assert.Contains(paths, p => p.StartsWith("/_blazor"));
        foreach (var path in paths)
        {
            var response = await phone.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location?.OriginalString == "/teren", $"{path}: {response.StatusCode}");
        }

        // The services behind the screens refuse it too.
        var guard = await WebTests.OpenPageAsync(scene.App, "pera");
        Assert.False((await new OperatorConsole(scene.Engine, guard).OperateAsync((e, user) => e.SetTag(0, "x", user))).Ok);
        var orders = Orders(scene.App, guard);
        Assert.False((await orders.AssignAsync(mine, scene.Second)).Ok);
        Assert.False((await orders.StartAsync(mine)).Ok);
        Assert.False((await orders.CancelAsync(mine, "x")).Ok);
        Assert.False((await orders.SecureAsync(mine)).Ok);
        Assert.False((await orders.AddNoteAsync(other, "x")).Ok);

        // And nobody else gets the pages of a crew.
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(scene.App, "sef", Roles.Administrator, password: password);
        var office = scene.App.CreateClient(new() { AllowAutoRedirect = false });
        await WebTests.PostLoginAsync(office, "sef", password);
        Assert.NotEqual(HttpStatusCode.OK, (await office.GetAsync("/teren")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await office.GetAsync("/teren/stanje")).StatusCode);

        // An order taken away is gone at once.
        Assert.True((await scene.Dispatcher.AssignAsync(mine, scene.Second)).Ok);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync($"/teren/nalozi/{mine}/stanje")).StatusCode);
        Assert.False((await orders.AddNoteAsync(mine, "x")).Ok);
    }

    [Fact]
    public async Task The_crew_reports_switching_from_its_phone_and_only_the_dispatcher_confirms_it()
    {
        var app = Start();
        var s = app.Services;
        var host = s.GetRequiredService<GridHost>();
        var admin = await WebTests.SignInAsync(app, "admin2", Roles.Administrator);
        var scada = new ScadaAdministration(admin, host, s.GetRequiredService<GridStore>(), s.GetRequiredService<GridHandover>(), s.GetRequiredService<ScadaService>(), s.GetRequiredService<IDbContextFactory<DmsDb>>());
        Assert.True((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        for (var i = 0; i < 400 && host.Current.Snapshot.Live is not { Links.Count: > 0 } live | host.Current.Snapshot.Live?.Positions.Any(p => p == PositionQuality.Unknown) != false; i++)
            await Task.Delay(50);
        var engine = host.Current;
        Assert.True(engine.SetControl(true, "ana").Ok);

        // A fresh scene, because the trial runs in an engine of its own.
        var dispatcher = Orders(app, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.True((await dispatcher.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        var crew = (await dispatcher.CrewsAsync()).Single().Id;
        var scene = new Scene(app, engine, dispatcher, crew, crew);
        var id = await OrderAsync(scene, crew, new() { Title = "Zamena glave", Element = "Z14-Z15", NeedsIsolation = true });
        var phone = await PhoneAsync(scene, "pera", crew);
        var manual = (await dispatcher.FindAsync(id))!.Isolation.Select(i => engine.Model.SwitchById(i).Index).First(i => !engine.Model.Switches[i].Remote);
        var name = engine.Model.SwitchId(manual);

        Assert.True(engine.Operate(manual, false, "ana").Ok);
        var job = Assert.Single(engine.Snapshot.CrewJobs);
        var page = WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        Assert.Contains($"Isključi {name}", page);
        var mark = (await StateAsync(phone, id)).GetProperty("oznaka").GetString();

        var report = await DoAsync(phone, id, "manipulacija", null, ("stavka", job.Id.ToString()));
        Assert.True(report.Ok, report.Text);
        Assert.False((await DoAsync(phone, id, "manipulacija", null, ("stavka", job.Id.ToString()))).Ok);
        // Reported, and the phone knows that the page changed, but the switch has not moved.
        Assert.Equal("pera", Assert.Single(engine.Snapshot.CrewJobs).ReportedBy);
        Assert.True(engine.Snapshot.Closed[manual]);
        Assert.NotEqual(mark, (await StateAsync(phone, id)).GetProperty("oznaka").GetString());
        Assert.Contains("čeka potvrdu dispečera", WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}")));
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains($"Ekipa javlja: {name} isključen"));

        Assert.True(engine.ConfirmCrew(job.Id, "ana").Ok);
        Assert.False(engine.Snapshot.Closed[manual]);
        Assert.DoesNotContain("Manipulacije za ekipu", await phone.GetStringAsync($"/teren/nalozi/{id}"));
        // A step of somebody else's work is not the crew's to report.
        Assert.False((await DoAsync(phone, id, "manipulacija", null, ("stavka", "999"))).Ok);
    }

    [Fact]
    public async Task The_crew_sees_the_houses_of_the_callers_and_can_navigate_to_the_farthest()
    {
        var scene = await OpenAsync();
        var id = await OrderAsync(scene, scene.First, new() { Title = "Nema struje u ulici", Element = "Z15" });
        var phone = await PhoneAsync(scene, "pera", scene.First);
        var place = scene.Engine.Model.MapPlace(scene.Engine.Model.BusById("Z15"))!.Value;
        await using (var db = scene.Database.CreateDbContext())
        {
            db.Calls.AddRange(
                new CallRow { Scope = scene.Engine.Scope, Station = "Z15", OrderId = id, Address = "Lipa 1", MapX = place.X + 0.0008, MapY = place.Y },
                new CallRow { Scope = scene.Engine.Scope, Station = "Z15", OrderId = id, Address = "Bez mesta" },
                new CallRow { Scope = scene.Engine.Scope, Station = "Z15", OrderId = id, Address = "Lipa 9", MapX = place.X + 0.002, MapY = place.Y + 0.0005 });
            await db.SaveChangesAsync();
        }

        var page = WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        Assert.Equal(2, Regex.Matches(page, "class=\"house\"").Count);
        Assert.Contains("class=\"call-area\"", page);
        // The houses keep the numbers of the list, also when one in between has no place.
        Assert.Contains("Do najdalje kuće (3)", page);
        Assert.Contains(FormattableString.Invariant($"geo:{place.Y + 0.0005:0.000000},{place.X + 0.002:0.000000}"), page);
    }

    [Fact]
    public async Task The_crew_sees_the_program_of_a_planned_outage_on_its_phone()
    {
        var scene = await OpenAsync();
        var from = scene.Engine.Snapshot.Time.Date.AddDays(2).AddHours(8);
        var id = await OrderAsync(scene, scene.First,
            new() { Kind = OrderKind.Maintenance, Title = "Remont Z13-Z14", Element = "Z13-Z14", NeedsIsolation = true, PlannedFrom = from, PlannedTo = from.AddHours(4) });
        var phone = await PhoneAsync(scene, "pera", scene.First);
        Assert.DoesNotContain("Program isključenja", await phone.GetStringAsync($"/teren/nalozi/{id}"));

        Assert.True((await scene.Dispatcher.CalculateAsync(id)).Ok);
        var program = (await scene.Dispatcher.PlannedOfAsync(id))!.Program!;
        Assert.NotEmpty(program.Steps);
        var page = WebUtility.HtmlDecode(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        Assert.Contains("Program isključenja", page);
        Assert.Contains("još nije odobren", page);
        Assert.Contains(FieldOrderPage.StepText(program.Steps[0]), page);
        Assert.Contains(FieldOrderPage.StepText(program.Return[0]), page);
        // The switches of the steps carry their numbers on the map.
        Assert.Equal(program.Steps.Select(s => s.Switch).Distinct().Count(), Regex.Matches(page, "class=\"step-no\"").Count);
    }

    [Fact]
    public async Task The_place_of_work_is_on_a_map_with_a_way_to_navigate_there()
    {
        var scene = await OpenAsync();
        var there = await OrderAsync(scene, scene.First, new() { Title = "Zamena kablovske glave", Element = "Z14", NeedsIsolation = true });
        var nowhere = await OrderAsync(scene, scene.First, new() { Title = "Obilazak" });
        var phone = await PhoneAsync(scene, "pera", scene.First);

        var page = await phone.GetStringAsync($"/teren/nalozi/{there}");
        Assert.Contains("Mesto rada na mapi", page);
        Assert.DoesNotMatch("<script[^>]+blazor", page);
        // The sample has invented places in degrees, so the phone may open its own map application.
        var bus = scene.Engine.Model.BusById("Z14");
        var (lat, lon) = (bus.MapY ?? bus.Y, bus.MapX ?? bus.X);
        Assert.Contains(FormattableString.Invariant($"geo:{lat:0.000000},{lon:0.000000}"), page);
        // The switches that separate the place are marked, and no street map is asked for when none is set.
        var order = (await scene.Dispatcher.FindAsync(there))!;
        Assert.NotEmpty(order.Isolation);
        Assert.Equal(order.Isolation.Count, Regex.Matches(page, "class=\"around\"").Count);
        Assert.DoesNotContain("<image", page);

        Assert.DoesNotContain("Mesto rada na mapi", await phone.GetStringAsync($"/teren/nalozi/{nowhere}"));
    }

    [Fact]
    public async Task Work_without_voltage_begins_only_when_the_dispatcher_allows_it()
    {
        var scene = await OpenAsync();
        var id = await OrderAsync(scene, scene.First, new() { Title = "Zamena kabla", Element = "Z13-Z14", NeedsIsolation = true });
        var phone = await PhoneAsync(scene, "pera", scene.First);
        Assert.True((await DoAsync(phone, id, "krenuli")).Ok);
        Assert.Contains("dispečer", (await DoAsync(phone, id, "pocinjemo")).Text);
        Assert.Equal(0, await scene.Dispatcher.CountAskingAsync());
        Assert.True((await DoAsync(phone, id, "dozvola")).Ok);
        Assert.Equal(1, await scene.Dispatcher.CountAskingAsync());
        Assert.Equal("wait", (await StateAsync(phone, id)).GetProperty("mesto").GetString());
        Assert.False((await DoAsync(phone, id, "dozvola")).Ok);
        Assert.Equal(OrderStatus.EnRoute, (await scene.Dispatcher.FindAsync(id))!.Status); // asking allows nothing

        Isolate(scene.Engine, "Z13-Z14");
        Assert.False((await scene.Dispatcher.StartAsync(id)).Ok);
        Assert.True((await scene.Dispatcher.SecureAsync(id)).Ok);
        Assert.Equal("wait", (await StateAsync(phone, id)).GetProperty("mesto").GetString()); // safe, but not allowed
        Assert.True((await scene.Dispatcher.StartAsync(id)).Ok);
        Assert.Equal("allowed", (await StateAsync(phone, id)).GetProperty("mesto").GetString());
        Assert.Equal(0, await scene.Dispatcher.CountAskingAsync());

        Assert.False((await DoAsync(phone, id, "zavrsi", null, ("tekst", "Gotovo"), ("broj", "6"))).Ok); // steps
        foreach (var step in (await scene.Dispatcher.FindAsync(id))!.Steps) Assert.True((await DoAsync(phone, id, "korak", null, ("stavka", step.Id.ToString()))).Ok);
        Assert.False((await scene.Dispatcher.ReleaseAsync(id)).Ok); // people are there

        // Leaving makes the permission and the checks worthless.
        Assert.False((await DoAsync(phone, id, "prekini")).Ok);
        Assert.True((await DoAsync(phone, id, "prekini", null, ("tekst", "Nevreme"))).Ok);
        Assert.Equal("wait", (await StateAsync(phone, id)).GetProperty("mesto").GetString());
        Assert.All((await scene.Dispatcher.FindAsync(id))!.Steps, s => Assert.Null(s.DoneAt));
        Assert.True((await DoAsync(phone, id, "dozvola")).Ok);
        Assert.True((await scene.Dispatcher.StartAsync(id)).Ok);

        // The place is no longer safe. The bans do not let a command do that, so the order is moved to a live one behind their back.
        await using (var db = scene.Database.CreateDbContext())
            await db.Orders.Where(o => o.Id == id).ExecuteUpdateAsync(o => o.SetProperty(x => x.Element, "Z11-Z12"));
        var danger = await StateAsync(phone, id);
        Assert.Equal("danger", danger.GetProperty("mesto").GetString());
        Assert.Contains("napustite", danger.GetProperty("tekst").GetString());
        Assert.Contains("data-mesto=\"danger\"", await phone.GetStringAsync($"/teren/nalozi/{id}"));
    }

    [Fact]
    public async Task A_repeated_or_late_form_changes_nothing()
    {
        var scene = await OpenAsync();
        var id = await OrderAsync(scene, scene.First, new() { Title = "Pregled stuba" });
        var phone = await PhoneAsync(scene, "pera", scene.First);
        Assert.True((await DoAsync(phone, id, "pocinjemo")).Ok);
        var seen = (await scene.Dispatcher.FindAsync(id))!.Version;
        Assert.True((await DoAsync(phone, id, "materijal", seen, ("tekst", "Osigurač"), ("broj", "1,5"), ("jedinica", "kom"))).Ok);
        // The answer was lost on the way and the crew sends it again.
        Assert.False((await DoAsync(phone, id, "materijal", seen, ("tekst", "Osigurač"), ("broj", "1,5"), ("jedinica", "kom"))).Ok);
        Assert.Equal(1.5, Assert.Single((await scene.Dispatcher.FindAsync(id))!.Materials).Quantity);
        foreach (var wrong in new[] { "", "mnogo", "-3", "0", "1e9" })
            Assert.False((await DoAsync(phone, id, "materijal", null, ("tekst", "Kabl"), ("broj", wrong))).Ok);

        // Without the token of the page nothing is accepted, whoever is signed in.
        var forged = await phone.PostAsync($"/teren/nalozi/{id}/radnja", new FormUrlEncodedContent(new Dictionary<string, string> { ["radnja"] = "beleska", ["verzija"] = "1", ["tekst"] = "x" }));
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task The_cause_found_by_the_crew_goes_to_the_outage_unless_somebody_has_entered_one()
    {
        var scene = await OpenAsync();
        var branches = new[] { "Z12-Z13", "I13-I14" };
        foreach (var branch in branches) scene.Engine.InjectFault(scene.Engine.Model.BranchById(branch).Index, "test");
        var reports = scene.App.Services.GetRequiredService<OutageReports>();
        IReadOnlyList<OutageRow> outages = [];
        for (var i = 0; i < 100 && outages.Count < 2; i++)
        {
            await Task.Delay(100);
            outages = await reports.RunningAsync(scene.Engine.Scope);
        }
        Assert.Equal(2, outages.Count);
        await using (var db = scene.Database.CreateDbContext())
            await db.Outages.Where(o => o.Id == outages[1].Id).ExecuteUpdateAsync(o => o.SetProperty(x => x.Cause, OutageCause.Weather));

        var phone = await PhoneAsync(scene, "pera", scene.First);
        foreach (var outage in outages)
        {
            var id = await OrderAsync(scene, scene.First, new() { Title = "Popravka", OutageId = outage.Id });
            Assert.True((await DoAsync(phone, id, "pocinjemo")).Ok);
            Assert.False((await DoAsync(phone, id, "zavrsi", null, ("tekst", "x"), ("broj", "2"), ("uzrok", nameof(OutageCause.Planned)))).Ok);
            Assert.True((await DoAsync(phone, id, "zavrsi", null, ("tekst", "Zamenjena spojnica"), ("broj", "2"), ("uzrok", nameof(OutageCause.Animals)))).Ok);
            Assert.Contains((await scene.Dispatcher.FindAsync(id))!.Log, l => l.Text.Contains("Životinje"));
        }
        Assert.Equal(OutageCause.Animals, (await reports.FindAsync(scene.Engine.Scope, outages[0].Id))!.Cause);
        Assert.Equal(OutageCause.Weather, (await reports.FindAsync(scene.Engine.Scope, outages[1].Id))!.Cause);
    }

    [Fact]
    public async Task Photographs_are_for_the_crew_and_the_dispatcher()
    {
        var scene = await OpenAsync();
        var id = await OrderAsync(scene, scene.First, new() { Title = "Pregled stuba" });
        var phone = await PhoneAsync(scene, "pera", scene.First);
        var token = Token(await phone.GetStringAsync($"/teren/nalozi/{id}"));
        async Task<(bool Ok, string Text)> SendAsync(byte[] data)
        {
            var part = new ByteArrayContent(data);
            part.Headers.ContentType = new("image/jpeg");
            return await ReadAsync(await phone.PostAsync($"/teren/nalozi/{id}/slika", new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { part, "slika", "slika.jpg" } }));
        }
        Assert.False((await SendAsync("<script>alert(1)</script>"u8.ToArray())).Ok);
        Assert.False((await SendAsync([.. Jpeg, .. new byte[WorkOrders.MaxPhotoBytes]])).Ok);
        Assert.True((await SendAsync(Jpeg)).Ok);
        Assert.True((await SendAsync(Jpeg)).Ok); // again, because the answer was lost
        var photo = Assert.Single(await scene.Dispatcher.PhotosAsync(id));

        var path = $"/nalozi/{id}/slike/{photo.Id}";
        var response = await phone.GetAsync(path);
        Assert.Equal((HttpStatusCode.OK, "image/jpeg"), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
        Assert.Equal(Jpeg, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.NotEqual(HttpStatusCode.OK, (await (await PhoneAsync(scene, "mika", scene.Second)).GetAsync(path)).StatusCode);
        Assert.Empty(await Orders(scene.App, await WebTests.SignInAsync(scene.App, "gost", Roles.Viewer)).PhotosAsync(id));
    }

    [Fact]
    public async Task Administrator_binds_an_account_to_a_crew()
    {
        var scene = await OpenAsync();
        var administration = new UserAdministration(await WebTests.SignInAsync(scene.App, "sef", Roles.Administrator), scene.App.Services.GetRequiredService<IServiceScopeFactory>(),
            scene.App.Services.GetRequiredService<IAuditLog>());
        Assert.False((await administration.CreateAsync("pera", "Pera", Roles.Crew)).Ok);
        Assert.False((await administration.CreateAsync("pera", "Pera", Roles.Crew, 999)).Ok);
        Assert.NotNull((await administration.CreateAsync("pera", "Pera", Roles.Crew, scene.First)).Password);
        var pera = (await administration.ListAsync()).Single(u => u.UserName == "pera");
        Assert.Equal(scene.First, pera.CrewId);
        var stamp = pera.SecurityStamp;
        Assert.True((await administration.SetCrewAsync(pera.Id, scene.Second)).Ok);
        pera = (await administration.ListAsync()).Single(u => u.UserName == "pera");
        Assert.Equal(scene.Second, pera.CrewId);
        Assert.NotEqual(stamp, pera.SecurityStamp);

        // With another role the crew is forgotten, so it does not come back by itself.
        Assert.True((await administration.SetRoleAsync(pera.Id, Roles.Viewer)).Ok);
        Assert.False((await administration.SetCrewAsync(pera.Id, scene.First)).Ok);
        Assert.Null((await administration.ListAsync()).Single(u => u.UserName == "pera").CrewId);

        // Somebody without a crew sees an explanation and no orders.
        await OrderAsync(scene, scene.First, new() { Title = "Pregled stuba" });
        var page = await (await PhoneAsync(scene, "mika", null)).GetStringAsync("/teren");
        Assert.Contains("nije vezan ni za jednu ekipu", WebUtility.HtmlDecode(page));
        Assert.DoesNotContain("Pregled stuba", page);
    }

    [Fact]
    public async Task Actions_kept_on_the_phone_go_one_after_another_and_stop_when_the_centre_changed_the_order()
    {
        var scene = await OpenAsync();
        var id = await OrderAsync(scene, scene.First, new() { Kind = OrderKind.Inspection, Title = "Pregled stuba", Element = "Z14" });
        var phone = await PhoneAsync(scene, "zika", scene.First);
        var page = await phone.GetStringAsync($"/teren/nalozi/{id}");
        Assert.Matches("data-nalog=\"[0-9]+\" data-ucitano=\"[0-9]{13}\"", page);
        var version = int.Parse(Regex.Match(page, "name=\"verzija\" value=\"([0-9]+)\"").Groups[1].Value);

        // Two notes written without a signal, on the same page. The second goes with the version the first has made.
        var first = await SendAsync(phone, page, id, version, "prva");
        Assert.Equal(version + 1, first.GetProperty("verzija").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(phone, page, id, version, "stara")).StatusCode);
        var second = await SendAsync(phone, page, id, first.GetProperty("verzija").GetInt32(), "druga");

        // The dispatcher changes the order meanwhile: the next action from the phone is refused, not written over it.
        Assert.True((await scene.Dispatcher.AddNoteAsync(id, "iz centra")).Ok);
        var refused = await PostAsync(phone, page, id, second.GetProperty("verzija").GetInt32(), "treca");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var notes = (await scene.Dispatcher.FindAsync(id))!.Log.Select(l => l.Text).ToList();
        Assert.Equal(2, notes.Count(n => n.Contains("prva") || n.Contains("druga")));
        Assert.DoesNotContain(notes, n => n.Contains("treca") || n.Contains("stara"));

        var worker = await phone.GetAsync("/teren-sw.js");
        Assert.Equal(HttpStatusCode.OK, worker.StatusCode);
        Assert.Contains("teren-strane", await worker.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient phone, string page, int order, int version, string text) =>
        phone.PostAsync($"/teren/nalozi/{order}/radnja", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page), ["radnja"] = "beleska", ["verzija"] = version.ToString(), ["tekst"] = text,
        }));

    private static async Task<JsonElement> SendAsync(HttpClient phone, string page, int order, int version, string text)
    {
        var response = await PostAsync(phone, page, order, version, text);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }
}
