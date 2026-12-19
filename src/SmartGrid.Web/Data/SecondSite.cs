using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Npgsql;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Web.Data;

/// <summary>What one of the two databases says about itself.</summary>
/// <param name="Replica">It only follows the other database and cannot be written to.</param>
/// <param name="Timeline">Raised by PostgreSQL every time a copy becomes the main database. Zero while it is a copy.</param>
/// <param name="Now">By the clock of that database, UTC.</param>
public sealed record SiteView(bool Replica, int Timeline, LeaseInfo? Lease, DateTime Now);

/// <summary>Which location the third place knows as the one in control.</summary>
public sealed record SiteVote(string Location, DateTime ExpiresAt, bool Expired);

public enum SiteStep { Wait, Ask, Take }

/// <param name="Text">For the page of the waiting server.</param>
public sealed record SiteDecision(SiteStep Step, string Text);

/// <summary>
/// When a server may begin to control a region whose database has a copy at another location. The two databases cannot
/// stop each other by a lock, so everything rests on these rules: a copy takes over only after a silence that is longer
/// than any right that could have been given, and a database that has been left behind is never used again.
/// All times grow with the length of the right.
/// </summary>
/// <param name="Location">Where this server is.</param>
/// <param name="HasWitness">A third place has been set up. It may be out of reach at the moment.</param>
/// <param name="Automatic">Take over without people, which needs the third place.</param>
public sealed record SiteRules(string Location, TimeSpan Duration, bool HasWitness, bool Automatic)
{
    /// <summary>With a third place: longer than the right lasts.</summary>
    public TimeSpan SilenceWithWitness => Duration * 4 / 3;
    /// <summary>Without it, people say that the other location is off. Longer than <see cref="OwnRestart"/> and the right together.</summary>
    public TimeSpan SilenceWithPeople => Duration * 5;
    /// <summary>How long after its right has ended a location may go on by itself when nobody can tell whether the other one has taken over.</summary>
    public TimeSpan OwnRestart => Duration * 3;
    public TimeSpan OfferHolds => Duration * 4;
    /// <summary>Longer than <see cref="OfferHolds"/>, because the clocks of two databases differ a little.</summary>
    public TimeSpan OfferReturns => Duration * 8;
    /// <summary>A copy that was further behind than this when the other location fell silent is not used without people.</summary>
    public TimeSpan LateCopy => Duration * 4;

    /// <summary>The database of this server is a copy.</summary>
    /// <param name="silence">How long the copy has shown no new sign of the server in control, measured by this server.</param>
    /// <param name="peer">The other database, null when it does not answer.</param>
    /// <param name="witness">True when the third place answers.</param>
    public SiteDecision Copy(SiteView own, TimeSpan silence, SiteView? peer, bool witness, SiteVote? vote)
    {
        if (own.Lease is not { } lease) return new(SiteStep.Wait, L("Kopija baze još nema podatke o upravljanju. Sačekaj da kopiranje krene."));
        if (peer is { Replica: false, Lease: { Expired: false } active })
            return new(SiteStep.Wait, L($"Oblašću upravlja server {active.Name}{Where(active.Location)}. Ovaj server čeka na drugoj lokaciji, sa kopijom baze.")
                + (silence > LateCopy ? L($" Kopija ne dobija nove podatke. Poslednji su od {At(lease.RenewedAt(Duration))}. Proveri kopiranje baze.") : ""));
        if (witness && vote is { Expired: false } && vote.Location != Location)
            return new(SiteStep.Wait, L($"Po trećem glasu upravlja lokacija {vote.Location}. Kopija ima podatke do {At(lease.RenewedAt(Duration))}."));
        if (lease.OfferedTo == Location && own.Now - lease.ExpiresAt < OfferHolds)
            return new(SiteStep.Take, L($"Server {lease.Name} je predao upravljanje. Ovaj server ga preuzima."));

        var needed = HasWitness && Automatic ? SilenceWithWitness : SilenceWithPeople;
        var since = L($"Server {lease.Name}{Where(lease.Location)} se ne javlja. Kopija ima podatke do {At(lease.RenewedAt(Duration))}.");
        if (silence < needed) return new(SiteStep.Wait, L($"{since} Čeka se još {Math.Ceiling((needed - silence).TotalSeconds):0} s da se vidi da li će se javiti."));
        if (!HasWitness) return new(SiteStep.Ask, L($"{since} Upravljanje prelazi na ovu lokaciju tek kada to odobri dežurni."));
        if (!witness) return new(SiteStep.Ask, L($"{since} Ni treći glas se ne javlja, pa prelazak mora da odobri dežurni."));
        if (!Automatic) return new(SiteStep.Ask, L($"{since} Treći glas potvrđuje da ta lokacija ne upravlja. Prelazak odobrava dežurni."));
        if (vote is not null && vote.Location != Location && vote.ExpiresAt - lease.ExpiresAt > LateCopy)
            return new(SiteStep.Ask, L($"{since} Druga lokacija je radila i posle toga, do {At(vote.ExpiresAt)}, pa kopiji nedostaju podaci. Prelazak mora da odobri dežurni."));
        return new(SiteStep.Take, L($"{since} Treći glas potvrđuje da ta lokacija ne upravlja, pa ovaj server preuzima."));
    }

