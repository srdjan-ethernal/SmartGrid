using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SmartGrid.Web.Data;

/// <summary>The one row that says which server of a region may control it, and until when.</summary>
public sealed class ControlLeaseRow
{
    public int Id { get; set; }
    public string Holder { get; set; } = "";
    /// <summary>Name of the server as people know it.</summary>
    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    /// <summary>Only ever grows. Whoever holds an older number has lost the right, even if it does not know it yet.</summary>
    public long Epoch { get; set; }
    public DateTime TakenAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <param name="Expired">By the database's clock, so that servers whose clocks disagree still agree on this.</param>
public sealed record LeaseInfo(string Holder, string Name, string Location, long Epoch, DateTime TakenAt, DateTime ExpiresAt, bool Expired);

/// <summary>Thrown when a server that has lost the right to control tries to write as if it still had it.</summary>
public sealed class LeaseLostException() : InvalidOperationException("Ovaj server više nema pravo upravljanja oblašću.");

/// <summary>
/// The right to control a region. Two servers share the region's PostgreSQL database: the active one renews the right
/// every few seconds, the standby takes it over only once it has expired. Every takeover raises the epoch, and every
/// command and every save checks the epoch in the same transaction, so a server that lost the right can neither send
/// a command nor overwrite what the new one has saved. Times are the database's, never the servers'.
/// </summary>
public sealed class ControlLease
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(15);
    private const string Now = "(now() AT TIME ZONE 'utc')";

    private readonly string _connectionString;

    public ControlLease(string connectionString, string name, string location, TimeSpan duration)
    {
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { ApplicationName = "SmartGridDms, pravo upravljanja" }.ConnectionString;
        (Name, Location, Duration) = (name, location, duration);
        Holder = $"{name}/{Environment.ProcessId}/{Guid.NewGuid().ToString("N")[..8]}";
    }

    public string Holder { get; }
    public string Name { get; }
    public string Location { get; }
    public TimeSpan Duration { get; }

    /// <summary>Zero until the right has been taken.</summary>
    public long Epoch { get; private set; }

