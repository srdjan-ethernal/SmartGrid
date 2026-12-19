using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Upkeep;

public enum CheckState { Ok, Warning, Critical }

/// <summary>One thing that has to be in order before and during real work.</summary>
public sealed record UpkeepCheck(string Title, CheckState State, string Text);

/// <summary>Knows whether this server is fit for real work. Kept in memory, because every page shows it to administrators.</summary>
/// <param name="retention">Only in a region.</param>
/// <param name="site">Only when there is another location.</param>
public sealed class UpkeepState(Backups backups, Transport transport, SecurityOptions security, JournalSeal seal, BackupOptions options, IDbContextFactory<DmsDb> factory,
    TimeProvider clock, Retention? retention = null, SecondSite? site = null)
{
    /// <summary>Certificates are renewed by people, who need time for it.</summary>
    private const int CertificateWarningDays = 30, CertificateCriticalDays = 14;

    public IReadOnlyList<UpkeepCheck> Checks { get; private set; } = [];
    public int Critical => Checks.Count(c => c.State == CheckState.Critical);

    /// <summary>The database was made from a copy, and nobody has confirmed yet that the network was checked after that.</summary>
    public RestoreNote? Restored { get; private set; }

    public event Action? Changed;

    /// <summary>Call after the database is ready and before anybody can give a command.</summary>
    public void Load()
    {
        using var db = factory.CreateDbContext();
        Restored = db.Settings.AsNoTracking().FirstOrDefault(s => s.Key == SettingRow.Restored) is { } row ? JsonSerializer.Deserialize<RestoreNote>(row.Value) : null;
    }

    public async Task RefreshAsync(CancellationToken cancel = default)
    {
        var checks = new List<UpkeepCheck> { Backup(), Trial() };
        if (Space() is { } space) checks.Add(space);
        checks.AddRange(Connection());
        if (site is not null) checks.AddRange(OtherLocation(site));
        checks.Add(security.TwoFactorRoles.Count > 0
            ? new(L("Prijava u dva koraka"), CheckState.Ok, L("Traži se uz lozinku i kod sa telefona."))
            : new(L("Prijava u dva koraka"), CheckState.Warning, L("Isključena je, pa je za komande dovoljna lozinka (Security:TwoFactor).")));
        checks.Add(seal.Keyed
            ? new(L("Pečat dnevnika"), CheckState.Ok, L("Izračunava se sa ključem koji nije u bazi."))
            : new(L("Pečat dnevnika"), CheckState.Warning, L("Nema ključa (Security:JournalKey), pa bi neko ko ima pristup bazi mogao da izmeni dnevnik i ponovo izračuna pečat.")));
        if (retention is not null)
        {
            checks.Add(security.CommandNetworks.Count > 0
                ? new(L("Odakle se daju komande"), CheckState.Ok, L("Samo iz navedenih mreža."))
                : new(L("Odakle se daju komande"), CheckState.Warning, L("Sa svakog računara koji može da otvori aplikaciju (Security:CommandNetworks).")));
            var forever = (await retention.RulesAsync(cancel)).Where(r => r.Days is null).Select(r => Retention.Name(r.Data).ToLowerInvariant()).ToList();
            checks.Add(forever.Count == 0
                ? new(L("Rokovi čuvanja"), CheckState.Ok, L("Upisani su za sve podatke o ljudima."))
                : new(L("Rokovi čuvanja"), CheckState.Warning, L($"Bez roka su: {string.Join(", ", forever)}.")));
        }
        Checks = checks;
        Changed?.Invoke();
    }

    /// <summary>The administrator has seen to everything that was not in the copy.</summary>
    internal async Task ConfirmRestoredAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Settings.Where(s => s.Key == SettingRow.Restored).ExecuteDeleteAsync();
        Restored = null;
        Changed?.Invoke();
    }

    private UpkeepCheck Backup()
    {
        var title = L("Rezervna kopija");
        if (options.Folder is null) return new(title, CheckState.Critical, L("Ne pravi se. Upiši fasciklu na drugom disku ili serveru (Backup:Folder)."));
        if (backups.Failure is { } failure) return new(title, CheckState.Critical, L($"Poslednji pokušaj u {backups.FailedAt?.ToLocalTime():HH:mm} nije uspeo: {failure}"));
        if (backups.List().FirstOrDefault() is not { } last) return new(title, backups.Running ? CheckState.Warning : CheckState.Critical, backups.Running ? L("Prva se upravo pravi.") : L("Još nijedna nije napravljena."));
        var (now, taken) = (clock.GetLocalNow().DateTime, last.TakenAt.ToLocalTime());
        // A large database takes a while to copy.
        return options.IsDue(taken, now) && now - options.Planned(now) > TimeSpan.FromHours(3)
            ? new(title, CheckState.Critical, L($"Kasni. Poslednja je od {Labels.Time(taken)}."))
            : new(title, CheckState.Ok, L($"Poslednja je od {Labels.Time(taken)}."));
    }

    private UpkeepCheck Trial()
    {
        var title = L("Proba vraćanja");
        var last = backups.List().FirstOrDefault();
        return last is null ? new(title, CheckState.Warning, L("Nema kopije koja bi se isprobala."))
            : last.JournalBrokenAt is { } at ? new(title, CheckState.Critical, L($"Kopija je ista kao baza, ali je lanac dnevnika u bazi prekinut kod zapisa {at}. Proveri dnevnik."))
            : new(title, last.Restored ? CheckState.Ok : CheckState.Critical, last.Check);
    }

    private static IEnumerable<UpkeepCheck> OtherLocation(SecondSite site)
    {
        var title = L("Druga lokacija");
        if (site.Status is not { } s)
        {
            yield return new(title, CheckState.Warning, L("Još nije proverena."));
            yield break;
        }
        yield return s switch
        {
            { Reachable: false } => new(title, CheckState.Critical, L("Baza na drugoj lokaciji se ne javlja, pa se ne zna da li se promene tamo kopiraju.")),
            { Replica: false } => new(title, CheckState.Critical, L("Baza na drugoj lokaciji nije kopija ove. Dok je administrator baze ponovo ne napravi kao kopiju, gubitak ove lokacije znači i gubitak svih novih podataka.")),
            { Behind: null } => new(title, CheckState.Critical, L("Kopija baze na drugoj lokaciji nema podatke o upravljanju.")),
            { Behind: { } behind } when behind > TimeSpan.FromMinutes(1) => new(title, CheckState.Critical, L($"Kopija baze kasni {Late(behind)}. Proveri kopiranje.")),
            { Behind: { } behind } when behind > SiteStatus.Fresh => new(title, CheckState.Warning, L($"Kopija baze kasni {Late(behind)}.")),
            { Waiting: null } => new(title, CheckState.Warning, L("Kopija baze je sveža, ali tamo nijedan server ne čeka da preuzme.")),
            _ => new(title, CheckState.Ok, L($"Kopija baze je sveža. Na lokaciji {s.WaitingLocation} čeka server {s.Waiting}.")),
        };
        yield return s.Witness switch
        {
            null => new(L("Treći glas"), CheckState.Warning, L("Nije podešen (Failover:Witness), pa posle gubitka ove lokacije prelazak mora da odobri dežurni.")),
            false => new(L("Treći glas"), CheckState.Critical, L("Ne javlja se. Dok ga nema, komande zavise samo od veze sa kopijom baze.")),
            true => new(L("Treći glas"), CheckState.Ok, L("Javlja se i potvrđuje da ova lokacija upravlja.")),
        };
    }

    private static string Late(TimeSpan time) => time.TotalMinutes < 2 ? $"{time.TotalSeconds:0} s" : time.TotalHours < 2 ? $"{time.TotalMinutes:0} min" : $"{time.TotalHours:0} h";

    private UpkeepCheck? Space()
    {
        var title = L("Prostor za kopije");
        if (options.Folder is not { } folder) return null;
        try
        {
            var free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(folder)! : folder).AvailableFreeSpace;
            var need = backups.List().FirstOrDefault()?.Size ?? 0;
            using var db = factory.CreateDbContext();
            var same = DatabaseCopy.Of(db).SharesDiskWith(folder);
            return new(title, free < 3 * need ? CheckState.Critical : same ? CheckState.Warning : CheckState.Ok,
                L($"Slobodno je {Size(free)}{(need == 0 ? "" : L($", a jedna kopija zauzima {Size(need)}"))}.{(same ? L(" Kopije su na istom disku kao baza, pa bi se sa njim izgubile i one.") : "")}"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null; // a folder on another server does not always tell
        }
    }

    private IEnumerable<UpkeepCheck> Connection()
    {
        var title = L("Zaštita veze");
        yield return transport switch
        {
            { OpenToNetwork: true } => new(title, CheckState.Critical, L("Aplikacija je na mreži bez HTTPS-a, pa lozinke i podaci putuju nezaštićeni. Podesi sertifikat i Security:RequireHttps.")),
            { Required: true, HasHttps: false } when security.Proxies.Count > 0 => new(title, CheckState.Ok, L("HTTPS je obavezan. Završava se na proksiju, pa rok njegovog sertifikata ovde ne može da se vidi.")),
            { Required: true, HasHttps: false } => new(title, CheckState.Critical, L("HTTPS je obavezan, ali ovaj server nema HTTPS adresu, niti je upisan proksi (Security:Proxies).")),
            { Required: true } => new(title, CheckState.Ok, L("HTTPS je obavezan.")),
            { HasHttps: true } => new(title, CheckState.Warning, L("HTTPS radi, ali nije obavezan (Security:RequireHttps).")),
            _ => new(title, CheckState.Warning, L("Aplikacija se otvara samo na ovom serveru. Pre rada preko mreže podesi HTTPS.")),
        };
        if (!transport.HasHttps) yield break;
        if (transport.Certificate is not { } certificate)
        {
            yield return new(L("Sertifikat"), CheckState.Warning, L("Rok još nije proveren."));
            yield break;
        }
        var days = (certificate.Until - clock.GetLocalNow().DateTime).TotalDays;
        yield return new(L("Sertifikat"), days < CertificateCriticalDays ? CheckState.Critical : days < CertificateWarningDays ? CheckState.Warning : CheckState.Ok,
            L($"{certificate.Subject}, izdao {certificate.Issuer}, {(days < 0 ? L("istekao je") : L("važi do"))} {ShowDay(certificate.Until)}"));
    }

    public static string Size(long bytes) => bytes < 1L << 20 ? $"{bytes / 1024.0:N0} KB" : bytes < 1L << 30 ? $"{bytes / 1048576.0:N1} MB" : $"{bytes / 1073741824.0:N1} GB";
}