    /// <summary>The database of this server is the main one, or believes to be.</summary>
    public SiteDecision Main(SiteView own, SiteView? peer, bool witness, SiteVote? vote)
    {
        var lease = own.Lease;
        if (peer is { Replica: false })
        {
            if (peer.Timeline > own.Timeline)
            {
                var moved = peer.Lease is { } l ? L($", na server {l.Name}{Where(l.Location)}") : "";
                return new(SiteStep.Wait, L($"Upravljanje je prešlo na drugu lokaciju{moved}. Baza ove lokacije je ostala iza i više ne sme da se koristi. Administrator baze treba ponovo da je napravi kao kopiju."));
            }
            if (peer.Timeline == own.Timeline)
                return new(SiteStep.Wait, L("Baze na obe lokacije su glavne, a nijedna nije kopija druge. Dok administrator baze to ne ispravi, ne zna se koja važi."));
            if (peer.Lease is { Expired: false } other) return new(SiteStep.Wait, L($"Server {other.Name}{Where(other.Location)} još upravlja. Čeka se da stane."));
        }
        if (lease is { Expired: false }) return new(SiteStep.Wait, L($"Oblašću upravlja server {lease.Name}{Where(lease.Location)}. On produžava pravo na upravljanje, a ono sada važi do {At(lease.ExpiresAt)}."));
        if (lease?.OfferedTo is { } to && to != Location && own.Now - lease.ExpiresAt < OfferReturns)
            return new(SiteStep.Wait, L($"Upravljanje je predato lokaciji {to}. Ako ga ona ne preuzme, vraća se ovde posle {At(lease.ExpiresAt + OfferReturns)}."));
        if (witness && vote is not null && vote.Location != Location)
        {
            if (!vote.Expired) return new(SiteStep.Wait, L($"Po trećem glasu upravlja lokacija {vote.Location}."));
            if (peer is null) return new(SiteStep.Ask, L($"Po trećem glasu je poslednja upravljala lokacija {vote.Location}, a ona se ne javlja. Bazi ove lokacije možda nedostaju podaci, pa povratak mora da odobri dežurni."));
        }
        if (peer is not null || witness || lease is null) return new(SiteStep.Take, L("Ovaj server preuzima upravljanje."));
        // The other location could have taken over in the meantime, and nobody can tell.
        return !HasWitness && own.Now - lease.ExpiresAt < OwnRestart
            ? new(SiteStep.Take, L("Ovaj server preuzima upravljanje."))
            : new(SiteStep.Ask, L($"Server {lease.Name} je stao {At(lease.ExpiresAt)}, a druga lokacija se ne javlja. Ne zna se da li je ona u međuvremenu preuzela upravljanje, pa nastavak mora da odobri dežurni."));
    }

    internal static string Where(string location) => location == "" ? "" : L($" na lokaciji {location}");
    internal static string At(DateTime utc) => utc.ToLocalTime().ToString(DayTimeSecFormat);
}

/// <param name="Peer">The database at the other location.</param>
/// <param name="Witness">A small database at a third place. It only knows which location is in control.</param>
/// <param name="Area">The region, because one third place can serve all of them.</param>
public sealed record SiteOptions(string Peer, string? Witness, string Area)
{
    private const int MaxLocation = 40;

