using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Runs the real application against a temporary database.</summary>
public sealed class WebTests : AppTest
{
    internal sealed class SignedIn(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private static readonly int Tagged = SampleGrid.Create().SwitchById("I13/I14").Index;

    internal static string NewPassword() => Guid.NewGuid().ToString("N");

    /// <summary>Creates a user and returns the guard an open page of that user would work with.</summary>
    internal static async Task<AccessGuard> SignInAsync(WebApplicationFactory<Program> app, string name, string role, bool mustChange = false, string? password = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>();
        var user = new DmsUser { UserName = name, DisplayName = name, Role = role, MustChangePassword = mustChange };
        Assert.True((await users.CreateAsync(user, password ?? NewPassword())).Succeeded);
        return await OpenPageAsync(app, name);
    }

    /// <summary>For a user who already exists.</summary>
    internal static async Task<AccessGuard> OpenPageAsync(WebApplicationFactory<Program> app, string name)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var user = (await scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>().FindByNameAsync(name))!;
        var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<DmsUser>>().CreateAsync(user);
        return new AccessGuard(new SignedIn(principal), app.Services.GetRequiredService<IServiceScopeFactory>());
    }

    private static Task<CommandResult> TagAsync(GridEngine engine, AccessGuard guard) =>
        new OperatorConsole(engine, guard).OperateAsync((e, user) => e.SetTag(Tagged, "Radovi", user));

    [Theory]
    [InlineData("/")]
    [InlineData("/alarmi")]
    [InlineData("/analiza")]
    [InlineData("/dnevnik")]
    [InlineData("/korisnici")]
    [InlineData("/smena")]
    [InlineData("/scada")]
    [InlineData("/prekidi")]
    [InlineData("/prekidi/1")]
    [InlineData("/prekidi/izvestaj.xlsx?od=2026-01-01&do=2026-01-31")]
    [InlineData("/probni-rad")]
    [InlineData("/pustanje")]
    [InlineData("/pustanje/zapisnik.xlsx")]
    [InlineData("/veze")]
    [InlineData("/veze/merna-mesta.xlsx")]
    [InlineData("/odrzavanje")]
    [InlineData("/probni-rad/izvestaj.xlsx")]
    [InlineData("/probni-rad/stanje.xlsx")]
    [InlineData("/prijave")]
    [InlineData("/nalozi")]
    [InlineData("/nalozi/novi")]
    [InlineData("/radovi")]
    [InlineData("/elektrane")]
    [InlineData("/zastita")]
    [InlineData("/mapa")]
    [InlineData("/mapa?izbor=Z13")]
    [InlineData("/prognoza")]
    [InlineData("/opterecenje")]
    [InlineData("/opterecenje/uklopno-stanje.xlsx?ukljuci=A&iskljuci=B")]
    [InlineData("/elektrane/ogranicenja.xlsx?od=2026-01-01&do=2026-01-31")]
    [InlineData("/uvoz/primer-elektrane.xlsx")]
    [InlineData("/radovi/1")]
    [InlineData("/oprema")]
    [InlineData("/oprema/1")]
    [InlineData("/oprema/nova")]
    [InlineData("/oprema/1/izmena")]
    [InlineData("/oprema/poslovi")]
    [InlineData("/oprema/uvoz")]
    [InlineData("/priprema")]
    [InlineData("/priprema/obrasci.zip")]
    [InlineData("/uvoz")]
    [InlineData("/uvoz/1")]
    [InlineData("/uvoz/1/mreza.xlsx")]
    [InlineData("/uvoz/1/izmene.xlsx")]
    [InlineData("/oprema/spisak.xlsx")]
    [InlineData("/obuka")]
    [InlineData("/obuka/vezba/1")]
    [InlineData("/obuka/priprema")]
    [InlineData("/nalog/lozinka")]
    public async Task Anonymous_visitor_is_sent_to_sign_in(string path)
    {
        var client = Start().CreateClient(new() { AllowAutoRedirect = false });
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/nalog/prijava", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task First_account_cannot_be_opened_from_another_computer()
    {
        var client = Start().CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.7");
        var page = await client.GetStringAsync("/nalog/prvi-nalog");
        Assert.DoesNotContain("<form", page);
    }

    [Theory]
    [InlineData(Roles.Viewer, false, false)]
    [InlineData(Roles.Dispatcher, true, false)]
    [InlineData(Roles.Administrator, true, true)]
    public async Task Role_decides_which_commands_work(string role, bool operate, bool simulate)
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var guard = await SignInAsync(app, "ana", role);

        Assert.Equal(operate, (await TagAsync(engine, guard)).Ok);
        Assert.Equal(operate, engine.Snapshot.Tags[Tagged] is not null);
        Assert.Equal(simulate, (await new OperatorConsole(engine, guard).SimulateAsync((e, user) => e.SetClock(false, 1, user))).Ok);
        if (operate) Assert.Contains(engine.Snapshot.Events, e => e.Source == "ana");
    }

