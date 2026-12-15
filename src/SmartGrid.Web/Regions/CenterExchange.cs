using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Regions;

/// <summary>The centre's side of the exchange.</summary>
public sealed class CenterExchange(IDbContextFactory<DmsDb> factory, TimeProvider clock, ILogger<CenterExchange> logger)
{
    /// <summary>A region that has been silent for this long is shown as unreachable, and its place may be taken by another server.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = [];

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public async Task<IResult> ReceiveAsync(string? code, string? key, RegionReport report, CancellationToken cancel)
    {
        if (code is null || key is null || !NodeOptions.CodePattern().IsMatch(code)) return Results.Unauthorized();
        await using var db = await factory.CreateDbContextAsync(cancel);
        // Checked before anybody may wait for this region.
        var hash = await db.Regions.Where(r => r.Code == code && r.Active).Select(r => r.KeyHash).FirstOrDefaultAsync(cancel);
        if (hash is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Hash(key)))) return Results.Unauthorized();

        var gate = _gates.GetOrAdd(code, _ => new(1, 1));
        await gate.WaitAsync(cancel);
        try
        {
            var region = await db.Regions.FirstAsync(r => r.Code == code, cancel);
            var now = clock.GetUtcNow().UtcDateTime;
            if (region.Instance != report.Instance)
            {
                if (region.Instance is not null && region.LastSeenAt > now - Silence)
                {
                    logger.LogError("Two servers report as region {Region}", code);
                    return Results.Conflict();
                }
                // Another database begins its journal anew, or continues an old one.
                region.Instance = report.Instance;
                region.LastEventId = await db.RegionEvents.Where(e => e.Region == code && e.Instance == report.Instance).MaxAsync(e => e.SourceId, cancel) ?? 0;
                // Its entries belong after the last one stored here, which it does not know yet.
                report = report with { Events = [] };
            }
            foreach (var e in report.Events.Where(e => e.Id > region.LastEventId).OrderBy(e => e.Id))
            {
                db.RegionEvents.Add(new()
                {
                    Region = code, Instance = report.Instance, SourceId = e.Id, Time = e.Time, RecordedAt = e.RecordedAt,
                    Source = OutageDesk.Clip(e.Source, 100), Text = OutageDesk.Clip(e.Text, 2000), Severity = e.Severity, Mode = e.Mode,
                });
                region.LastEventId = e.Id;
            }
            (region.LastSeenAt, region.StatusJson) = (now, JsonSerializer.Serialize(report.Status));
            await db.SaveChangesAsync(cancel);

            var users = await UsersAsync(db, code, cancel);
            var version = Hash(JsonSerializer.Serialize(users));
            return Results.Ok(new ExchangeReply(region.LastEventId, version, version == report.UsersVersion ? null : users));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Only those who may work in the region, and only what it needs to let them in.</summary>
    private static async Task<List<CentralUser>> UsersAsync(DmsDb db, string code, CancellationToken cancel)
    {
        var rows = await (from a in db.RegionAccess.AsNoTracking()
                          where a.Region == code
                          join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                          orderby u.Id
                          select new { User = u, a.Role }).ToListAsync(cancel);
        return [.. rows.Where(r => Roles.All.Contains(r.Role)).Select(r =>
        {
            var active = r.User is { Active: true, MustChangePassword: false };
            // Another role or password has to end the sessions that are open in the region.
            return new CentralUser(r.User.Id, r.User.UserName!, r.User.DisplayName, active ? r.User.PasswordHash : null, $"{r.User.SecurityStamp}:{r.Role}:{active}", r.Role, active);
        })];
    }
}

/// <summary>The centre's own journal.</summary>
public sealed class CenterLog(IDbContextFactory<DmsDb> factory) : IAuditLog
{
    public void Audit(string user, string text)
    {
        using var db = factory.CreateDbContext();
        db.RegionEvents.Add(new() { Time = GridStore.Now, RecordedAt = DateTime.UtcNow, Source = user, Text = text, Mode = OperatingMode.Live });
        db.SaveChanges();
    }
}
