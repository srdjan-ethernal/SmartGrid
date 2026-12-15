using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Sign-in with a code from a phone, the networks commands come from, and the sealed journal.</summary>
public sealed class SecurityTests : AppTest
{
    private static readonly int Tagged = SampleGrid.Create().SwitchById("I13/I14").Index;

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static SecurityOptions Options(params (string Key, string Value)[] settings) =>
        SecurityOptions.Read(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => KeyValuePair.Create<string, string?>("Security:" + s.Key, s.Value))).Build());

    // ---- the code from a phone (RFC 6238, as the phone computes it) ----------------------------------

    private static string Totp(string key, int stepsAhead = 0)
    {
        var bits = string.Concat(key.ToUpperInvariant().Where(c => c != ' ').Select(c => Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(c), 2).PadLeft(5, '0')));
        var secret = Enumerable.Range(0, bits.Length / 8).Select(i => Convert.ToByte(bits.Substring(i * 8, 8), 2)).ToArray();
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + stepsAhead;
        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(secret, counter);
        var offset = hash[^1] & 0xF;
        var value = (hash[offset] & 0x7F) << 24 | hash[offset + 1] << 16 | hash[offset + 2] << 8 | hash[offset + 3];
        return (value % 1_000_000).ToString("D6");
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string path, string handler, Dictionary<string, string> fields)
    {
        var page = await client.GetStringAsync(path);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        fields["_handler"] = handler;
        fields["__RequestVerificationToken"] = token;
        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    private static string Location(HttpClient client, HttpResponseMessage response) =>
        new Uri(client.BaseAddress!, response.Headers.Location!).PathAndQuery;

    [Fact]
    public async Task Dispatcher_sets_up_the_code_from_a_phone_and_then_needs_it_to_sign_in()
    {
        var app = Start(configure: b => b.UseSetting("Security:TwoFactor", "Operators"));
        var password = WebTests.NewPassword();
        await using (var scope = app.Services.CreateAsyncScope())
            Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>()
                .CreateAsync(new DmsUser { UserName = "ana", DisplayName = "Ana", Role = Roles.Dispatcher }, password)).Succeeded);

        // The password alone opens only the page where the code is set up.
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal("/", Location(client, await WebTests.PostLoginAsync(client, "ana", password)));
        var home = await client.GetAsync("/");
        Assert.Equal("/nalog/dvostruka-prijava", Location(client, home));
        Assert.Equal("/nalog/dvostruka-prijava", Location(client, await client.GetAsync("/dnevnik")));

        var setup = WebUtility.HtmlDecode(await client.GetStringAsync("/nalog/dvostruka-prijava"));
        var key = Regex.Match(setup, "<code class=\"key\">([a-z2-7 ]+)</code>").Groups[1].Value;
        Assert.True(key.Replace(" ", "").Length >= 16, setup);
        var wrong = await PostFormAsync(client, "/nalog/dvostruka-prijava", "enroll", new() { ["Input.Code"] = "000000" == Totp(key) ? "111111" : "000000" });
        Assert.Contains("Kod nije tačan", WebUtility.HtmlDecode(await wrong.Content.ReadAsStringAsync()));
        var enrolled = WebUtility.HtmlDecode(await (await PostFormAsync(client, "/nalog/dvostruka-prijava", "enroll", new() { ["Input.Code"] = Totp(key) })).Content.ReadAsStringAsync());
        Assert.Contains("Prijava u dva koraka je uključena", enrolled);
        var spares = Regex.Matches(enrolled, "<li><code>([^<]+)</code></li>").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(8, spares.Count);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);

        // Next time: the password, then the code.
        client = app.CreateClient(new() { AllowAutoRedirect = false });
        var login = await WebTests.PostLoginAsync(client, "ana", password, "/alarmi");
        Assert.Equal("/nalog/kod?povratak=%2Falarmi", Location(client, login));
        Assert.Equal("/nalog/prijava?povratak=%2F", Location(client, await client.GetAsync("/")));
        var bad = await PostFormAsync(client, "/nalog/kod?povratak=%2Falarmi", "code", new() { ["Input.Code"] = Totp(key, -20) });
        Assert.Contains("Kod nije tačan", WebUtility.HtmlDecode(await bad.Content.ReadAsStringAsync()));
        var good = await PostFormAsync(client, "/nalog/kod?povratak=%2Falarmi", "code", new() { ["Input.Code"] = Totp(key, 1) });
        Assert.Equal("/alarmi", Location(client, good));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/alarmi")).StatusCode);

        // A spare code works once.
        foreach (var expected in new[] { "/", null })
        {
            client = app.CreateClient(new() { AllowAutoRedirect = false });
            await WebTests.PostLoginAsync(client, "ana", password);
            var spare = await PostFormAsync(client, "/nalog/kod?povratak=%2F", "code", new() { ["Input.Code"] = spares[0] });
            Assert.Equal(expected, spare.Headers.Location is null ? null : Location(client, spare));
        }
        Assert.Contains(Get<GridHost>(app).Current.Snapshot.Events, e => e.Source == "ana" && e.Text == "Uključena prijava u dva koraka");
        Assert.Contains(Get<GridHost>(app).Current.Snapshot.Events, e => e.Source == "ana" && e.Text == "Prijava rezervnim kodom");
    }

    [Fact]
    public async Task Without_the_code_set_up_a_dispatcher_gives_no_command_and_an_administrator_can_reset_a_lost_phone()
    {
        var app = Start(configure: b => b.UseSetting("Security:TwoFactor", "Operators"));
        var security = Get<SecurityOptions>(app);
        var scopes = Get<IServiceScopeFactory>(app);
        await WebTests.SignInAsync(app, "admin", Roles.Administrator);
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        await WebTests.SignInAsync(app, "pera", Roles.Viewer);

        async Task<AccessGuard> GuardAsync(string name)
        {
            await using var scope = scopes.CreateAsyncScope();
            var user = (await scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>().FindByNameAsync(name))!;
            var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<DmsUser>>().CreateAsync(user);
            Assert.Equal(security.RequiresTwoFactor(user) && !user.TwoFactorEnabled, principal.HasClaim(DmsClaims.MustSetUpTwoFactor, "1"));
            return new AccessGuard(new WebTests.SignedIn(principal), scopes, security);
        }
        async Task EnableAsync(string name)
        {
            await using var scope = scopes.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>();
            var user = (await users.FindByNameAsync(name))!;
            await users.ResetAuthenticatorKeyAsync(user);
            await users.SetTwoFactorEnabledAsync(user, true);
        }

        Assert.Null((await (await GuardAsync("ana")).OperatorAsync()).User);
        Assert.NotNull(await (await GuardAsync("pera")).RequireAsync(Roles.All));
        await EnableAsync("ana");
        await EnableAsync("admin");
        Assert.NotNull((await (await GuardAsync("ana")).OperatorAsync()).User);

        var administration = new UserAdministration(await GuardAsync("admin"), scopes, Get<GridHost>(app));
        var ana = (await administration.ListAsync()).Single(u => u.UserName == "ana");
        Assert.True((await administration.ResetTwoFactorAsync(ana.Id)).Ok);
        Assert.Null((await (await GuardAsync("ana")).OperatorAsync()).User);
        Assert.False((await new UserAdministration(await GuardAsync("ana"), scopes, Get<GridHost>(app)).ResetTwoFactorAsync(ana.Id)).Ok);
    }

    // ---- networks commands may come from ----------------------------------------------------------

    [Theory]
    [InlineData("10.20.0.0/16", "10.20.3.4", true)]
    [InlineData("10.20.0.0/16", "::ffff:10.20.3.4", true)]
    [InlineData("10.20.0.0/16", "10.21.0.1", false)]
    [InlineData("10.20.0.0/16; 192.168.7.15", "192.168.7.15", true)]
    [InlineData("10.20.0.0/16, 192.168.7.15", "192.168.7.16", false)]
    [InlineData("fd00:1::/64", "fd00:1::25", true)]
    [InlineData("", "203.0.113.9", true)]
    public void Commands_come_only_from_the_listed_networks(string networks, string client, bool allowed)
    {
        var security = Options(("CommandNetworks", networks));
        Assert.Equal(allowed, security.CommandRefusal(IPAddress.Parse(client)) is null);
        Assert.Equal(networks == "", security.CommandRefusal(null) is null);
    }

    [Theory]
    [InlineData("CommandNetworks", "10.20.0.0/33")]
    [InlineData("CommandNetworks", "kontrolna sala")]
    [InlineData("Proxies", "10.0.0.0/8")]
    [InlineData("TwoFactor", "Uvek")]
    public void Wrong_security_settings_stop_the_start(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Options((key, value)));

    [Fact]
    public async Task Dispatcher_outside_the_control_room_network_sees_the_grid_but_gives_no_command()
    {
        var app = Start(configure: b => b.UseSetting("Security:CommandNetworks", "10.20.0.0/16"));
        var scopes = Get<IServiceScopeFactory>(app);
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        async Task<CommandResult> TagFromAsync(string address)
        {
            await using var scope = scopes.CreateAsyncScope();
            var user = (await scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>().FindByNameAsync("ana"))!;
            var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<DmsUser>>().CreateAsync(user);
            var guard = new AccessGuard(new WebTests.SignedIn(principal), scopes, Get<SecurityOptions>(app), new ClientAddress { Value = IPAddress.Parse(address) });
            Assert.NotNull(await guard.RequireAsync(Roles.All));
            return await new OperatorConsole(Get<GridHost>(app).Current, guard).OperateAsync((e, u) => e.SetTag(Tagged, "Radovi", u));
        }
        var refused = await TagFromAsync("192.168.1.20");
        Assert.False(refused.Ok);
        Assert.Contains("192.168.1.20", refused.Message);
        Assert.True((await TagFromAsync("10.20.4.4")).Ok);
    }

    // ---- the sealed journal -----------------------------------------------------------------------

    private static async Task<List<EventRow>> SealedAsync(DmsDb db) => await db.Events.AsNoTracking().Where(e => e.Hash != "").OrderBy(e => e.Id).ToListAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Journal_is_sealed_and_a_change_made_in_the_database_shows(bool keyed)
    {
        var app = Start(configure: b => { if (keyed) b.UseSetting("Security:JournalKey", "kljuc-dnevnika-za-probu"); });
        var host = Get<GridHost>(app);
        for (var i = 0; i < 3; i++) Assert.True(host.Current.SetTag(Tagged, $"Radovi {i}", "ana").Ok | host.Current.SetTag(Tagged, null, "ana").Ok);
        var seal = Get<JournalSeal>(app);
        Assert.Equal(keyed, seal.Keyed);
        for (var i = 0; i < 100; i++, await Task.Delay(50))
        {
            await using var db = OpenDatabase();
            if ((await SealedAsync(db)).Count >= 6) break;
        }

        await using (var db = OpenDatabase())
        {
            var rows = await SealedAsync(db);
            Assert.True(rows.Count >= 6);
            var check = await seal.VerifyAsync(db, default);
            Assert.Equal((null, rows.Count, rows[^1].Hash), (check.BrokenAt, check.Sealed, check.LastHash));

            // The database refuses to change or remove an entry, even when asked directly.
            var target = rows[2].Id;
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Events" SET "Text" = 'drugo' WHERE "Id" = {target}"""));
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "Events" WHERE "Id" = {target}"""));

            // Whoever has the power to switch that off still leaves a trace.
            var postgres = db.Database.IsNpgsql();
            await db.Database.ExecuteSqlRawAsync(postgres ? """ALTER TABLE "Events" DISABLE TRIGGER "EventsAreFinal" """ : """DROP TRIGGER "EventsAreFinal" """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Events" SET "Text" = 'Uključen I13/I14' WHERE "Id" = {target}""");
            Assert.Equal(target, (await seal.VerifyAsync(db, default)).BrokenAt);
            // Computing the code anew hides the change only without the key, which is kept apart from the database.
            var changed = await db.Events.AsNoTracking().SingleAsync(e => e.Id == target);
            var recomputed = new JournalSeal(new ConfigurationBuilder().Build()).Seal(rows[1].Hash, changed);
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Events" SET "Hash" = {recomputed} WHERE "Id" = {target}""");
            var after = await seal.VerifyAsync(db, default);
            Assert.Equal(keyed ? target : rows[3].Id, after.BrokenAt);
        }
    }
}
