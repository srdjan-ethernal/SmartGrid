using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Npgsql;
using SmartGrid.Scada;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Web.Installation;

/// <summary>Looks at a server and its settings before the application starts on it. It changes nothing.</summary>
public static class ServerCheck
{
    public const string Argument = "proveri-server";
    // Our own measure for a trial in one region, not something that has been measured on such a server.
    private const int FreeGb = 20, MemoryGb = 8;

    public static async Task<int> RunAsync(IConfiguration configuration, string root, TextWriter output, TimeProvider clock)
    {
        var checks = new List<UpkeepCheck>();
        await foreach (var check in ChecksAsync(configuration, root, clock)) checks.Add(check);
        foreach (var c in checks)
            await output.WriteLineAsync($"{c.State switch { CheckState.Ok => L("U redu").PadRight(10), CheckState.Warning => L("Pogledaj").PadRight(10), _ => L("NE VALJA").PadRight(10) }} {c.Title}: {c.Text}");
        var critical = checks.Count(c => c.State == CheckState.Critical);
        await output.WriteLineAsync();
        await output.WriteLineAsync(critical == 0 ? L("Server može da se pokrene.") : L($"Pre pokretanja treba ispraviti: {critical}."));
        return critical == 0 ? 0 : 1;
    }

    public static async IAsyncEnumerable<UpkeepCheck> ChecksAsync(IConfiguration configuration, string root, TimeProvider clock)
    {
        BackupOptions? backup = null;
        SecurityOptions? security = null;
        var settings = Settings(() =>
        {
            NodeOptions.Read(configuration);
            (security, backup) = (SecurityOptions.Read(configuration), BackupOptions.Read(configuration, root));
            FailoverOptions.Read(configuration);
            SiteOptions.Read(configuration);
            if (configuration["Security:JournalKey"] is { Length: > 0 and < 16 }) throw new InvalidOperationException("Security:JournalKey must have at least 16 characters.");
            configuration.GetValue("Scada:ReadOnly", false);
            configuration.GetValue("Scada:Rollout", RolloutPolicy.Equipment);
        });
        yield return settings;
        if (settings.State == CheckState.Critical || security is null || backup is null) yield break;

        yield return configuration.GetValue("Scada:ReadOnly", false)
            ? new(L("Oprema"), CheckState.Ok, L("Samo nadzor. Komanda ne može da se pošalje."))
            : new(L("Oprema"), CheckState.Warning, L("Upravljanje može da se uključi. Za probu uz postojeći sistem podesi Scada:ReadOnly na true."));

        var running = configuration[RunningInstance.Setting] is { Length: > 0 } folder && RunningInstance.IsRunning(folder);
        var (postgres, connection) = DatabaseSetup.Target(configuration, root);
        var data = postgres ? null : Path.GetDirectoryName(new SqliteConnectionStringBuilder(connection).DataSource)!;
        yield return postgres ? await PostgresAsync(connection) : Folder(L("Baza"), data!, L("Baza u jednoj datoteci. "));
        yield return backup.Folder is null
            ? new(L("Rezervna kopija"), CheckState.Critical, L("Nije podešena. Upiši fasciklu (Backup:Folder)."))
            : Folder(L("Rezervna kopija"), backup.Folder, L($"Svakog dana u {backup.Time:HH\\:mm}. "),
                data is not null && SameDisk(data, backup.Folder) ? L("Kopije su na istom disku kao baza, pa bi se sa njim izgubile i one.") : null);
        if (Space(data ?? root) is { } space) yield return space;

        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        yield return new(L("Memorija"), memory < (long)(MemoryGb * 0.95 * (1L << 30)) ? CheckState.Warning : CheckState.Ok, L($"{UpkeepState.Size(memory)}. Za probu računamo na najmanje {MemoryGb} GB."));

        foreach (var check in Addresses(configuration, security, running, clock)) yield return check;

        yield return security.TwoFactorRoles.Count > 0 ? new(L("Prijava u dva koraka"), CheckState.Ok, L("Uključena je."))
            : new(L("Prijava u dva koraka"), CheckState.Warning, L("Isključena je (Security:TwoFactor)."));
        yield return configuration["Security:JournalKey"] is { Length: > 0 } ? new(L("Pečat dnevnika"), CheckState.Ok, L("Ključ postoji. Prepiši ga na sigurno mesto van ovog servera."))
            : new(L("Pečat dnevnika"), CheckState.Warning, L("Nema ključa (Security:JournalKey)."));
        yield return Clock(clock);
    }

    private static UpkeepCheck Settings(Action read)
    {
        try
        {
            read();
            return new(L("Podešavanja"), CheckState.Ok, L("Pročitana su."));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            return new(L("Podešavanja"), CheckState.Critical, (ex.InnerException ?? ex).Message);
        }
    }

