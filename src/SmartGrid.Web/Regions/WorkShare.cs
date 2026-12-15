using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Regions;

/// <summary>What the region sends in one report, and what it will remember as sent once the centre has it.</summary>
public sealed record WorkBatch(IReadOnlyList<SharedOutage> Outages, IReadOnlyList<SharedOrder> Orders, IReadOnlyList<(string Key, string Hash)> Sent, bool More)
{
    public static readonly WorkBatch Empty = new([], [], [], false);
}

/// <summary>
/// Finds the outages and orders the centre does not have in their present form. Nothing is sent twice, unless the
/// centre may have lost it: once a day everything within the window is sent again.
/// </summary>
public sealed class WorkShare(IDbContextFactory<DmsDb> factory, WorkFeed feed, TimeProvider clock)
{
    /// <summary>Old enough for a report about the whole last year.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(400);
    private static readonly TimeSpan MinScan = TimeSpan.FromSeconds(5), FullScan = TimeSpan.FromMinutes(5), Forget = TimeSpan.FromHours(24);

    private readonly Dictionary<string, string> _sent = [];
    private readonly List<(string Key, string Hash, SharedOutage Item)> _outages = [];
    private readonly List<(string Key, string Hash, SharedOrder Item)> _orders = [];
    private long _version = -1;
    private DateTime _scannedAt = DateTime.MinValue, _forgottenAt = DateTime.MinValue;
    private string? _scope;

    public async Task<WorkBatch> NextAsync(GridEngine engine, CancellationToken cancel)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (now - _forgottenAt > Forget)
        {
            (_forgottenAt, _scannedAt) = (now, DateTime.MinValue);
            _sent.Clear();
        }
        var (version, scope) = (feed.Version, engine.Scope);
        if (scope != _scope || (version != _version && now - _scannedAt >= MinScan) || now - _scannedAt >= FullScan)
        {
            await ScanAsync(scope, engine.Snapshot.Time - Window, cancel);
            (_version, _scannedAt, _scope) = (version, now, scope);
        }
        var outages = _outages.Take(Exchange.WorkBatch).ToList();
        var orders = _orders.Take(Exchange.WorkBatch).ToList();
        return new([.. outages.Select(o => o.Item)], [.. orders.Select(o => o.Item)],
            [.. outages.Select(o => (o.Key, o.Hash)), .. orders.Select(o => (o.Key, o.Hash))],
            _outages.Count > outages.Count || _orders.Count > orders.Count);
    }

    /// <summary>The centre has stored the batch.</summary>
    public void Confirm(WorkBatch batch)
    {
        if (batch.Sent.Count == 0) return;
        foreach (var (key, hash) in batch.Sent) _sent[key] = hash;
        var done = batch.Sent.Select(s => s.Key).ToHashSet();
        _outages.RemoveAll(o => done.Contains(o.Key));
        _orders.RemoveAll(o => done.Contains(o.Key));
    }

    private async Task ScanAsync(string scope, DateTime since, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var outages = await db.Outages.AsNoTracking().Include(o => o.Stations).AsSplitQuery()
            .Where(o => o.Scope == scope && (o.EndedAt == null || o.StartedAt >= since)).OrderBy(o => o.Id).ToListAsync(cancel);
        var orders = await db.Orders.AsNoTracking().Include(o => o.Crew)
            .Where(o => o.Scope == scope && (o.CreatedAt >= since || (o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled))).OrderBy(o => o.Id).ToListAsync(cancel);
        _outages.Clear();
        _orders.Clear();
        foreach (var o in outages.Select(SharedOutage.Of))
            if (Changed("p:" + o.Key, o) is { } hash) _outages.Add(("p:" + o.Key, hash, o));
        foreach (var o in orders.Select(SharedOrder.Of))
            if (Changed($"n:{scope}:{o.Id}", o) is { } hash) _orders.Add(($"n:{scope}:{o.Id}", hash, o));
    }

    private string? Changed<T>(string key, T item)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(item))));
        return _sent.TryGetValue(key, out var sent) && sent == hash ? null : hash;
    }
}
