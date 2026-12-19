using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

public enum ShedStatus { Waiting, Accepted, Running, Ended, Refused, Cancelled }

/// <summary>
/// A request of the transmission operator for less power, from its EMS through the interface for other systems. The
/// dispatcher accepts it; then the blocks of feeders take turns by themselves until the end.
/// </summary>
public sealed class ShedRequestRow
{
    public int Id { get; set; }
    /// <summary>The identifier the EMS gave it, unique for that system.</summary>
    public string Reference { get; set; } = "";
    public string System { get; set; } = "";
    public double Mw { get; set; }
    /// <summary>Network time.</summary>
    public DateTime From { get; set; }
    public DateTime Until { get; set; }
    public int SlotMinutes { get; set; }
    public ShedStatus Status { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    /// <summary>The blocks fixed when it was accepted.</summary>
    public string? Blocks { get; set; }
    /// <summary>Number of the block that is off now.</summary>
    public int? BlockOff { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? EndedAt { get; set; }

    public bool Open => Status is ShedStatus.Waiting or ShedStatus.Accepted or ShedStatus.Running;

    public IReadOnlyList<ShedBlock> ReadBlocks() => Blocks is null ? [] : JsonSerializer.Deserialize<List<ShedBlock>>(Blocks) ?? [];

    /// <summary>Kilowatts the block that is off now had when the plan was made.</summary>
    public double OffKw => BlockOff is { } n ? ReadBlocks().FirstOrDefault(b => b.Number == n)?.Kw ?? 0 : 0;
}

/// <summary>The steps of an accepted request, shared by the watch, the page and the interface.</summary>
public static class ShedRequests
{
    public const int MaxHours = 24;
    public const string User = "Redukcija";

    public static string Text(this ShedStatus status) => status switch
    {
        ShedStatus.Waiting => L("čeka potvrdu dispečera"),
        ShedStatus.Accepted => L("prihvaćen, čeka početak"),
        ShedStatus.Running => L("u toku"),
        ShedStatus.Ended => L("završen"),
        ShedStatus.Refused => L("odbijen"),
        _ => L("otkazan"),
    };

    /// <summary>For other systems: short and without letters they may not handle.</summary>
    public static string Code(this ShedStatus status) => status switch
    {
        ShedStatus.Waiting => "ceka-potvrdu",
        ShedStatus.Accepted => "prihvacen",
        ShedStatus.Running => "u-toku",
        ShedStatus.Ended => "zavrsen",
        ShedStatus.Refused => "odbijen",
        _ => "otkazan",
    };

    /// <summary>The block that should be off at the given time, or null outside the request.</summary>
    public static int? BlockAt(ShedRequestRow row, int blocks, DateTime now)
    {
        if (blocks == 0 || now < row.From || now >= row.Until) return null;
        var slot = (int)((now - row.From).TotalMinutes / row.SlotMinutes);
        return slot % blocks + 1;
    }

    public static Task<int> CountWaitingAsync(DmsDb db) => db.ShedRequests.CountAsync(r => r.Status == ShedStatus.Waiting);

    /// <summary>
    /// Brings every accepted request to the block its schedule wants: the next block is switched off first and only
    /// then the one before it on, so the reduction never drops in between. Returns whether anything changed.
    /// </summary>
    public static async Task<bool> StepAsync(DmsDb db, GridEngine engine, Action<string, string> audit)
    {
        var now = engine.Snapshot.Time;
        var rows = await db.ShedRequests.Where(r => r.Status == ShedStatus.Accepted || r.Status == ShedStatus.Running).ToListAsync();
        var changed = false;
        foreach (var row in rows)
        {
            var blocks = row.ReadBlocks();
            var want = BlockAt(row, blocks.Count, now);
            if (want == row.BlockOff && !(want is null && now >= row.Until)) continue;
            var problems = new List<string>();
            if (want is { } next) problems.AddRange(Switch(engine, blocks.First(b => b.Number == next), off: true));
            if (row.BlockOff is { } before) problems.AddRange(Switch(engine, blocks.First(b => b.Number == before), off: false));
            var text = want is { } w ? L($"blok {w} isključen") + (row.BlockOff is { } b0 ? L($", blok {b0} ponovo uključen") : "")
                : row.BlockOff is { } b1 ? L($"blok {b1} ponovo uključen") : "";
            row.BlockOff = want;
            if (want is not null) row.Status = ShedStatus.Running;
            else if (now >= row.Until) (row.Status, row.EndedAt) = (ShedStatus.Ended, DateTime.UtcNow);
            if (problems.Count > 0) row.Note = Clip(string.Join(" ", new[] { row.Note }.Concat(problems).Where(t => !string.IsNullOrEmpty(t))));
            if (text != "") audit(User, L($"Redukcija {row.Reference}: {text}") + (problems.Count > 0 ? L($". {string.Join(" ", problems)}") : ""));
            changed = true;
        }
        if (changed) await db.SaveChangesAsync();
        return changed;
    }

    /// <summary>Switches the block that is off back on and closes the request.</summary>
    public static IReadOnlyList<string> Finish(ShedRequestRow row, GridEngine engine, ShedStatus status, string note)
    {
        var problems = row.BlockOff is { } n && row.ReadBlocks().FirstOrDefault(b => b.Number == n) is { } block ? Switch(engine, block, off: false) : [];
        (row.Status, row.BlockOff, row.EndedAt) = (status, null, DateTime.UtcNow);
        row.Note = Clip(string.Join(" ", new[] { row.Note, note }.Concat(problems).Where(t => !string.IsNullOrEmpty(t))));
        return problems;
    }

    /// <summary>Operates the head breakers of a block; a refused one is reported and the others still go.</summary>
    public static IReadOnlyList<string> Switch(GridEngine engine, ShedBlock block, bool off)
    {
        var problems = new List<string>();
        foreach (var f in block.Feeders)
        {
            if (f.HeadSwitch >= engine.Snapshot.Closed.Length || engine.Snapshot.Closed[f.HeadSwitch] != off) continue;
            var result = engine.Operate(f.HeadSwitch, !off, User);
            if (!result.Ok) problems.Add(L($"Izvod {f.Id} nije {(off ? L("isključen") : L("uključen"))}: {result.Message}."));
        }
        return problems;
    }

    public static string Serialize(IReadOnlyList<ShedBlock> blocks) => JsonSerializer.Serialize(blocks);

    private static string Clip(string text) => text.Length <= 2000 ? text : text[..2000];
}

/// <summary>Keeps the accepted requests on schedule.</summary>
public sealed class ShedWatch(GridHost host, IDbContextFactory<DmsDb> factory, WorkFeed feed, ILogger<ShedWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                if (await ShedRequests.StepAsync(db, host.Current, host.Audit)) feed.Notify();
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The load reduction could not be kept on schedule");
            }
        }
    }
}