    /// <summary>Null when the region works at one location.</summary>
    public static SiteOptions? Read(IConfiguration configuration)
    {
        var (peer, witness, location) = (configuration["Failover:Peer"], configuration["Failover:Witness"], configuration["Node:Location"] ?? "");
        if (string.IsNullOrWhiteSpace(peer))
            return string.IsNullOrWhiteSpace(witness) ? null : throw new InvalidOperationException("Failover:Witness is of use only together with Failover:Peer.");
        if (string.IsNullOrEmpty(configuration["Failover:Key"]))
            throw new InvalidOperationException("Failover:Key must be given with Failover:Peer, because people may have to approve a takeover.");
        if (location == "" || location.Contains('|') || Encoding.UTF8.GetByteCount(location) > MaxLocation)
            throw new InvalidOperationException($"Node:Location must be given with Failover:Peer, without | and with at most {MaxLocation} bytes.");
        var area = configuration["Node:Role"] == "Center" ? "CENTAR" : configuration["Region:Code"] is { Length: > 0 } code ? code : "SVE";
        return new(peer, string.IsNullOrWhiteSpace(witness) ? null : witness, area);
    }
}

/// <summary>How the other location looks from the server in control.</summary>
/// <param name="Reachable">Its database answers.</param>
/// <param name="Replica">It follows this one.</param>
/// <param name="Behind">How much older its data is.</param>
/// <param name="Waiting">The server that waits there, null when there is none.</param>
/// <param name="Witness">Null when there is no third place.</param>
public sealed record SiteStatus(bool Reachable, bool Replica, TimeSpan? Behind, string? WaitingLocation, string? Waiting, bool? Witness)
{
    internal static readonly TimeSpan Fresh = TimeSpan.FromSeconds(10);

    /// <summary>Why the control cannot be handed over as planned, or null.</summary>
    public string? Obstacle => !Reachable ? L("Baza na drugoj lokaciji se ne javlja.")
        : !Replica ? L("Baza na drugoj lokaciji nije kopija ove.")
        : Behind is not { } behind || behind > Fresh ? L("Kopija baze kasni. Sačekaj da stigne ovu.")
        : Waiting is null ? L("Na drugoj lokaciji nijedan server ne čeka da preuzme.") : null;
}

/// <summary>
/// The other location of this region, seen from this server: before the start it tells whether the server may take over,
/// and while the server is in control it watches the copy and the third place. With a third place a command also needs
/// a fresh confirmation, from it or from the copy, because without both the other location may already be in control.
/// </summary>
public sealed class SecondSite
{
    private const string Now = "(now() AT TIME ZONE 'utc')", WaitingMark = "dms-ceka|";

    private readonly SiteOptions _options;
    private readonly ControlLease _lease;
    private readonly string _own, _peerWaiting, _peer;
    private readonly string? _witness;
    private readonly Lock _gate = new();
    private long _confirmedAt;
    private bool _required;
    private CancellationTokenSource? _holding;

    public SecondSite(SiteOptions options, ControlLease lease, string ownConnection)
    {
        (_options, _lease) = (options, lease);
        _own = Quick(ownConnection, "SmartGridDms, druga lokacija");
        _peerWaiting = Quick(options.Peer, $"{WaitingMark}{lease.Location}|{lease.Name}");
        _peer = Quick(options.Peer, "SmartGridDms, praćenje kopije");
        _witness = options.Witness is { } w ? Quick(w, "SmartGridDms, treći glas") : null;
        lease.Confirmed = () => Confirmed;
    }

    public string Location => _lease.Location;
    public bool HasWitness => _witness is not null;

    public SiteRules Rules(bool automatic) => new(Location, _lease.Duration, HasWitness, automatic);

    /// <summary>The last look at the other location, while this server is in control.</summary>
    public SiteStatus? Status { get; private set; }

    /// <summary>False when neither the third place nor the copy has confirmed lately that this location is in control.</summary>
    public bool Confirmed
    {
        get { lock (_gate) return !HasWitness || !_required || Stopwatch.GetElapsedTime(_confirmedAt) < _lease.Duration; }
    }

    private void Confirm(long askedAt)
    {
        lock (_gate)
        {
            _required = true;
            if (askedAt > _confirmedAt) _confirmedAt = askedAt;
        }
    }