/// <summary>Every minute: makes the daily copy when its time comes, deletes what is past its time and looks at the state of the server.</summary>
/// <param name="retention">Only in a region.</param>
public sealed class UpkeepService(Backups backups, UpkeepState state, Transport transport, IAuditLog log, TimeProvider clock, ILogger<UpkeepService> logger, Retention? retention = null)
    : BackgroundService
{
    public const string Source = "Održavanje";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1), AgainAfter = TimeSpan.FromHours(1), CertificateEvery = TimeSpan.FromHours(1);

    private DateTime _certificateAt = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The server takes its addresses only after the services have started.
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await TickAsync(stoppingToken); }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("The daily work was put off: {Reason}", ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task TickAsync(CancellationToken cancel)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (now - _certificateAt >= CertificateEvery)
        {
            await transport.RefreshAsync(cancel);
            _certificateAt = now;
        }
        await state.RefreshAsync(cancel);
        if (backups.Options.Folder is not null && (backups.FailedAt is not { } failed || now - failed >= AgainAfter)
            && backups.Options.IsDue(backups.List().FirstOrDefault()?.TakenAt.ToLocalTime(), now.ToLocalTime()))
        {
            await MakeAsync(backups, log, Source, L("Po rasporedu"), cancel);
            await state.RefreshAsync(cancel);
        }
        if (retention is not null) await retention.RunDailyAsync(cancel);
    }

    internal static async Task<CommandResult> MakeAsync(Backups backups, IAuditLog log, string user, string reason, CancellationToken cancel)
    {
        var (copy, error) = await backups.RunAsync(reason, cancel);
        if (copy is null)
        {
            log.Audit(user, L($"Rezervna kopija nije uspela: {error}"));
            return new(false, L($"Kopija nije napravljena. {error}"));
        }
        var result = $"{copy.File}, {UpkeepState.Size(copy.Size)}. {copy.Check}";
        log.Audit(user, L($"Napravljena rezervna kopija {result}"));
        return new(true, L($"Napravljena je kopija {result}"));
    }
}

