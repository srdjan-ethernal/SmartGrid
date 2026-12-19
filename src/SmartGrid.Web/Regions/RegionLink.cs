using SmartGrid.Core;
using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Regions;

/// <summary>
/// The region's side of the exchange. When the centre is away, the region goes on with the users it has, and the
/// journal entries wait in its own database.
/// </summary>
public sealed class RegionLink(NodeOptions node, GridHost host, DutyRoster roster, PersistenceHealth health, IDbContextFactory<DmsDb> factory,
    IHttpClientFactory http, ILogger<RegionLink> logger, WorkShare share, AssetReports assets) : BackgroundService
{
    public const string Client = "centar";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);

    private Guid _instance;
    private long? _confirmed;
    private string? _usersVersion;
    private IReadOnlyList<string> _conflicts = [];
    private (GridEngine Engine, DateTime At, AssetSummary Summary)? _assets;

    /// <summary>When the centre stopped answering, null while it answers.</summary>
    public DateTime? AwaySince { get; private set; }
    public string Reason { get; private set; } = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (node.Center is null) return;
        // The server answers its own people first.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = Interval;
            try
            {
                if (await ExchangeAsync(stoppingToken)) wait = TimeSpan.Zero;
                if (AwaySince is not null) logger.LogInformation("The centre answers again");
                (AwaySince, Reason) = (null, "");
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                if (AwaySince is null) logger.LogWarning(ex, "The exchange with the centre failed");
                AwaySince ??= DateTime.Now;
                Reason = ex switch
                {
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => L("Centar ne prihvata ključ ove oblasti."),
                    HttpRequestException { StatusCode: HttpStatusCode.Conflict } => L("U centru je pod istom oznakom već prijavljen drugi server."),
                    _ => "",
                };
                wait = RetryAfter;
            }
            await Task.Delay(wait, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <returns>True when there is more to send at once.</returns>
    private async Task<bool> ExchangeAsync(CancellationToken cancel)
    {
        if (_instance == Guid.Empty) _instance = await InstanceAsync(cancel);
        var events = new List<ExchangeEvent>();
        // Until the centre says where it has stopped, there is nothing to send.
        if (_confirmed is { } last)
        {
            await using var db = await factory.CreateDbContextAsync(cancel);
            events = [.. (await db.Events.AsNoTracking().Where(e => e.Id > last).OrderBy(e => e.Id).Take(Exchange.Batch).ToListAsync(cancel))
                .Select(e => new ExchangeEvent(e.Id, e.Time, e.RecordedAt, e.Source, e.Text, e.Severity, e.Mode))];
        }
        var world = host.World;
        var status = RegionStatus.Of(world, roster.State, health.FailingSince is not null, _conflicts);
        await using (var db = await factory.CreateDbContextAsync(cancel)) status = status with { Rollout = await RolloutRules.SummaryAsync(db, world, cancel) };
        status = status with { Assets = await AssetsAsync(world.Engine) };
        var work = _confirmed is null ? WorkBatch.Empty : await share.NextAsync(world.Engine, cancel);
        using var client = http.CreateClient(Client);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(node.Center!, Exchange.Path))
        {
            Content = JsonContent.Create(new RegionReport(_instance, status, events, _usersVersion) { Outages = work.Outages, Orders = work.Orders }),
        };
        request.Headers.Add(Exchange.CodeHeader, node.Code);
        request.Headers.Add(Exchange.KeyHeader, node.Key);
        using var response = await client.SendAsync(request, cancel);
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<ExchangeReply>(cancel) ?? throw new InvalidDataException("The centre sent nothing.");
        if (reply.Users is { } users) _conflicts = await TakeOverAsync(users, cancel);
        _usersVersion = reply.UsersVersion;
        var first = _confirmed is null;
        _confirmed = reply.LastEventId;
        share.Confirm(work);
        return first || events.Count == Exchange.Batch || work.More;
    }

    /// <summary>Worked out at most once a minute, because a large network takes a moment.</summary>
    private async Task<AssetSummary> AssetsAsync(GridEngine engine)
    {
        if (_assets is { } known && known.Engine == engine && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(1)) return known.Summary;
        var book = await assets.ReadSharedAsync(engine);
        var used = book.Assets.Where(v => v.Asset.Status == AssetStatus.InService).ToList();
        var summary = new AssetSummary(used.Count, used.Count(v => v.Assessment.Condition >= AssetCondition.Poor),
            used.Count(v => v.Assessment.Risk >= AssetRisk.High), book.Jobs.Count(j => j.DueOn < book.Today));
        _assets = (engine, DateTime.UtcNow, summary);
        return summary;
    }

    private async Task<Guid> InstanceAsync(CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        if (await db.Settings.FindAsync([SettingRow.Instance], cancel) is { } row) return Guid.Parse(row.Value);
        var instance = Guid.NewGuid();
        db.Settings.Add(new() { Key = SettingRow.Instance, Value = instance.ToString() });
        await db.SaveChangesAsync(cancel);
        return instance;
    }

    /// <summary>Makes the copies of central accounts the same as in the centre. Local accounts are never touched.</summary>
    /// <returns>Names that are taken by a local account.</returns>
    private async Task<IReadOnlyList<string>> TakeOverAsync(IReadOnlyList<CentralUser> users, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var normalizer = new UpperInvariantLookupNormalizer();
        var rows = await db.Users.ToListAsync(cancel);
        var local = rows.Where(u => !u.Central).Select(u => u.NormalizedUserName).ToHashSet();
        var copies = rows.Where(u => u.Central).ToDictionary(u => u.Id);
        var (conflicts, notes) = (new List<string>(), new List<string>());
        foreach (var user in users)
        {
            if (!Roles.All.Contains(user.Role)) continue;
            var name = normalizer.NormalizeName(user.UserName);
            if (local.Contains(name))
            {
                conflicts.Add(user.UserName);
                continue;
            }
            if (!copies.Remove(user.Id, out var copy))
            {
                db.Users.Add(copy = new DmsUser { Id = user.Id, Central = true, LockoutEnabled = true });
                notes.Add(L($"Nalog {user.UserName} preuzet iz centra, uloga {user.Role}"));
            }
            else if (copy.Role != user.Role) notes.Add(L($"Nalog {user.UserName} u centru dobio ulogu {user.Role}"));
            else if (copy.Active != user.Active) notes.Add(L($"Nalog {user.UserName} u centru {(user.Active ? L("aktiviran") : L("deaktiviran"))}"));
            (copy.UserName, copy.NormalizedUserName, copy.DisplayName) = (user.UserName, name, user.DisplayName);
            (copy.PasswordHash, copy.SecurityStamp, copy.Role, copy.Active) = (user.PasswordHash, user.SecurityStamp, user.Role, user.Active);
        }
        // Whoever is not in the list any more has lost access, but the journal still refers to the name.
        foreach (var gone in copies.Values.Where(u => u.Active || u.PasswordHash is not null))
        {
            (gone.Active, gone.PasswordHash, gone.SecurityStamp) = (false, null, Guid.NewGuid().ToString());
            notes.Add(L($"Nalogu {gone.UserName} u centru oduzet pristup ovoj oblasti"));
        }
        await db.SaveChangesAsync(cancel);
        foreach (var note in notes) host.Audit("Centar", note);
        return conflicts;
    }
}
