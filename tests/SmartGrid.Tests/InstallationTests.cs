using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web.Data;
using SmartGrid.Web.Installation;
using SmartGrid.Web.Security;
using SmartGrid.Web.Upkeep;
using static SmartGrid.Tests.WebTests;

namespace SmartGrid.Tests;

/// <summary>What the installation on a server makes and checks, and the page for preparing the data.</summary>
public class InstallationTests : AppTest
{
    private readonly string _root = Directory.CreateTempSubdirectory("dms-server-").FullName;

    protected override void Cleanup() => Directory.Delete(_root, recursive: true);

    private string SettingsFile => Path.Combine(_root, "podesavanja", "podesavanja.json");

    /// <summary>The settings that the installation makes, with folders and a certificate, as they are after the administrator has filled them in.</summary>
    private IConfiguration Installed(int days = 90, params (string Key, string? Value)[] changes)
    {
        foreach (var folder in (string[])["podaci", "kopije"]) Directory.CreateDirectory(Path.Combine(_root, folder));
        Assert.Equal(0, ServerFiles.WriteSettings(SettingsFile, TextWriter.Null));
        var password = NewPassword();
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=proba", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.Now.AddDays(-100), DateTimeOffset.Now.AddDays(days));
        File.WriteAllBytes(Path.Combine(_root, "podesavanja", "sertifikat.pfx"), certificate.Export(X509ContentType.Pkcs12, password));
        return new ConfigurationBuilder().AddJsonFile(SettingsFile).AddInMemoryCollection(
        [
            new("Kestrel:Endpoints:Https:Url", $"https://*:{FreePort()}"), new("Kestrel:Endpoints:Https:Certificate:Password", password),
        ]).AddInMemoryCollection(changes.Select(c => KeyValuePair.Create(c.Key, c.Value))).Build();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<Dictionary<string, UpkeepCheck>> CheckAsync(IConfiguration configuration)
    {
        var checks = new Dictionary<string, UpkeepCheck>();
        await foreach (var c in ServerCheck.ChecksAsync(configuration, _root, TimeProvider.System)) checks[c.Title] = c;
        return checks;
    }

    [Fact]
    public async Task New_settings_only_watch_the_equipment_and_pass_the_check()
    {
        var settings = Installed();
        Assert.True(settings.GetValue<bool>("Scada:ReadOnly"));
        var security = SecurityOptions.Read(settings);
        Assert.True(security.RequireHttps);
        Assert.Equal(Roles.Operators.Order(), security.TwoFactorRoles.Order());
        Assert.Equal(Path.Combine(_root, "podaci", "dms.db"), settings["Database:Path"]);
        Assert.Equal(Path.Combine(_root, "kopije"), BackupOptions.Read(settings, _root).Folder);

        var checks = await CheckAsync(settings);
        Assert.Empty(checks.Values.Where(c => c.State == CheckState.Critical));
        Assert.Equal(CheckState.Ok, checks["Oprema"].State);
        Assert.Equal(CheckState.Ok, checks["Sertifikat"].State);
        var output = new StringWriter();
        Assert.Equal(0, await ServerCheck.RunAsync(settings, _root, output, TimeProvider.System));
        Assert.Contains("Server može da se pokrene.", output.ToString());
        Assert.DoesNotContain(settings["Security:JournalKey"]!, output.ToString());
    }

    [Fact]
    public void Existing_settings_are_never_replaced_and_every_server_has_its_own_key()
    {
        Assert.Equal(0, ServerFiles.WriteSettings(SettingsFile, TextWriter.Null));
        var first = File.ReadAllText(SettingsFile);
        Assert.Equal(0, ServerFiles.WriteSettings(SettingsFile, TextWriter.Null));
        Assert.Equal(first, File.ReadAllText(SettingsFile));
        Assert.NotEqual(first, ServerFiles.SettingsText(_root));
    }

    [Theory]
    [InlineData("Scada:ReadOnly", "false", "Oprema", CheckState.Warning)]
    [InlineData("Security:TwoFactor", "Svi", "Podešavanja", CheckState.Critical)]
    [InlineData("Security:TwoFactor", "Off", "Prijava u dva koraka", CheckState.Warning)]
    [InlineData("Security:JournalKey", "kratak", "Podešavanja", CheckState.Critical)]
    [InlineData("Security:JournalKey", "", "Pečat dnevnika", CheckState.Warning)]
    [InlineData("Security:RequireHttps", "false", "Zaštita veze", CheckState.Warning)]
    [InlineData("Scada:ReadOnly", "možda", "Podešavanja", CheckState.Critical)]
    [InlineData("Backup:Time", "u dva", "Podešavanja", CheckState.Critical)]
    [InlineData("Backup:Folder", "", "Rezervna kopija", CheckState.Critical)]
    [InlineData("Backup:Folder", "nema/takve", "Rezervna kopija", CheckState.Critical)]
    [InlineData("Database:Path", "nema/dms.db", "Baza", CheckState.Critical)]
    [InlineData("Database:Connection", "Host=127.0.0.1;Port=1;Username=x;Password=y;Database=z", "Baza", CheckState.Critical)]
    [InlineData("Kestrel:Endpoints:Https:Url", "443", "Adresa", CheckState.Critical)]
    [InlineData("Kestrel:Endpoints:Https:Certificate:Path", "nema.pfx", "Sertifikat", CheckState.Critical)]
    [InlineData("Kestrel:Endpoints:Https:Certificate:Password", "pogresna", "Sertifikat", CheckState.Critical)]
    public async Task Wrong_setting_is_found_before_the_start(string key, string value, string title, CheckState state)
    {
        var checks = await CheckAsync(Installed(changes: (key, value)));
        Assert.Equal(state, checks[title].State);
    }

    [Theory]
    [InlineData(-1, CheckState.Critical)]
    [InlineData(5, CheckState.Critical)]
    [InlineData(20, CheckState.Warning)]
    public async Task Certificate_that_runs_out_is_found(int days, CheckState state) => Assert.Equal(state, (await CheckAsync(Installed(days)))["Sertifikat"].State);

    [Fact]
    public async Task Port_that_another_program_uses_is_found()
    {
        using var other = new TcpListener(IPAddress.Any, 0);
        other.Start();
        var port = ((IPEndPoint)other.LocalEndpoint).Port;
        var checks = await CheckAsync(Installed(changes: ("Kestrel:Endpoints:Https:Url", $"https://*:{port}")));
        Assert.Equal(CheckState.Critical, checks["Adresa"].State);
        Assert.Equal(1, await ServerCheck.RunAsync(Installed(changes: ("Kestrel:Endpoints:Https:Url", $"https://*:{port}")), _root, TextWriter.Null, TimeProvider.System));
    }

    [Fact]
    public void Task_comes_back_after_a_failure_and_has_no_time_limit()
    {
        var task = XDocument.Parse(ServerFiles.TaskText(@"C:\Smart & Grid\program\SmartGrid.Web.exe", @"C:\Smart & Grid\podesavanja\podesavanja.json"));
        string Value(string name) => task.Descendants().Single(e => e.Name.LocalName == name).Value;
        Assert.Equal(("PT1M", "IgnoreNew", "PT0S", "S-1-5-20"), (Value("Interval"), Value("MultipleInstancesPolicy"), Value("ExecutionTimeLimit"), Value("UserId")));
        Assert.Equal(("5", "false", "false"), (Value("Priority"), Value("DisallowStartIfOnBatteries"), Value("StopIfGoingOnBatteries")));
        Assert.Equal((@"C:\Smart & Grid\program\SmartGrid.Web.exe", @"--podesavanja ""C:\Smart & Grid\podesavanja\podesavanja.json""", @"C:\Smart & Grid\program"),
            (Value("Command"), Value("Arguments"), Value("WorkingDirectory")));
    }

    [Fact]
    public void Arguments_without_a_value_do_not_take_the_next_one()
    {
        var read = new ConfigurationBuilder().AddCommandLine(Commands.Normalize(["--proveri-server", "--podesavanja", "a.json"])).Build();
        Assert.Equal(("da", "a.json"), (read["proveri-server"], read["podesavanja"]));
    }

    // ---- starting and stopping ---------------------------------------------------------------------------

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _started = new(), _stopping = new();
        public CancellationToken ApplicationStarted => _started.Token;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => default;
        public void Start() => _started.Cancel();
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() { _started.Dispose(); _stopping.Dispose(); }
    }