/// <summary>What an administrator does on the page about the server. Every method checks the role again.</summary>
/// <param name="retention">Only in a region.</param>
/// <param name="site">Only when there is another location.</param>
public sealed class UpkeepDesk(AccessGuard guard, Backups backups, UpkeepState state, IAuditLog log, IHostApplicationLifetime lifetime, ILogger<UpkeepDesk> logger,
    Retention? retention = null, SecondSite? site = null, ControlLease? lease = null)
{
    private static CommandResult Denied => new(false, L("Ovo može samo administrator."));

    /// <summary>Null when there is none, or it has not been looked at yet.</summary>
    public SiteStatus? OtherLocation => site?.Status;

    /// <summary>
    /// Stops this server so that the one at the other location takes over without losing anything: the offer is the last
    /// thing written here, so a copy that shows it has everything before it.
    /// </summary>
    public async Task<CommandResult> HandOverAsync()
    {
        if (await AdminAsync() is not { } user) return Denied;
        if (site is null || lease is null || site.Status is not { } status) return new(false, L("Druga lokacija nije podešena ili još nije proverena."));
        if (status.Obstacle is { } obstacle) return new(false, L($"Predaja nije moguća. {obstacle}"));
        if (backups.Running) return new(false, L("Pravi se rezervna kopija. Sačekaj da se završi."));
        log.Audit(user, L($"Upravljanje se predaje lokaciji {status.WaitingLocation}, serveru {status.Waiting}"));
        logger.LogWarning("Handing over the control to {Location}, ordered by {User}", status.WaitingLocation, user);
        lease.HandTo = status.WaitingLocation;
        _ = StopAsync();
        return new(true, L($"Predaje se lokaciji {status.WaitingLocation}. Ovaj server staje."));
    }

    /// <summary>A little later, so that whoever ordered it still sees the answer.</summary>
    private async Task StopAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        lifetime.StopApplication();
    }

    public async Task<IReadOnlyList<BackupInfo>> CopiesAsync() => await AdminAsync() is null ? [] : backups.List();

    public async Task<IReadOnlyList<KeepRule>> RulesAsync() => retention is null || await AdminAsync() is null ? [] : await retention.RulesAsync();

    /// <summary>Goes on when the page is closed.</summary>
    public async Task<CommandResult> MakeCopyAsync()
    {
        if (await AdminAsync() is not { } user) return Denied;
        if (backups.Running) return new(false, L("Rezervna kopija se već pravi."));
        var result = await UpkeepService.MakeAsync(backups, log, user, L("Na zahtev"), CancellationToken.None);
        await state.RefreshAsync();
        return result;
    }

    /// <returns>Records that would be deleted at once, null when the rule is not allowed.</returns>
    public async Task<int?> PreviewAsync(KeptData data, int days) =>
        retention is null || days is < Retention.MinDays or > Retention.MaxDays || await AdminAsync() is null ? null : await retention.CountAsync(data, days);

    /// <param name="days">Null: keep for ever.</param>
    public async Task<CommandResult> KeepAsync(KeptData data, int? days)
    {
        if (await AdminAsync() is not { } user) return Denied;
        if (retention is null) return new(false, L("Centar ne čuva ove podatke."));
        if (days is < Retention.MinDays or > Retention.MaxDays) return new(false, L($"Rok mora da bude od {Retention.MinDays} do {Retention.MaxDays} dana."));
        var before = (await retention.RulesAsync()).First(r => r.Data == data).Days;
        if (before == days) return new(true, L("Rok je isti."));
        await retention.SetAsync(data, days);
        string Text(int? d) => d is null ? L("bez roka") : L($"{d} dana");
        log.Audit(user, L($"{Retention.Name(data)}: rok čuvanja {Text(days)}, ranije {Text(before)}"));
        var deleted = days is null ? 0 : await retention.RunAsync();
        await state.RefreshAsync();
        return new(true, days is null ? L("Rok je ukinut, ništa se više ne briše.") : L($"Rok je sačuvan. Obrisano zapisa: {deleted:N0}."));
    }

    public async Task<CommandResult> ConfirmRestoredAsync()
    {
        if (await AdminAsync() is not { } user) return Denied;
        if (state.Restored is not { } note) return new(true, "");
        await state.ConfirmRestoredAsync();
        log.Audit(user, L($"Potvrđeno da je mreža proverena. {note.Cause}"));
        return new(true, L("Provera je zabeležena."));
    }

    private async Task<string?> AdminAsync() => (await guard.RequireAsync([Roles.Administrator]))?.UserName;
}