    internal static async Task<HttpResponseMessage> PostLoginAsync(HttpClient client, string user, string password, string returnUrl = "/")
    {
        var path = "/nalog/prijava?povratak=" + Uri.EscapeDataString(returnUrl);
        var page = await client.GetStringAsync(path);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        return await client.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login", ["__RequestVerificationToken"] = token, ["Input.UserName"] = user, ["Input.Password"] = password,
        }));
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account()
    {
        var app = Start();
        var password = NewPassword();
        await SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await PostLoginAsync(client, "ana", NewPassword())).StatusCode);

        var response = await PostLoginAsync(client, "ana", password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Pokušaj ponovo za 5 minuta", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    [Theory]
    [InlineData("/alarmi", "/alarmi")]
    [InlineData("https://example.com", "/")]
    [InlineData("//example.com", "/")]
    [InlineData("/\\example.com", "/")]
    public async Task Sign_in_returns_only_to_this_application(string returnUrl, string expected)
    {
        var app = Start();
        var password = NewPassword();
        await SignInAsync(app, "ana", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        var response = await PostLoginAsync(client, "ana", password, returnUrl);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(expected, new Uri(client.BaseAddress!, response.Headers.Location!).PathAndQuery);
        Assert.Equal("localhost", new Uri(client.BaseAddress!, response.Headers.Location!).Host);
    }

    [Fact]
    public async Task Commands_are_refused_until_the_assigned_password_is_changed()
    {
        var app = Start();
        var guard = await SignInAsync(app, "ana", Roles.Dispatcher, mustChange: true);
        Assert.False((await TagAsync(app.Services.GetRequiredService<GridHost>().Current, guard)).Ok);
    }

    [Fact]
    public async Task Deactivation_stops_an_open_page_at_once()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var dispatcher = await SignInAsync(app, "ana", Roles.Dispatcher);
        var administration = new UserAdministration(await SignInAsync(app, "admin", Roles.Administrator),
            app.Services.GetRequiredService<IServiceScopeFactory>(), app.Services.GetRequiredService<GridHost>());
        Assert.True((await TagAsync(engine, dispatcher)).Ok);

        var ana = (await administration.ListAsync()).Single(u => u.UserName == "ana");
        Assert.True((await administration.SetActiveAsync(ana.Id, false)).Ok);
        Assert.False((await TagAsync(engine, dispatcher)).Ok);
    }

    [Fact]
    public async Task Last_administrator_cannot_be_removed_and_dispatcher_cannot_manage_users()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var scopes = app.Services.GetRequiredService<IServiceScopeFactory>();
        var administration = new UserAdministration(await SignInAsync(app, "admin", Roles.Administrator), scopes, host);
        var admin = (await administration.ListAsync()).Single();
        Assert.False((await administration.SetActiveAsync(admin.Id, false)).Ok);
        Assert.False((await administration.SetRoleAsync(admin.Id, Roles.Viewer)).Ok);
        Assert.False((await administration.CreateAsync("FLISR", "Neko", Roles.Viewer)).Ok);
        Assert.NotNull((await administration.CreateAsync("pera", "Pera", Roles.Viewer)).Password);

        var asDispatcher = new UserAdministration(await SignInAsync(app, "ana", Roles.Dispatcher), scopes, host);
        Assert.Empty(await asDispatcher.ListAsync());
        Assert.False((await asDispatcher.SetActiveAsync(admin.Id, false)).Ok);
    }

    [Fact]
    public async Task Grid_state_and_journal_survive_an_application_restart()
    {
        var first = Start();
        var engine = first.Services.GetRequiredService<GridHost>().Current;
        engine.SetTag(Tagged, "Radovi", "ana");
        engine.InjectFault(engine.Model.BranchById("Z12-Z13").Index, "admin");
        Assert.True(SpinWait.SpinUntil(() => engine.Snapshot.PlansPending == 0, TimeSpan.FromSeconds(20))); // calculated beside the commands
        engine.Advance(TimeSpan.FromMinutes(5));
        var history = engine.Snapshot.History.Count;
        await first.DisposeAsync();

        var second = Start();
        var restored = second.Services.GetRequiredService<GridHost>().Current;
        Assert.Equal("Radovi", restored.Snapshot.Tags[Tagged]);
        Assert.Single(restored.Snapshot.Faults);
        Assert.Equal(655, restored.Snapshot.CustomersOut);
        Assert.InRange(restored.Snapshot.History.Count, history - 2, history + 2);

        await using var db = await second.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync();
        Assert.Equal(1, await db.Events.CountAsync(e => e.Text.StartsWith("Simuliran kvar")));
        Assert.Equal(DateTimeKind.Utc, (await db.Events.FirstAsync()).RecordedAt.Kind);
    }

    private static NetworkAdministration Networks(WebApplicationFactory<Program> app, AccessGuard guard) => NetworkVersionTests.Networks(app, guard);

    [Fact]
    public async Task Approved_network_takes_over_at_once_and_after_a_restart()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var old = host.Current;
        var networks = Networks(app, await SignInAsync(app, "admin", Roles.Administrator));
        var replaced = 0;
        host.Replaced += () => replaced++;

        var large = LargeGrid.Create();
        Assert.True((await NetworkVersionTests.TakeIntoUseAsync(app, networks, large, "velika.xlsx")).Ok);
        Assert.Equal(1, replaced);
        Assert.Equal(large.Buses.Count, host.Current.Model.Buses.Count);
        Assert.NotEmpty(host.Current.Snapshot.History);
        // A page that is still open for the old network must not be able to switch anything.
        Assert.False(old.Operate(Tagged, false, "ana").Ok);

        var tagged = large.SwitchById("2B04/2B03").Index;
        Assert.True(host.Current.SetTag(tagged, "Radovi", "ana").Ok);
        await app.DisposeAsync();

        app = Start();
        host = app.Services.GetRequiredService<GridHost>();
        Assert.Equal("Radovi", host.Current.Snapshot.Tags[tagged]);
        Assert.Equal(large.Switches, host.Current.Model.Switches);
        networks = Networks(app, await SignInAsync(app, "admin2", Roles.Administrator));
        Assert.True(Assert.Single((await networks.ListAsync()).Versions).Active);

        // The ban blocks the way back until somebody removes it.
        Assert.False((await networks.ActivateAsync(null)).Ok);
        Assert.True(host.Current.SetTag(tagged, null, "ana").Ok);
        Assert.True((await networks.ActivateAsync(null)).Ok);
        Assert.Equal(SampleGrid.Name, host.Current.Model.Name);
        Assert.False(Assert.Single((await networks.ListAsync()).Versions).Active);
        Assert.True((await networks.ActivateAsync((await networks.ListAsync()).Versions[0].Id)).Ok);
        Assert.Equal(large.Buses.Count, host.Current.Model.Buses.Count);

        await app.DisposeAsync();
        app = Start();
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync();
        Assert.Equal(3, await db.Events.CountAsync(e => e.Text.StartsWith("Aktivirana mreža")));
        Assert.Equal(1, await db.Events.CountAsync(e => e.Text.StartsWith("Zabrana manipulacije na 2B04/2B03")));
        Assert.Equal(await db.History.CountAsync(), await db.History.Select(h => new { h.ModelFingerprint, h.Time }).Distinct().CountAsync());
    }

    [Fact]
    public async Task Only_an_administrator_can_replace_the_network()
    {
        var app = Start();
        var networks = Networks(app, await SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.Empty((await networks.ListAsync()).Versions);
        Assert.False((await networks.ImportAsync(LargeGrid.Create(), "x")).Ok);
        Assert.Equal(SampleGrid.Name, app.Services.GetRequiredService<GridHost>().Current.Model.Name);

        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/uvoz/aktivna.xlsx")).StatusCode);
    }

    /// <summary>Files are plain requests, and they ask the same access checks as the screens.</summary>
    [Fact]
    public async Task Files_are_given_to_the_signed_in_user_and_only_with_the_right_role()
    {
        var app = Start();
        var (admin, viewer) = (NewPassword(), NewPassword());
        await SignInAsync(app, "sefica", Roles.Administrator, password: admin);
        await SignInAsync(app, "pera", Roles.Viewer, password: viewer);

        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(client, "sefica", admin)).StatusCode);
        foreach (var path in new[] { "/veze/merna-mesta.xlsx", "/prekidi/izvestaj.xlsx?od=2026-01-01&do=2026-12-31", "/oprema/spisak.xlsx" })
        {
            var response = await client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {response.StatusCode}");
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", response.Content.Headers.ContentType?.MediaType);
        }

        // The network with other open points is only a file, and only for whoever may import it.
        const string Losses = "/opterecenje/uklopno-stanje.xlsx?ukljuci=Z17%2FI17&iskljuci=I12%2FI16";
        var proposed = SmartGrid.Import.ExcelNetwork.Import(await client.GetStreamAsync(Losses), "x").Model!;
        Assert.True(proposed.SwitchById("Z17/I17").NormallyClosed);
        Assert.False(proposed.SwitchById("I12/I16").NormallyClosed);
        Assert.True(app.Services.GetRequiredService<GridHost>().Current.Model.SwitchById("I12/I16").NormallyClosed);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(Losses.Replace("Z17%2F", "X"))).StatusCode);
        Assert.Contains("Opterećenje i gubici", System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/opterecenje")));

        var other = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(other, "pera", viewer)).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await other.GetAsync("/veze/merna-mesta.xlsx")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await other.GetAsync(Losses)).StatusCode);
    }
}