    // ---- before the server is in control -----------------------------------------------------

    public Task<SiteView> ReadOwnAsync(CancellationToken cancel) => ReadAsync(_own, cancel);

    public Task<SiteView?> TryReadPeerAsync(bool waiting, CancellationToken cancel) => TryAsync<SiteView?>(async () => await ReadAsync(waiting ? _peerWaiting : _peer, cancel), null);

    private static async Task<SiteView> ReadAsync(string connectionString, CancellationToken cancel)
    {
        await using var connection = await OpenAsync(connectionString, cancel);
        bool replica;
        int timeline;
        DateTime now;
        // The first part of the name of the current log file is the timeline. A copy has no current file.
        await using (var read = new NpgsqlCommand(
            $"SELECT pg_is_in_recovery(), CASE WHEN pg_is_in_recovery() THEN '00000000' ELSE substr(pg_walfile_name(pg_current_wal_lsn()), 1, 8) END, {Now}", connection))
        await using (var row = await read.ExecuteReaderAsync(cancel))
        {
            await row.ReadAsync(cancel);
            (replica, timeline, now) = (row.GetBoolean(0), Convert.ToInt32(row.GetString(1), 16), DateTime.SpecifyKind(row.GetDateTime(2), DateTimeKind.Utc));
        }
        await using (var exists = new NpgsqlCommand("""SELECT to_regclass('"ControlLeases"') IS NOT NULL""", connection))
            if (await exists.ExecuteScalarAsync(cancel) is not true) return new(replica, timeline, null, now);
        return new(replica, timeline, await ControlLease.ReadAsync(connection, cancel), now);
    }

    /// <summary>Turns the copy into the main database. There is no way back: the other one has to be made anew as a copy of this.</summary>
    /// <returns>What went wrong, or null.</returns>
    public async Task<string?> PromoteAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(_own, cancel);
        await using var promote = new NpgsqlCommand("SELECT pg_promote(true, 60)", connection) { CommandTimeout = 90 };
        try { return await promote.ExecuteScalarAsync(cancel) is true ? null : L("Kopija baze nije postala glavna ni posle 60 s. Pogledaj dnevnik PostgreSQL servera."); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return L("Korisnik baze ne sme da proglasi kopiju glavnom bazom. Administrator baze treba da mu da pravo na funkciju pg_promote.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ObjectNotInPrerequisiteState)
        {
            return null; // another server of this location was faster
        }
    }

    /// <summary>
    /// The last moments before the other location was lost may be missing here. Until an administrator confirms that the
    /// network was checked, the equipment is only watched. The centre must also not take new entries for old ones.
    /// </summary>
    public async Task MarkTakeoverAsync(LeaseInfo from, CancellationToken cancel)
    {
        var note = JsonSerializer.Serialize(new RestoreNote("", from.RenewedAt(_lease.Duration), DateTime.UtcNow, from.Location == Location ? "" : from.Location));
        await using var connection = await OpenAsync(_own, cancel);
        await using var transaction = await connection.BeginTransactionAsync(cancel);
        // An older note that nobody has confirmed yet covers more than this one.
        await using var write = new NpgsqlCommand(
            """
            INSERT INTO "Settings" ("Key", "Value") VALUES (@instanceKey, @instance) ON CONFLICT ("Key") DO UPDATE SET "Value" = EXCLUDED."Value";
            INSERT INTO "Settings" ("Key", "Value") VALUES (@noteKey, @note) ON CONFLICT ("Key") DO NOTHING
            """, connection, transaction);
        write.Parameters.AddWithValue("instanceKey", SettingRow.Instance);
        write.Parameters.AddWithValue("instance", Guid.NewGuid().ToString());
        write.Parameters.AddWithValue("noteKey", SettingRow.Restored);
        write.Parameters.AddWithValue("note", note);
        await write.ExecuteNonQueryAsync(cancel);
        await transaction.CommitAsync(cancel);
    }

    // ---- the third place ---------------------------------------------------------------------

    /// <returns>Whether the third place answers, and what it knows.</returns>
    public Task<(bool Reachable, SiteVote? Vote)> TryReadVoteAsync(CancellationToken cancel) => _witness is null ? Task.FromResult((false, (SiteVote?)null)) : TryAsync(async () =>
    {
        await using var connection = await OpenWitnessAsync(cancel);
        await using var read = new NpgsqlCommand($"""SELECT "Location", "ExpiresAt", "ExpiresAt" <= {Now} FROM "SiteVotes" WHERE "Area" = @area""", connection);
        read.Parameters.AddWithValue("area", _options.Area);
        await using var row = await read.ExecuteReaderAsync(cancel);
        return (true, await row.ReadAsync(cancel) ? new SiteVote(row.GetString(0), DateTime.SpecifyKind(row.GetDateTime(1), DateTimeKind.Utc), row.GetBoolean(2)) : null);
    }, (false, null));

    /// <summary>
    /// Keeps the vote from the moment it was taken until <see cref="SiteWatch"/> starts, because turning the copy into
    /// the main database, a new version and loading the network may take longer than the vote lasts.
    /// </summary>
    public void HoldVote()
    {
        if (!HasWitness || _holding is not null) return;
        var holding = _holding = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!holding.IsCancellationRequested)
            {
                await TryTakeVoteAsync(false, CancellationToken.None);
                await Task.Delay(_lease.Duration / 5, holding.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        });
    }