    [Fact]
    public async Task Second_copy_with_the_same_data_does_not_start()
    {
        using var lifetime = new Lifetime();
        Assert.False(RunningInstance.IsRunning(_root));
        using (new RunningInstance(_root, lifetime, NullLogger<RunningInstance>.Instance))
        {
            Assert.True(RunningInstance.IsRunning(_root));
            Assert.Throws<InvalidOperationException>(() => new RunningInstance(_root, lifetime, NullLogger<RunningInstance>.Instance));
            Assert.Equal(1, await RunningInstance.WaitForStartAsync(_root, TimeSpan.FromMilliseconds(100), TextWriter.Null));
            lifetime.Start();
            Assert.Equal(0, await RunningInstance.WaitForStartAsync(_root, TimeSpan.FromSeconds(10), TextWriter.Null));
        }
        Assert.False(RunningInstance.IsRunning(_root));
        Assert.Equal(0, await RunningInstance.StopAsync(_root, TimeSpan.Zero, TextWriter.Null));
    }

    [Fact]
    public async Task Request_to_stop_waits_until_the_application_has_ended()
    {
        using var lifetime = new Lifetime();
        // Left from a request that came when the application was already ending.
        File.WriteAllText(Path.Combine(_root, "zaustavi-aplikaciju"), "");
        var running = new RunningInstance(_root, lifetime, NullLogger<RunningInstance>.Instance);
        var stopping = RunningInstance.StopAsync(_root, TimeSpan.FromSeconds(30), TextWriter.Null);
        await Task.Delay(Timeout.Infinite, lifetime.ApplicationStopping).ContinueWith(_ => { });
        Assert.False(stopping.IsCompleted);
        running.Dispose();
        Assert.Equal(0, await stopping);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Application_ends_when_it_is_asked_through_its_folder()
    {
        var folder = Path.Combine(_root, "podaci");
        var app = Start(configure: b => b.UseSetting(RunningInstance.Setting, folder));
        Assert.True(RunningInstance.IsRunning(folder));
        Assert.Equal(0, await RunningInstance.WaitForStartAsync(folder, TimeSpan.FromSeconds(30), TextWriter.Null));
        var stopping = RunningInstance.StopAsync(folder, TimeSpan.FromSeconds(60), TextWriter.Null);
        await Task.Delay(Timeout.Infinite, app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping).ContinueWith(_ => { });
        await app.DisposeAsync();
        Assert.Equal(0, await stopping);
    }

    // ---- the page ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Forms_and_reports_are_only_for_administrators()
    {
        var app = Start();
        async Task<HttpClient> ClientAsync(string user, string role)
        {
            var password = NewPassword();
            await SignInAsync(app, user, role, password: password);
            var client = app.CreateClient(new() { AllowAutoRedirect = false });
            Assert.Equal(HttpStatusCode.Redirect, (await PostLoginAsync(client, user, password)).StatusCode);
            return client;
        }
        var (admin, other, dispatcher) = (await ClientAsync("admin", Roles.Administrator), await ClientAsync("drugi", Roles.Administrator), await ClientAsync("ana", Roles.Dispatcher));

        Assert.Contains("Priprema podataka za probu", await admin.GetStringAsync("/priprema"));
        using (var zip = new ZipArchive(await admin.GetStreamAsync("/priprema/obrasci.zip")))
            Assert.Equal(DataForms.Files().Select(f => f.Path).Order(), zip.Entries.Select(e => e.FullName).Order());

        var report = DataCheck.Run([], DateTime.Now);
        var id = app.Services.GetRequiredService<Drafts<DataReport>>().Add("admin", report);
        foreach (var extension in (string[])["docx", "xlsx"])
        {
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/priprema/izvestaj/{id}.{extension}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/priprema/izvestaj/{id}.{extension}")).StatusCode);
        }
        foreach (var path in (string[])["/priprema", "/priprema/obrasci.zip", $"/priprema/izvestaj/{id}.docx"])
            Assert.Contains("/nalog/bez-prava", (await dispatcher.GetAsync(path)).Headers.Location!.ToString());
    }
}
