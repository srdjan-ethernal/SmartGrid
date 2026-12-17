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
            await output.WriteLineAsync($"{c.State switch { CheckState.Ok => "U redu    ", CheckState.Warning => "Pogledaj  ", _ => "NE VALJA  " }} {c.Title}: {c.Text}");
        var critical = checks.Count(c => c.State == CheckState.Critical);
        await output.WriteLineAsync();
        await output.WriteLineAsync(critical == 0 ? "Server može da se pokrene." : $"Pre pokretanja treba ispraviti: {critical}.");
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
            ? new("Oprema", CheckState.Ok, "Samo nadzor. Komanda ne može da se pošalje.")
            : new("Oprema", CheckState.Warning, "Upravljanje može da se uključi. Za probu uz postojeći sistem podesi Scada:ReadOnly na true.");

        var running = configuration[RunningInstance.Setting] is { Length: > 0 } folder && RunningInstance.IsRunning(folder);
        var (postgres, connection) = DatabaseSetup.Target(configuration, root);
        var data = postgres ? null : Path.GetDirectoryName(new SqliteConnectionStringBuilder(connection).DataSource)!;
        yield return postgres ? await PostgresAsync(connection) : Folder("Baza", data!, "Baza u jednoj datoteci. ");
        yield return backup.Folder is null
            ? new("Rezervna kopija", CheckState.Critical, "Nije podešena. Upiši fasciklu (Backup:Folder).")
            : Folder("Rezervna kopija", backup.Folder, $"Svakog dana u {backup.Time:HH\\:mm}. ",
                data is not null && SameDisk(data, backup.Folder) ? "Kopije su na istom disku kao baza, pa bi se sa njim izgubile i one." : null);
        if (Space(data ?? root) is { } space) yield return space;

        var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        yield return new("Memorija", memory < (long)(MemoryGb * 0.95 * (1L << 30)) ? CheckState.Warning : CheckState.Ok, $"{UpkeepState.Size(memory)}. Za probu računamo na najmanje {MemoryGb} GB.");

        foreach (var check in Addresses(configuration, security, running, clock)) yield return check;

        yield return security.TwoFactorRoles.Count > 0 ? new("Prijava u dva koraka", CheckState.Ok, "Uključena je.")
            : new("Prijava u dva koraka", CheckState.Warning, "Isključena je (Security:TwoFactor).");
        yield return configuration["Security:JournalKey"] is { Length: > 0 } ? new("Pečat dnevnika", CheckState.Ok, "Ključ postoji. Prepiši ga na sigurno mesto van ovog servera.")
            : new("Pečat dnevnika", CheckState.Warning, "Nema ključa (Security:JournalKey).");
        yield return Clock(clock);
    }

    private static UpkeepCheck Settings(Action read)
    {
        try
        {
            read();
            return new("Podešavanja", CheckState.Ok, "Pročitana su.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
        {
            return new("Podešavanja", CheckState.Critical, (ex.InnerException ?? ex).Message);
        }
    }

    private static async Task<UpkeepCheck> PostgresAsync(string connection)
    {
        const string title = "Baza";
        try
        {
            await using var db = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Timeout = 5, CommandTimeout = 5, Pooling = false }.ConnectionString);
            await db.OpenAsync();
            return new(title, CheckState.Ok, $"PostgreSQL {db.PostgreSqlVersion} se javlja.");
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is ArgumentException or InvalidOperationException)
        {
            return new(title, CheckState.Critical, $"PostgreSQL se ne javlja. {ex.Message}");
        }
    }

    private static UpkeepCheck Folder(string title, string folder, string what, string? warning = null)
    {
        try
        {
            if (!Directory.Exists(folder)) return new(title, CheckState.Critical, $"{what}Fascikla {folder} ne postoji.");
            using (new FileStream(Path.Combine(folder, $"proba-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return new(title, warning is null ? CheckState.Ok : CheckState.Warning, $"{what}U fasciklu {folder} može da se upisuje.{(warning is null ? "" : " " + warning)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(title, CheckState.Critical, $"{what}U fasciklu {folder} ne može da se upisuje. {ex.Message}");
        }
    }

    private static bool SameDisk(string a, string b) => string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static UpkeepCheck? Space(string folder)
    {
        try
        {
            var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(folder))! : folder).AvailableFreeSpace;
            return new("Prostor na disku", free < (long)FreeGb << 30 ? CheckState.Warning : CheckState.Ok, $"Slobodno je {UpkeepState.Size(free)}. Za probu računamo na najmanje {FreeGb} GB.");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // a folder on another server does not always tell
        }
    }

    private static IEnumerable<UpkeepCheck> Addresses(IConfiguration configuration, SecurityOptions security, bool running, TimeProvider clock)
    {
        const string title = "Adresa";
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
                yield return new(title, CheckState.Critical, $"„{url}“ nije adresa, na primer https://*:443.");
                continue;
            }
            yield return running ? new(title, CheckState.Ok, $"{url}. Aplikacija već radi, pa se port ne isprobava.")
                : Free(address.Port) is { } busy ? new(title, CheckState.Critical, $"{url}. Port {address.Port} ne može da se koristi: {busy}")
                : new(title, CheckState.Ok, $"{url}. Port {address.Port} je slobodan.");
            if (!address.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) continue;
            https = true;
            yield return Certificate(certificate.Exists() ? certificate : configuration.GetSection("Kestrel:Certificates:Default"), clock);
        }
        yield return security switch
        {
            { RequireHttps: true, Proxies.Count: > 0 } => new("Zaštita veze", CheckState.Ok, "HTTPS je obavezan i završava se na proksiju."),
            { RequireHttps: true } when https => new("Zaštita veze", CheckState.Ok, "HTTPS je obavezan."),
            { RequireHttps: true } => new("Zaštita veze", CheckState.Critical, "HTTPS je obavezan, a nijedna adresa nije https."),
            _ => new("Zaštita veze", CheckState.Warning, "HTTPS nije obavezan (Security:RequireHttps), pa lozinke mogu da putuju nezaštićene."),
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
        const string title = "Sertifikat";
        if (section["Path"] is not { Length: > 0 } path)
            return section["Subject"] is { Length: > 0 } subject
                ? new(title, CheckState.Warning, $"„{subject}“ iz Windows skladišta. Nalog NETWORK SERVICE mora da ima pravo na njegov privatni ključ.")
                : new(title, CheckState.Critical, "Nije upisan. Bez njega HTTPS ne radi.");
        if (!File.Exists(path)) return new(title, CheckState.Critical, $"Datoteka {path} ne postoji.");
        try
        {
            using var certificate = section["KeyPath"] is { Length: > 0 } key ? X509Certificate2.CreateFromPemFile(path, key)
                : X509CertificateLoader.LoadPkcs12FromFile(path, section["Password"], X509KeyStorageFlags.EphemeralKeySet);
            var days = (certificate.NotAfter - clock.GetLocalNow().DateTime).TotalDays;
            return !certificate.HasPrivateKey ? new(title, CheckState.Critical, "Datoteka nema privatni ključ.")
                : new(title, days < 14 ? CheckState.Critical : days < 30 ? CheckState.Warning : CheckState.Ok,
                    $"{certificate.GetNameInfo(X509NameType.SimpleName, false)}, {(days < 0 ? "istekao je" : "važi do")} {certificate.NotAfter:dd.MM.yyyy.}");
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return new(title, CheckState.Critical, $"Datoteka {path} ne može da se otvori. Proveri lozinku sertifikata. {ex.Message}");
        }
    }

    private static UpkeepCheck Clock(TimeProvider clock)
    {
        var now = clock.GetLocalNow();
        var text = $"Na serveru je {now:dd.MM.yyyy. HH:mm:ss}. Uporedi sa tačnim vremenom, jer se po njemu beleže manipulacije.";
        return clock.LocalTimeZone.BaseUtcOffset == TimeSpan.FromHours(1) ? new("Vreme", CheckState.Ok, text)
            : new("Vreme", CheckState.Warning, $"Vremenska zona servera je {clock.LocalTimeZone.DisplayName}, a ne srednjoevropska. {text}");
    }
}