    public void StopHoldingVote()
    {
        _holding?.Cancel();
        _holding = null;
    }

    /// <summary>Takes or renews the vote for this location.</summary>
    /// <param name="fromOther">Also when the other location had it last. A server in control must not do that by itself: the other one may have taken over meanwhile.</param>
    /// <returns>False when the other location has it, null when the third place does not answer.</returns>
    public Task<bool?> TryTakeVoteAsync(bool fromOther, CancellationToken cancel) => _witness is null ? Task.FromResult<bool?>(null) : TryAsync<bool?>(async () =>
    {
        // From the moment before the question, so that the right ends here before it ends there.
        var asked = Stopwatch.GetTimestamp();
        await using var connection = await OpenWitnessAsync(cancel);
        await using var take = new NpgsqlCommand(
            $"""
             INSERT INTO "SiteVotes" ("Area", "Location", "Server", "ExpiresAt") VALUES (@area, @location, @server, {Now} + @duration)
             ON CONFLICT ("Area") DO UPDATE SET "Location" = @location, "Server" = @server, "ExpiresAt" = {Now} + @duration
             WHERE "SiteVotes"."Location" = @location OR @fromOther AND "SiteVotes"."ExpiresAt" <= {Now}
             """, connection);
        take.Parameters.AddWithValue("area", _options.Area);
        take.Parameters.AddWithValue("location", Location);
        take.Parameters.AddWithValue("server", _lease.Name);
        take.Parameters.AddWithValue("duration", _lease.Duration);
        take.Parameters.AddWithValue("fromOther", fromOther);
        if (await take.ExecuteNonQueryAsync(cancel) != 1) return false;
        Confirm(asked);
        return true;
    }, null);

    /// <summary>On a planned handover the other location does not have to wait for the vote to expire.</summary>
    public Task<bool> TryReleaseVoteAsync(CancellationToken cancel) => _witness is null ? Task.FromResult(true) : TryAsync(async () =>
    {
        await using var connection = await OpenWitnessAsync(cancel);
        await using var release = new NpgsqlCommand($"""UPDATE "SiteVotes" SET "ExpiresAt" = {Now} WHERE "Area" = @area AND "Location" = @location""", connection);
        release.Parameters.AddWithValue("area", _options.Area);
        release.Parameters.AddWithValue("location", Location);
        await release.ExecuteNonQueryAsync(cancel);
        return true;
    }, false);