    /// <summary>False before the database has been brought up to this version.</summary>
    public async Task<bool> TableExistsAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(cancel);
        await using var check = new NpgsqlCommand("""SELECT to_regclass('"ControlLeases"') IS NOT NULL""", connection);
        return await check.ExecuteScalarAsync(cancel) is true;
    }

    public async Task<LeaseInfo?> ReadAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(cancel);
        await using var read = new NpgsqlCommand(
            $"""SELECT "Holder", "Name", "Location", "Epoch", "TakenAt", "ExpiresAt", "ExpiresAt" <= {Now} FROM "ControlLeases" WHERE "Id" = 1""", connection);
        await using var row = await read.ExecuteReaderAsync(cancel);
        if (!await row.ReadAsync(cancel)) return null;
        return new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetInt64(3), Utc(row.GetDateTime(4)), Utc(row.GetDateTime(5)), row.GetBoolean(6));
    }

    /// <summary>Takes the right if nobody holds it or it has expired. Never from a server that still renews it.</summary>
    public async Task<bool> TryTakeAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(cancel);
        await using var take = new NpgsqlCommand(
            $"""
             INSERT INTO "ControlLeases" ("Id", "Holder", "Name", "Location", "Epoch", "TakenAt", "ExpiresAt")
             VALUES (1, @holder, @name, @location, 1, {Now}, {Now} + @duration)
             ON CONFLICT ("Id") DO UPDATE SET "Holder" = @holder, "Name" = @name, "Location" = @location,
                 "Epoch" = "ControlLeases"."Epoch" + 1, "TakenAt" = {Now}, "ExpiresAt" = {Now} + @duration
             WHERE "ControlLeases"."ExpiresAt" <= {Now}
             RETURNING "Epoch"
             """, connection);
        Parameters(take);
        take.Parameters.AddWithValue("name", Name);
        take.Parameters.AddWithValue("location", Location);
        if (await take.ExecuteScalarAsync(cancel) is not long epoch) return false;
        Epoch = epoch;
        return true;
    }

    /// <returns>False when another server has taken the right in the meantime.</returns>
    public async Task<bool> RenewAsync(CancellationToken cancel)
    {
        await using var connection = await OpenAsync(cancel);
        await using var renew = new NpgsqlCommand(
            $"""UPDATE "ControlLeases" SET "ExpiresAt" = {Now} + @duration WHERE "Id" = 1 AND "Holder" = @holder AND "Epoch" = @epoch""", connection);
        Parameters(renew);
        return await renew.ExecuteNonQueryAsync(cancel) == 1;
    }

    /// <summary>
    /// Renews the right while long work goes on before the application has started, such as a backup. The work is
    /// cancelled when another server takes over in spite of that.
    /// </summary>
    public async Task HoldAsync(Func<CancellationToken, Task> work, CancellationToken cancel)
    {
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        using var done = new CancellationTokenSource();
        var renewing = Epoch == 0 ? Task.CompletedTask : RenewUntilAsync();
        try { await work(lost.Token); }
        catch (OperationCanceledException) when (lost.IsCancellationRequested && !cancel.IsCancellationRequested) { throw new LeaseLostException(); }
        finally
        {
            await done.CancelAsync();
            await renewing;
        }

        async Task RenewUntilAsync()
        {
            while (true)
            {
                await Task.Delay(Duration / 5, done.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (done.IsCancellationRequested) return;
                try
                {
                    if (await RenewAsync(CancellationToken.None)) continue;
                    await lost.CancelAsync();
                    return;
                }
                catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { } // the work will find out by itself
            }
        }
    }

    /// <summary>On a planned stop the standby may take over at once instead of waiting for the right to expire.</summary>
    public async Task ReleaseAsync(CancellationToken cancel)
    {
        if (Epoch == 0) return;
        await using var connection = await OpenAsync(cancel);
        await using var release = new NpgsqlCommand(
            $"""UPDATE "ControlLeases" SET "ExpiresAt" = {Now} WHERE "Id" = 1 AND "Holder" = @holder AND "Epoch" = @epoch""", connection);
        Parameters(release);
        await release.ExecuteNonQueryAsync(cancel);
    }

    /// <summary>
    /// Call inside the transaction of a write that only the controlling server may make. It locks the right until the
    /// transaction ends, so a takeover waits for the write and then sees it.
    /// </summary>
    public async Task FenceAsync(DmsDb db, CancellationToken cancel)
    {
        var (holder, epoch) = (Holder, Epoch);
        var held = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "ControlLeases" SET "Epoch" = "Epoch" WHERE "Id" = 1 AND "Holder" = {holder} AND "Epoch" = {epoch} AND "ExpiresAt" > (now() AT TIME ZONE 'utc')""", cancel);
        if (held != 1) throw new LeaseLostException();
    }

    private void Parameters(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("holder", Holder);
        command.Parameters.AddWithValue("epoch", Epoch);
        command.Parameters.AddWithValue("duration", Duration);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancel)
    {
        var connection = new NpgsqlConnection(_connectionString);
        try { await connection.OpenAsync(cancel); }
        catch { await connection.DisposeAsync(); throw; }
        return connection;
    }

    private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);
}

/// <summary>Renews the right while the server runs, stops the server when it has lost it, and gives it up on a planned stop.</summary>
public sealed class ControlLeaseKeeper(ControlLease lease, IHostApplicationLifetime lifetime, ILogger<ControlLeaseKeeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(lease.Duration / 5);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (await lease.RenewAsync(stoppingToken)) continue;
                logger.LogCritical("Another server has taken over the control of this region. Stopping, so that two of them never control it.");
                lifetime.StopApplication();
                return;
            }
            catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
            {
                // Commands and saves are refused meanwhile, because they need the database too.
                logger.LogWarning("The database does not answer, the right to control cannot be renewed: {Reason}", ex.Message);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try { await lease.ReleaseAsync(cancellationToken); }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex) || ex is OperationCanceledException)
        {
            logger.LogWarning("The right to control could not be given up, the standby takes over once it expires: {Reason}", ex.Message);
        }
    }
}