    private static async Task<UpkeepCheck> PostgresAsync(string connection)
    {
        var title = L("Baza");
        try
        {
            await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Timeout = 5, CommandTimeout = 5, Pooling = false }.ConnectionString);
            await db.OpenAsync();
            return new(title, CheckState.Ok, L($"PostgreSQL {db.PostgreSqlVersion} se javlja."));
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is ArgumentException or InvalidOperationException)
        {
            return new(title, CheckState.Critical, L("PostgreSQL se ne javlja.") + " " + ex.Message);
        }
    }

    private static UpkeepCheck Folder(string title, string folder, string what, string? warning = null)
    {
        try
        {
            if (!Directory.Exists(folder)) return new(title, CheckState.Critical, L($"{what}Fascikla {folder} ne postoji."));
            using (new FileStream(Path.Combine(folder, $"proba-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return new(title, warning is null ? CheckState.Ok : CheckState.Warning, L($"{what}U fasciklu {folder} može da se upisuje.") + (warning is null ? "" : " " + warning));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(title, CheckState.Critical, L($"{what}U fasciklu {folder} ne može da se upisuje.") + " " + ex.Message);
        }
    }

    private static bool SameDisk(string a, string b) => string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static UpkeepCheck? Space(string folder)
    {
        try
        {
            var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(folder))! : folder).AvailableFreeSpace;
            return new(L("Prostor na disku"), free < (long)FreeGb << 30 ? CheckState.Warning : CheckState.Ok, L($"Slobodno je {UpkeepState.Size(free)}. Za probu računamo na najmanje {FreeGb} GB."));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // a folder on another server does not always tell
        }
    }

    private static IEnumerable<UpkeepCheck> Addresses(IConfiguration configuration, SecurityOptions security, bool running, TimeProvider clock)
    {
        var title = L("Adresa");
        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(e => (Url: e["Url"] ?? "", Certificate: e.GetSection("Certificate"))).ToList();
        // When both are given, the server listens only where Kestrel says.
        if (endpoints.Count == 0)
            endpoints = [.. (configuration["urls"] ?? "http://localhost:5000").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(u => (u, configuration.GetSection("Kestrel:Certificates:Default")))];
        var https = false;
        foreach (var (url, certificate) in endpoints)
        {
            BindingAddress? address = null;
            try { address = BindingAddress.Parse(url); } catch (FormatException) { }
            if (address is null)
            {
                yield return new(title, CheckState.Critical, L($"„{url}“ nije adresa, na primer https://*:443."));
                continue;
            }
            yield return running ? new(title, CheckState.Ok, L($"{url}. Aplikacija već radi, pa se port ne isprobava."))
                : Free(address.Port) is { } busy ? new(title, CheckState.Critical, L($"{url}. Port {address.Port} ne može da se koristi: {busy}"))
                : new(title, CheckState.Ok, L($"{url}. Port {address.Port} je slobodan."));
            if (!address.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) continue;
            https = true;
            yield return Certificate(certificate.Exists() ? certificate : configuration.GetSection("Kestrel:Certificates:Default"), clock);
        }
        yield return security switch
        {
            { RequireHttps: true, Proxies.Count: > 0 } => new(L("Zaštita veze"), CheckState.Ok, L("HTTPS je obavezan i završava se na proksiju.")),
            { RequireHttps: true } when https => new(L("Zaštita veze"), CheckState.Ok, L("HTTPS je obavezan.")),
            { RequireHttps: true } => new(L("Zaštita veze"), CheckState.Critical, L("HTTPS je obavezan, a nijedna adresa nije https.")),
            _ => new(L("Zaštita veze"), CheckState.Warning, L("HTTPS nije obavezan (Security:RequireHttps), pa lozinke mogu da putuju nezaštićene.")),
        };
    }

    /// <returns>Null when the port can be used.</returns>
    private static string? Free(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Any, port) { ExclusiveAddressUse = true };
            listener.Start();
            return null;
        }
        catch (SocketException ex) { return ex.Message; }
    }

    private static UpkeepCheck Certificate(IConfigurationSection section, TimeProvider clock)
    {
        var title = L("Sertifikat");
        if (section["Path"] is not { Length: > 0 } path)
            return section["Subject"] is { Length: > 0 } subject
                ? new(title, CheckState.Warning, L($"„{subject}“ iz Windows skladišta. Nalog NETWORK SERVICE mora da ima pravo na njegov privatni ključ."))
                : new(title, CheckState.Critical, L("Nije upisan. Bez njega HTTPS ne radi."));
        if (!File.Exists(path)) return new(title, CheckState.Critical, L($"Datoteka {path} ne postoji."));
        try
        {
            using var certificate = section["KeyPath"] is { Length: > 0 } key ? X509Certificate2.CreateFromPemFile(path, key)
                : X509CertificateLoader.LoadPkcs12FromFile(path, section["Password"], X509KeyStorageFlags.EphemeralKeySet);
            var days = (certificate.NotAfter - clock.GetLocalNow().DateTime).TotalDays;
            return !certificate.HasPrivateKey ? new(title, CheckState.Critical, L("Datoteka nema privatni ključ."))
                : new(title, days < 14 ? CheckState.Critical : days < 30 ? CheckState.Warning : CheckState.Ok,
                    L($"{certificate.GetNameInfo(X509NameType.SimpleName, false)}, {(days < 0 ? L("istekao je") : L("važi do"))} {ShowDay(certificate.NotAfter)}"));
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return new(title, CheckState.Critical, L($"Datoteka {path} ne može da se otvori. Proveri lozinku sertifikata.") + " " + ex.Message);
        }
    }

    private static UpkeepCheck Clock(TimeProvider clock)
    {
        var now = clock.GetLocalNow();
        var text = L($"Na serveru je {ShowDayTimeSec(now)}. Uporedi sa tačnim vremenom, jer se po njemu beleže manipulacije.");
        return clock.LocalTimeZone.BaseUtcOffset == TimeSpan.FromHours(1) ? new(L("Vreme"), CheckState.Ok, text)
            : new(L("Vreme"), CheckState.Warning, L($"Vremenska zona servera je {clock.LocalTimeZone.DisplayName}, a ne srednjoevropska. {text}"));
    }
}