    private async Task<NpgsqlConnection> OpenWitnessAsync(CancellationToken cancel)
    {
        var connection = await OpenAsync(_witness!, cancel);
        try
        {
            await using var exists = new NpgsqlCommand("""SELECT to_regclass('"SiteVotes"') IS NOT NULL""", connection);
            if (await exists.ExecuteScalarAsync(cancel) is true) return connection;
            await using var create = new NpgsqlCommand(
                """CREATE TABLE IF NOT EXISTS "SiteVotes" ("Area" text PRIMARY KEY, "Location" text NOT NULL, "Server" text NOT NULL, "ExpiresAt" timestamp NOT NULL)""", connection);
            await create.ExecuteNonQueryAsync(cancel);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // ---- while the server is in control ------------------------------------------------------

    /// <summary>Looks at the copy and the third place.</summary>
    /// <returns>Why this server must stop, or null.</returns>
    public async Task<string?> WatchAsync(CancellationToken cancel)
    {
        // Without its own database this location cannot control anything, so it must not keep the vote from the other one.
        var alive = _lease.RenewedLately;
        var (peerTask, voteTask, waitingTask) = (TryReadPeerAsync(false, cancel), alive ? TryTakeVoteAsync(false, cancel) : Task.FromResult<bool?>(null), TryAsync(() => WaitingAsync(cancel), null));
        var (peer, vote, waiting) = (await peerTask, await voteTask, await waitingTask);
        // The other location had the vote once, but now it is seen to be only a copy.
        if (vote == false && peer is { Replica: true }) vote = await TryTakeVoteAsync(true, cancel);
        // The copy has seen a right that this server renewed at a known moment, so it was not silent then.
        if (peer is { Replica: true, Lease: { } seen } && seen.Holder == _lease.Holder && seen.Epoch == _lease.Epoch && _lease.RenewalAt(seen.ExpiresAt) is { } at) Confirm(at);

        var behind = peer is { Replica: true, Lease: { } copied } && _lease.LastExpiresAt is { } last ? Max(last - copied.ExpiresAt, TimeSpan.Zero) : (TimeSpan?)null;
        Status = new(peer is not null, peer is { Replica: true }, behind, waiting?.Location, waiting?.Name, HasWitness ? vote is not null : null);

        if (vote == false) return L("Treći glas je dat drugoj lokaciji.");
        if (peer is not { Replica: false }) return null;
        return (await TryAsync<SiteView?>(async () => await ReadOwnAsync(cancel), null)) is { } own && peer.Timeline > own.Timeline
            ? L("Druga lokacija je preuzela upravljanje.") : null;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <summary>A server that waits at the other location asks this database every few seconds how things are.</summary>
    private async Task<(string Location, string Name)?> WaitingAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(_own, cancel);
        await using var read = new NpgsqlCommand(
            $"""
             SELECT application_name FROM pg_stat_activity WHERE datname = current_database() AND usename = current_user
                 AND application_name LIKE '{WaitingMark}%' AND state_change > now() - @fresh ORDER BY state_change DESC LIMIT 1
             """, connection);
        read.Parameters.AddWithValue("fresh", _lease.Duration * 2);
        return await read.ExecuteScalarAsync(cancel) is string text && text[WaitingMark.Length..].Split('|', 2) is [var location, var name] && location != Location ? (location, name) : null;
    }

    private static string Quick(string connectionString, string name) =>
        new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = name, Timeout = 3, CommandTimeout = 3 }.ConnectionString;

    private static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancel)
    {
        var connection = new NpgsqlConnection(connectionString);
        try { await connection.OpenAsync(cancel); }
        catch { await connection.DisposeAsync(); throw; }
        return connection;
    }

    private static async Task<T> TryAsync<T>(Func<Task<T>> ask, T silent)
    {
        try { return await ask(); }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is TimeoutException) { return silent; }
    }
}

/// <summary>Watches the other location while this server is in control, and stops the server when that one has taken over.</summary>
public sealed class SiteWatch(SecondSite site, ControlLease lease, IHostApplicationLifetime lifetime, ILogger<SiteWatch> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        site.StopHoldingVote();
        using var timer = new PeriodicTimer(lease.Duration / 5);
        var confirmed = true;
        do
        {
            if (await site.WatchAsync(stoppingToken) is { } reason)
            {
                logger.LogCritical("{Reason} Stopping, so that two locations never control one region.", reason);
                lifetime.StopApplication();
                return;
            }
            if (site.Confirmed == confirmed) continue;
            confirmed = !confirmed;
            if (confirmed) logger.LogWarning("The right of this location to control is confirmed again");
            else logger.LogError("Neither the third place nor the copy confirms that this location is in control. Commands are refused.");
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (lease.HandTo is not null && !await site.TryReleaseVoteAsync(CancellationToken.None)) // it gives up by itself after a few seconds
            logger.LogWarning("The third place did not answer, so the other location has to wait for its vote to expire");
    }
}
