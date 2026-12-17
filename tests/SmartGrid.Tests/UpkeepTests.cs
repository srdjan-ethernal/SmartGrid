using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Tests;

/// <summary>Backups that can really be restored, terms for keeping data about people, and encrypted access.</summary>
public sealed class UpkeepTests : AppTest
{
    private readonly string _copies = Directory.CreateTempSubdirectory("dms-copies-").FullName;

    protected override void Cleanup() => Directory.Delete(_copies, recursive: true);

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    /// <summary>Copies are made only when the test asks for one. On a slow computer the first scheduled one would get in its way.</summary>
    private WebApplicationFactory<Program> StartWithCopies(string database = "test", params (string Key, string Value)[] settings) => Start(database, b =>
    {
        b.UseSetting("Backup:Folder", _copies);
        foreach (var (key, value) in settings) b.UseSetting(key, value);
        b.ConfigureServices(s => Assert.True(s.Remove(s.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory?.Method.ReturnType == typeof(UpkeepService)))));
    });

    private async Task<int> RestoreAsync(string file, string database, TextWriter? output = null)
    {
        await using var db = OpenDatabase(database);
        return await BackupRestore.RunAsync(Path.Combine(_copies, file), Server is not null, db.Database.GetConnectionString()!, output ?? TextWriter.Null);
    }

    private static async Task SeedAsync(WebApplicationFactory<Program> app)
    {
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        Get<GridHost>(app).Audit("ana", "Zapis pre kopije");
        await Get<GridHost>(app).SaveGate.WaitAsync();
        try { await Get<GridStore>(app).SaveAsync(Get<GridHost>(app).Current.PrepareSave(), default); }
        finally { Get<GridHost>(app).SaveGate.Release(); }
        await using var db = await Get<IDbContextFactory<DmsDb>>(app).CreateDbContextAsync();
        var order = new OrderRow { Scope = "x", Title = "Zamena osigurača, čćžšđ", CreatedAt = GridStore.Now };
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        db.OrderPhotos.Add(new() { OrderId = order.Id, Time = GridStore.Now, User = "ana", ContentType = "image/png", Hash = "1", Data = [1, 2, 0, 255] });
        db.Calls.Add(new() { Scope = "x", Station = "Z13", Caller = "Petar", ReceivedAt = GridStore.Now });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Database_made_from_a_copy_works_like_the_one_it_was_made_from()
    {
        var app = StartWithCopies();
        await SeedAsync(app);
        var old = new Dictionary<string, string>();
        await using (var db = OpenDatabase())
        {
            db.Settings.Add(new() { Key = SettingRow.Instance, Value = Guid.NewGuid().ToString() });
            await db.SaveChangesAsync();
            old = await db.Settings.ToDictionaryAsync(s => s.Key, s => s.Value);
        }
        var (copy, error) = await Get<Backups>(app).RunAsync("Proba", default);
        Assert.Null(error);
        Assert.True(copy!.Restored, copy.Check);
        Assert.NotNull(copy.JournalHash);
        Assert.Equal((1L, 1L, 1L), (copy.Rows["Orders"], copy.Rows["OrderPhotos"], copy.Rows["AspNetUsers"]));
        // Written after the copy, so it is not in it.
        await using (var db = OpenDatabase())
        {
            db.Orders.Add(new() { Scope = "x", Title = "Posle kopije", CreatedAt = GridStore.Now });
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await RestoreAsync(copy.File, "restored"));
        var restored = Start("restored");
        await using (var db = OpenDatabase("restored"))
        {
            Assert.Equal("Zamena osigurača, čćžšđ", (await db.Orders.SingleAsync()).Title);
            Assert.Equal([1, 2, 0, 255], (await db.OrderPhotos.SingleAsync()).Data);
            Assert.Contains(await db.Events.ToListAsync(), e => e.Text == "Zapis pre kopije");
            Assert.Null((await Get<JournalSeal>(restored).VerifyAsync(db, default)).BrokenAt);
            // The centre must not take its new entries for old ones.
            Assert.NotEqual(old[SettingRow.Instance], (await db.Settings.FindAsync(SettingRow.Instance))!.Value);
            // Counters go on from where they were.
            db.Orders.Add(new() { Scope = "x", Title = "Novi", CreatedAt = GridStore.Now });
            await db.SaveChangesAsync();
        }
        Assert.Contains(Get<GridHost>(restored).Current.Snapshot.Events, e => e.Text.Contains("vraćena iz kopije"));

        // The warning stays until an administrator confirms it.
        var state = Get<UpkeepState>(restored);
        Assert.Equal(copy.File, state.Restored!.File);
        var dispatcher = Desk(restored, await WebTests.OpenPageAsync(restored, "ana"));
        Assert.False((await dispatcher.ConfirmRestoredAsync()).Ok);
        Assert.NotNull(state.Restored);
        Assert.True((await Desk(restored, await WebTests.SignInAsync(restored, "admin", Roles.Administrator)).ConfirmRestoredAsync()).Ok);
        Assert.Null(state.Restored);
        state.Load();
        Assert.Null(state.Restored);
    }

    private static UpkeepDesk Desk(WebApplicationFactory<Program> app, AccessGuard guard) =>
        new(guard, Get<Backups>(app), Get<UpkeepState>(app), Get<IAuditLog>(app), Get<IHostApplicationLifetime>(app), Microsoft.Extensions.Logging.Abstractions.NullLogger<UpkeepDesk>.Instance,
            app.Services.GetService<Retention>());

    [Fact]
    public async Task Copy_is_never_restored_over_existing_data_and_not_at_all_when_it_was_changed()
    {
        var app = StartWithCopies();
        await SeedAsync(app);
        var copy = (await Get<Backups>(app).RunAsync("Proba", default)).Copy!;
        var file = Path.Combine(_copies, copy.File);

        // The application still works with this database, also when it has nothing to read or write just now.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var said = new StringWriter();
        Assert.Equal(1, await RestoreAsync(copy.File, "test", said));
        Assert.Contains(Server is null ? "još radi" : "nije prazna", said.ToString());
        app.Dispose();
        if (Server is null)
        {
            // Stopped: the old database is put aside, with everything in it.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Assert.Equal(0, await RestoreAsync(copy.File, "test"));
            await using var db = OpenDatabase();
            Assert.Single(Directory.GetFiles(Path.GetDirectoryName(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource)!, "test-pre-vracanja-*.db"));
            Assert.Single(await db.Orders.ToListAsync());
        }

        var bytes = await File.ReadAllBytesAsync(file);
        bytes[bytes.Length / 2] ^= 1;
        await File.WriteAllBytesAsync(file, bytes);
        said = new();
        Assert.Equal(1, await RestoreAsync(copy.File, "other", said));
        Assert.Contains("kontrolni zbir", said.ToString());
        File.Delete(Backups.InfoFile(file));
        said = new();
        Assert.Equal(1, await RestoreAsync(copy.File, "other", said));
        Assert.Contains("kontrolnog zapisa", said.ToString());
    }

    [Fact]
    public void Daily_copy_is_due_once_and_also_after_the_server_was_off()
    {
        var options = new BackupOptions("x", new(2, 30), 14, null);
        var night = new DateTime(2026, 3, 10, 2, 30, 0);
        Assert.True(options.IsDue(null, night));
        Assert.True(options.IsDue(night.AddDays(-1), night));
        Assert.False(options.IsDue(night.AddSeconds(5), night.AddHours(20)));
        Assert.False(options.IsDue(night.AddDays(-1).AddMinutes(1), night.AddMinutes(-1)));
        Assert.True(options.IsDue(night.AddDays(-3), night.AddHours(-10)));
        Assert.Throws<InvalidOperationException>(() => BackupOptions.Read(new ConfigurationBuilder().AddInMemoryCollection([new("Backup:Time", "2.30")]).Build(), "/"));
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    [Fact]
    public async Task Old_copies_are_deleted_but_never_the_last_good_one_nor_the_files_of_others()
    {
        var app = Start(); // makes no copies by itself
        var clock = new Clock();
        var backups = new Backups(new(_copies, new(2, 30), 14, null), NodeOptions.Read(new ConfigurationBuilder().Build()), Get<IDbContextFactory<DmsDb>>(app),
            Get<JournalSeal>(app), clock, NullLogger<Backups>.Instance);
        var foreign = Path.Combine(_copies, "dms-ns-20200101-020000.db");
        var mine = Path.Combine(_copies, "beleske.txt");
        foreach (var file in (string[])[foreign, mine]) await File.WriteAllTextAsync(file, "x");

        async Task<BackupInfo> MakeAsync(double days)
        {
            clock.Ahead = TimeSpan.FromDays(days);
            var (copy, error) = await backups.RunAsync("Proba", default);
            Assert.Null(error);
            return copy!;
        }
        var first = await MakeAsync(-40);
        Assert.Equal([first.File], backups.List().Select(b => b.File)); // old, but the only one
        var second = await MakeAsync(-20);
        var third = await MakeAsync(-10);
        Assert.Equal([third.File, second.File], backups.List().Select(b => b.File));
        await MakeAsync(0);
        Assert.Equal(2, backups.List().Count);
        Assert.False(File.Exists(Path.Combine(_copies, first.File)));
        Assert.False(File.Exists(Backups.InfoFile(Path.Combine(_copies, first.File))));
        Assert.True(File.Exists(foreign) && File.Exists(mine));
        Assert.Empty(Directory.GetFiles(_copies, "*.tmp"));
    }

    [Fact]
    public async Task Failed_copy_is_shown_leaves_nothing_behind_and_the_daily_one_is_made_by_itself()
    {
        // A file stands where the folder should be.
        var blocked = Path.Combine(_copies, "zauzeto");
        await File.WriteAllTextAsync(blocked, "");
        var broken = Start("broken", b => b.UseSetting("Backup:Folder", blocked));
        var admin = Desk(broken, await WebTests.SignInAsync(broken, "admin", Roles.Administrator));
        Assert.False((await admin.MakeCopyAsync()).Ok);
        var check = Get<UpkeepState>(broken).Checks.Single(c => c.Title == "Rezervna kopija");
        Assert.Equal(CheckState.Critical, check.State);
        Assert.Contains("nije uspeo", check.Text);

        var app = StartWithCopies();
        await Get<UpkeepService>(app).TickAsync(default);
        await Get<UpkeepService>(app).TickAsync(default); // not due again
        var copy = Assert.Single(Get<Backups>(app).List());
        Assert.Equal("Po rasporedu", copy.Reason);
        Assert.Equal(CheckState.Ok, Get<UpkeepState>(app).Checks.Single(c => c.Title == "Rezervna kopija").State);
        Assert.Contains(Get<GridHost>(app).Current.Snapshot.Events, e => e.Text.Contains(copy.File));
        // Without a folder there is no silence about it.
        var none = Start("none");
        await Get<UpkeepState>(none).RefreshAsync();
        Assert.True(Get<UpkeepState>(none).Critical > 0);
    }

    [Fact]
    public async Task Database_is_copied_before_a_new_version_changes_it()
    {
        string before;
        await using (var db = OpenDatabase())
        {
            var all = db.Database.GetMigrations().ToList();
            before = all[^2];
            await db.GetService<IMigrator>().MigrateAsync(before);
        }
        StartWithCopies();
        await using (var db = OpenDatabase()) Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var file = Directory.GetFiles(_copies).Single(f => !f.EndsWith(".json"));
        var info = Backups.ReadInfo(file)!;
        Assert.Equal(("Pre nove verzije", before, true), (info.Reason, info.Migration, info.Restored));
        // The old version of the data can be taken over by the new program as well.
        Assert.Equal(0, await RestoreAsync(info.File, "restored"));
        Start("restored");

        // When the copy cannot be made, the database stays as it is.
        await using (var db = OpenDatabase("blocked")) await db.GetService<IMigrator>().MigrateAsync(before);
        var blocked = Path.Combine(_copies, "zauzeto");
        await File.WriteAllTextAsync(blocked, "");
        Assert.ThrowsAny<Exception>(() => Start("blocked", b => b.UseSetting("Backup:Folder", blocked)));
        await using (var db = OpenDatabase("blocked")) Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync());
    }

    [PostgresFact]
    public async Task Without_the_right_to_make_databases_the_copy_is_marked_as_not_tried_out()
    {
        var app = StartWithCopies();
        await SeedAsync(app);
        var role = "dms_proba_" + Guid.NewGuid().ToString("N")[..12];
        var secret = WebTests.NewPassword();
        await using var server = new NpgsqlConnection(Server);
        await server.OpenAsync();
        async Task OnServerAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, server);
            await command.ExecuteNonQueryAsync();
        }
        await OnServerAsync($"CREATE ROLE {role} LOGIN PASSWORD '{secret}'");
        try
        {
            var limited = new NpgsqlConnectionStringBuilder(Server) { Username = role, Password = secret }.ConnectionString;
            var options = new BackupOptions(_copies, new(2, 30), 14, limited);
            var backups = new Backups(options, NodeOptions.Read(new ConfigurationBuilder().Build()), Get<IDbContextFactory<DmsDb>>(app), Get<JournalSeal>(app), TimeProvider.System, NullLogger<Backups>.Instance);
            var copy = (await backups.RunAsync("Proba", default)).Copy!;
            Assert.False(copy.Restored);
            Assert.Contains("CREATEDB", copy.Check);
            Assert.DoesNotContain(secret, await File.ReadAllTextAsync(Backups.InfoFile(Path.Combine(_copies, copy.File))));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await OnServerAsync($"DROP ROLE {role}");
        }
        // No trial database is left on the server.
        await using var left = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE shobj_description(oid, 'pg_database') = 'Smart Grid DMS, proba vraćanja rezervne kopije'", server);
        Assert.Equal(0L, await left.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Control_of_the_equipment_is_off_after_the_database_was_restored()
    {
        var app = StartWithCopies();
        var host = Get<GridHost>(app);
        var scada = new ScadaAdministration(await WebTests.SignInAsync(app, "admin", Roles.Administrator), host, Get<GridStore>(app), Get<GridHandover>(app), Get<ScadaService>(app), Get<IDbContextFactory<DmsDb>>(app));
        Assert.True((await scada.SetModeAsync(OperatingMode.Trial)).Ok);
        Assert.True(host.Current.SetControl(true, "admin").Ok);
        app.Dispose(); // saves the state
        app = StartWithCopies();
        Assert.True(Get<GridHost>(app).Current.Snapshot.Live!.ControlEnabled);
        var copy = (await Get<Backups>(app).RunAsync("Proba", default)).Copy ?? Get<Backups>(app).List()[0];
        app.Dispose();

        Assert.Equal(0, await RestoreAsync(copy.File, "restored"));
        Assert.False(Get<GridHost>(Start("restored")).Current.Snapshot.Live!.ControlEnabled);
    }

    [Fact]
    public async Task The_centre_is_copied_and_restored_in_the_same_way()
    {
        var app = StartWithCopies("test", ("Node:Role", "Center"));
        await WebTests.SignInAsync(app, "sefica", Roles.Administrator);
        Get<IAuditLog>(app).Audit("sefica", "Zapis pre kopije");
        var (copy, error) = await Get<Backups>(app).RunAsync("Proba", default);
        Assert.Null(error);
        Assert.StartsWith("dms-centar-", copy!.File);
        Assert.Equal(0, await RestoreAsync(copy.File, "restored"));
        var restored = Start("restored", b => b.UseSetting("Node:Role", "Center"));
        await using var db = OpenDatabase("restored");
        Assert.Equal("sefica", (await db.Users.SingleAsync()).UserName);
        var entries = await db.RegionEvents.Select(e => e.Text).ToListAsync();
        Assert.Contains("Zapis pre kopije", entries);
        Assert.Contains(entries, e => e.Contains("vraćena iz kopije"));
        Assert.NotNull(Get<UpkeepState>(restored).Restored);
    }

    // ---- terms ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Data_about_people_is_deleted_only_after_the_term_that_an_administrator_entered()
    {
        var app = Start();
        var (host, retention) = (Get<GridHost>(app), Get<Retention>(app));
        var (now, scope) = (host.Current.Snapshot.Time, host.Current.Scope);
        CallRow Call(int? closedDaysAgo) => new()
        {
            Scope = scope, Station = "Z13", Caller = "Petar", Phone = "060", Address = "Glavna 1", Note = "pas u dvorištu", MeteringPoint = "123", ReceivedAt = now.AddDays(-200),
            ClosedAt = closedDaysAgo is { } d ? now.AddDays(-d) : null,
        };
        OrderRow Order(OrderStatus status, int? finishedDaysAgo) => new() { Scope = scope, Title = "Nalog", Status = status, CreatedAt = now.AddDays(-200), FinishedAt = finishedDaysAgo is { } d ? now.AddDays(-d) : null };
        await using (var db = OpenDatabase())
        {
            db.Calls.AddRange(Call(null), Call(89), Call(91));
            var orders = new[] { Order(OrderStatus.Working, null), Order(OrderStatus.Done, 10), Order(OrderStatus.Done, 91), Order(OrderStatus.Cancelled, 91) };
            db.Orders.AddRange(orders);
            await db.SaveChangesAsync();
            db.OrderPhotos.AddRange(orders.Select(o => new OrderPhotoRow { OrderId = o.Id, Time = now, User = "ana", ContentType = "image/png", Hash = "1", Data = [1] }));
            db.MeterEvents.AddRange(Enumerable.Range(0, 5000).Select(i => new MeterEventRow
            {
                Number = "1", Station = "Z13", At = now, ReceivedAt = DateTime.UtcNow.AddDays(i < 4500 ? -91 : -89),
            }));
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await retention.RunAsync()); // nobody has entered a term

        var dispatcher = Desk(app, await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.False((await dispatcher.KeepAsync(KeptData.Calls, 90)).Ok);
        Assert.Null(await dispatcher.PreviewAsync(KeptData.Calls, 90));
        var admin = Desk(app, await WebTests.SignInAsync(app, "admin", Roles.Administrator));
        Assert.False((await admin.KeepAsync(KeptData.Calls, 29)).Ok);
        Assert.Equal((1, 4500, 2), (await admin.PreviewAsync(KeptData.Calls, 90), await admin.PreviewAsync(KeptData.MeterEvents, 90), await admin.PreviewAsync(KeptData.Photos, 90)));
        foreach (var data in Enum.GetValues<KeptData>()) Assert.True((await admin.KeepAsync(data, 90)).Ok);

        await using (var db = OpenDatabase())
        {
            var calls = await db.Calls.OrderBy(c => c.Id).ToListAsync();
            Assert.Equal(["Petar", "Petar", ""], calls.Select(c => c.Caller));
            Assert.Equal(("", "", "", "", "Z13"), (calls[2].Phone, calls[2].Address, calls[2].Note, calls[2].MeteringPoint, calls[2].Station));
            Assert.Equal((500, 2, 4), (await db.MeterEvents.CountAsync(), await db.OrderPhotos.CountAsync(), await db.Orders.CountAsync()));
        }
        Assert.Contains(host.Current.Snapshot.Events, e => e.Source == Retention.Source && e.Text.StartsWith("Obrisani događaji brojila"));
        Assert.Contains(host.Current.Snapshot.Events, e => e.Source == "admin" && e.Text.Contains("rok čuvanja 90 dana, ranije bez roka"));
        Assert.Equal(0, await retention.RunAsync());

        // Once a day is enough, and without a term it stops.
        await retention.RunDailyAsync(default);
        await using (var db = OpenDatabase())
        {
            db.Calls.Add(Call(91));
            await db.SaveChangesAsync();
        }
        await retention.RunDailyAsync(default);
        Assert.Equal(1, await retention.CountAsync(KeptData.Calls, 90));
        Assert.True((await admin.KeepAsync(KeptData.Calls, null)).Ok);
        await retention.RunAsync();
        Assert.Equal(1, await retention.CountAsync(KeptData.Calls, 90));
    }

    [Fact]
    public async Task Simulation_that_runs_ahead_does_not_delete_anything_early()
    {
        var app = Start();
        var host = Get<GridHost>(app);
        var real = GridStore.Now;
        await using (var db = OpenDatabase())
        {
            db.Calls.Add(new() { Scope = "x", Station = "Z13", Caller = "Petar", ReceivedAt = real, ClosedAt = real.AddDays(-10) });
            await db.SaveChangesAsync();
        }
        var engine = host.Current;
        for (var i = 0; i < 40 && engine.Snapshot.Time < real.AddDays(40); i++) engine.Advance(TimeSpan.FromDays(1));
        Assert.True(engine.Snapshot.Time > real.AddDays(30));
        Assert.Equal(0, await Get<Retention>(app).CountAsync(KeptData.Calls, 30));
    }

    // ---- encrypted access ----------------------------------------------------------------------------

    [Fact]
    public async Task With_https_required_pages_are_redirected_other_systems_refused_and_cookies_kept_to_https()
    {
        var app = Start(configure: b => b.UseSetting("Security:RequireHttps", "true"));
        var plain = app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("http://dms.test") });
        var redirect = await plain.GetAsync("/nalog/prijava?povratak=%2Falarmi");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirect.StatusCode);
        Assert.Equal("https://dms.test/nalog/prijava?povratak=%2Falarmi", redirect.Headers.Location!.ToString());
        var refused = await plain.GetAsync("/api/v1/stanje");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("HTTPS", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsync("/nalog/prijava", new FormUrlEncodedContent([]))).StatusCode);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        var safe = app.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://dms.test") });
        var page = await safe.GetAsync("/nalog/prijava");
        Assert.All(page.Headers.GetValues("Set-Cookie"), c => Assert.Contains("secure", c));
        var signedIn = await WebTests.PostLoginAsync(safe, "ana", password);
        Assert.Contains(signedIn.Headers.GetValues("Set-Cookie"), c => c.StartsWith("SmartGridDms=") && c.Contains("secure"));
        Assert.Equal(HttpStatusCode.OK, (await safe.GetAsync("/")).StatusCode);

        // Nothing changes for those who have not turned it on.
        Assert.Equal(HttpStatusCode.OK, (await Start("open").CreateClient().GetAsync("/nalog/prijava")).StatusCode);
    }

    private string Certificate(string file, int days)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + Path.GetFileNameWithoutExtension(file), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(days));
        var path = Path.Combine(_copies, file);
        File.WriteAllText(path + ".key", key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(path, certificate.ExportCertificatePem());
        return path;
    }

    /// <summary>Takes any certificate, because the one made here is not trusted by anybody.</summary>
    /// <summary>Only for servers of the test itself, so a proxy of the network around this computer has no say.</summary>
    private static HttpClient Trusting() => new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true });

    [Fact]
    public async Task Server_serves_https_with_the_certificate_from_the_settings_and_watches_its_term()
    {
        var file = Certificate("server.pem", 20);
        var running = Start("test", b =>
        {
            b.UseSetting("Security:RequireHttps", "true");
            b.UseSetting("Kestrel:Endpoints:Https:Url", "https://127.0.0.1:0");
            b.UseSetting("Kestrel:Endpoints:Https:Certificate:Path", file);
            b.UseSetting("Kestrel:Endpoints:Https:Certificate:KeyPath", file + ".key");
            b.UseSetting("Kestrel:Endpoints:Http:Url", "http://127.0.0.1:0");
        }, kestrel: true);
        var transport = Get<Transport>(running);
        Assert.True(transport.HasHttps);
        using var client = Trusting();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"https://127.0.0.1:{transport.HttpsPort}/nalog/prvi-nalog")).StatusCode);

        await transport.RefreshAsync(default);
        Assert.Equal("server", transport.Certificate!.Subject);
        await Get<UpkeepState>(running).RefreshAsync();
        var check = Get<UpkeepState>(running).Checks.Single(c => c.Title == "Sertifikat");
        Assert.Equal(CheckState.Warning, check.State);
        Assert.Equal(CheckState.Ok, Get<UpkeepState>(running).Checks.Single(c => c.Title == "Zaštita veze").State);

        // A renewed certificate is taken over without a restart. The address is closed for a moment, and then there is none.
        Certificate("server.pem", 400);
        for (var i = 0; i < 60 && !(transport.Certificate?.Until > DateTime.Now.AddDays(300)); i++)
        {
            await Task.Delay(500);
            await transport.RefreshAsync(default);
        }
        Assert.True(transport.Certificate?.Until > DateTime.Now.AddDays(300));
    }

    [PostgresFact]
    public async Task Standby_shows_its_page_over_https_and_takes_the_key_only_there()
    {
        Start();
        var file = Certificate("rezervni.pem", 90);
        var (secure, plain) = (FreePort(), FreePort());
        var kestrel = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Https:Url"] = $"https://127.0.0.1:{secure}", ["Kestrel:Endpoints:Https:Certificate:Path"] = file, ["Kestrel:Endpoints:Https:Certificate:KeyPath"] = file + ".key",
            ["Kestrel:Endpoints:Http:Url"] = $"http://127.0.0.1:{plain}",
        }).Build().GetSection("Kestrel");
        var lease = new ControlLease(ConnectionTo("test"), "rezervni", "Novi Sad", TimeSpan.FromSeconds(3));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var waiting = new Standby(lease, new FailoverOptions(true, false, "kljuc-za-probu-1", lease.Duration), "", NullLogger.Instance).WaitForControlAsync(null, stop.Token, kestrel, requireHttps: true);
        using var client = Trusting();
        HttpResponseMessage? page = null;
        for (var i = 0; page is null; i++)
        {
            try { page = await client.GetAsync($"https://127.0.0.1:{secure}/"); }
            catch (HttpRequestException) when (i < 50) { await Task.Delay(100); }
        }
        Assert.Contains("Rezervni server", await page.Content.ReadAsStringAsync());
        var sent = new Dictionary<string, string> { ["ime"] = "Marko", ["kljuc"] = "kljuc-za-probu-1" };
        Assert.Contains("samo preko HTTPS-a", WebUtility.HtmlDecode(await (await client.PostAsync($"http://127.0.0.1:{plain}/preuzimanje", new FormUrlEncodedContent(sent))).Content.ReadAsStringAsync()));
        Assert.Contains("i dalje javlja", WebUtility.HtmlDecode(await (await client.PostAsync($"https://127.0.0.1:{secure}/preuzimanje", new FormUrlEncodedContent(sent))).Content.ReadAsStringAsync()));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ---- the page ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", true)]
    [InlineData("Center", false)]
    public async Task Page_about_the_server_is_for_administrators_in_a_region_and_in_the_centre(string role, bool terms)
    {
        var app = Start(configure: b => b.UseSetting("Node:Role", role));
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "admin", Roles.Administrator, password: password);
        var client = app.CreateClient();
        await WebTests.PostLoginAsync(client, "admin", password);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync("/odrzavanje"));
        Assert.Contains("Rezervne kopije se ne prave", page);
        Assert.Equal(terms, page.Contains("Koliko se čuvaju podaci o ljudima"));
        Assert.Contains("href=\"/odrzavanje\"", page);

        var other = role == "" ? Roles.Dispatcher : Roles.Viewer;
        await WebTests.SignInAsync(app, "ana", other, password: password);
        var viewer = app.CreateClient(new() { AllowAutoRedirect = false });
        await WebTests.PostLoginAsync(viewer, "ana", password);
        Assert.Contains("/nalog/bez-prava", (await viewer.GetAsync("/odrzavanje")).Headers.Location!.ToString());
        Assert.DoesNotContain("/odrzavanje", await viewer.GetStringAsync(role == "" ? "/" : "/centar"));
    }
}
