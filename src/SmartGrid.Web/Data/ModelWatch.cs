using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>Everything the models look at by themselves: new reports of customers, notes of crews and recordings of relays.</summary>
public sealed class ModelReader(GridHost host, IDbContextFactory<DmsDb> factory, ModelBook book, LanguageModel language, WorkFeed feed)
{
    private const int AtOnce = 20;
    /// <summary>Notes older than this are history and nobody waits for them.</summary>
    private const int NoteDays = 30;

    /// <returns>How many it has read.</returns>
    public async Task<int> ReadAsync(CancellationToken cancel = default)
    {
        var engine = host.Current;
        var count = 0;
        if (book.Runs(WaveModel.Name)) count += await WavesAsync(engine, cancel);
        if (book.Runs(LanguageTasks.Name))
        {
            var alive = await language.IsAliveAsync(cancel);
            count += await CallsAsync(engine, alive, cancel);
            count += await NotesAsync(engine, alive, cancel);
        }
        if (count > 0) feed.Notify();
        return count;
    }

    private async Task<int> CallsAsync(GridEngine engine, bool alive, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var scope = engine.Scope;
        // What the lists of words have read meanwhile is read again once the model runs.
        var calls = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ClosedAt == null && c.Note != "" && c.Note != PublicOnly
            && !db.ModelAnswers.Any(a => a.Scope == scope && a.Task == "call" && a.Subject == c.Id.ToString() && (!a.ByRules || !alive || a.Verdict != ModelVerdict.None)))
            .OrderByDescending(c => c.Id).Take(AtOnce).ToListAsync(cancel);
        foreach (var call in calls)
        {
            var text = call.Note.StartsWith(PublicOnly, StringComparison.Ordinal) ? call.Note[PublicOnly.Length..].Trim() : call.Note;
            var read = await language.CallAsync(text, cancel);
            await RecordAsync(engine, "call", call.Id, text, JsonSerializer.Serialize(read.Value, ModelBook.Json), read.Confidence, read.ByRules, cancel);
            if (read.Value.Danger && call.Kind != CallKind.Danger && book.Shown(LanguageTasks.Name))
                host.Audit(L("Model"), L($"Prijava {call.Id} kod {call.Station} možda javlja opasnost: {string.Join(", ", read.Value.Signs.Select(LanguageTasks.SignText))}"));
        }
        return calls.Count;
    }

    /// <summary>What the public page puts in front of the words of the customer.</summary>
    private static string PublicOnly => L("Sa javne strane. ").Trim();

    private async Task<int> NotesAsync(GridEngine engine, bool alive, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddDays(-NoteDays));
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.Kind == OrderKind.Repair && o.Result != "" && o.FinishedAt >= since
            && !db.ModelAnswers.Any(a => a.Scope == scope && a.Task == "note" && a.Subject == o.Id.ToString() && (!a.ByRules || !alive || a.Verdict != ModelVerdict.None)))
            .OrderByDescending(o => o.Id).Take(AtOnce).Select(o => new { o.Id, o.Result }).ToListAsync(cancel);
        foreach (var order in orders)
        {
            var read = await language.NoteAsync(order.Result, cancel);
            await RecordAsync(engine, "note", order.Id, order.Result, JsonSerializer.Serialize(read.Value, ModelBook.Json), read.Confidence, read.ByRules, cancel);
        }
        return orders.Count;
    }

    private Task RecordAsync(GridEngine engine, string task, int subject, string input, string answer, double confidence, bool byRules, CancellationToken cancel) => book.RecordAsync(new()
    {
        Scope = engine.Scope, Model = LanguageTasks.Name, Task = task, Subject = subject.ToString(), Input = input, Answer = answer, Confidence = confidence, ByRules = byRules,
    }, cancel);

    private async Task<int> WavesAsync(GridEngine engine, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var ids = await db.FaultRecordings.AsNoTracking().Where(r => !db.ModelAnswers.Any(a => a.Scope == engine.Scope && a.Task == "wave" && a.Subject == r.Id.ToString()))
            .OrderByDescending(r => r.Id).Take(AtOnce).Select(r => r.Id).ToListAsync(cancel);
        var count = 0;
        foreach (var id in ids) if (await WaveAsync(engine, await db.FaultRecordings.AsNoTracking().FirstAsync(r => r.Id == id, cancel), cancel) is not null) count++;
        return count;
    }

    /// <returns>Null when the recording has no currents to look at.</returns>
    public async Task<ModelAnswerRow?> WaveAsync(GridEngine engine, FaultRecordingRow row, CancellationToken cancel = default)
    {
        float[]? input;
        try { input = Input(row.Read()); }
        catch (FormatException) { return null; }
        if (input is null) return null;
        var answer = WaveModel.Ask(book.Net(WaveModel.Name), input);
        return await book.RecordAsync(new()
        {
            Scope = engine.Scope, Model = WaveModel.Name, Task = "wave", Subject = row.Id.ToString(), Input = $"{row.Name}, {row.Station}", Features = ModelBook.Pack(input), Answer = answer.Kind.ToString(), Confidence = answer.Confidence,
        }, cancel);
    }

    public static float[]? Input(ComtradeRecord record)
    {
        var currents = new[] { "A", "B", "C" }.Select(p => record.Analog.FirstOrDefault(c => c.Current && c.Phase == p)).ToArray();
        if (currents.Any(c => c is null) || record.Times.Length < 2 || record.Times[^1] <= record.Times[0]) return null;
        var volts = new[] { "A", "B", "C" }.Select(p => record.Analog.FirstOrDefault(c => c.Voltage && c.Phase == p)).ToArray();
        double[] Of(ComtradeChannel? c) => record.Values[c!.Number - 1];
        var rate = (record.Times.Length - 1) / (record.Times[^1] - record.Times[0]);
        return WaveModel.Input(new(Of(currents[0]), Of(currents[1]), Of(currents[2]), volts.Any(v => v is null) ? null : [Of(volts[0]), Of(volts[1]), Of(volts[2])], rate / record.Frequency));
    }

    /// <summary>Texts that nobody has judged are not kept for ever. A judged one stays as an example, but no longer says who wrote and who judged it.</summary>
    public async Task CleanAsync(CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var before = DateTime.UtcNow.AddDays(-ModelBook.KeptDays);
        var old = db.ModelAnswers.Where(a => a.Model == LanguageTasks.Name && a.At < before);
        await old.Where(a => a.Verdict == ModelVerdict.None).ExecuteDeleteAsync(cancel);
        foreach (var row in await old.Where(a => a.User != "" || a.DecidedBy != "").Take(1000).ToListAsync(cancel))
            (row.User, row.DecidedBy, row.Input) = ("", "", TrainingSet.Mask(row.Input));
        await db.SaveChangesAsync(cancel);
        // A decision stays as an example, without the one who made it.
        await db.Proposals.Where(p => p.User != "" && p.At < before).ExecuteUpdateAsync(u => u.SetProperty(p => p.User, ""), cancel);
    }
}

public sealed class ModelWatch(ModelReader reader, ILogger<ModelWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        var cleaned = DateTime.MinValue;
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                await reader.ReadAsync(stoppingToken);
                if (cleaned.Date == DateTime.UtcNow.Date) continue;
                await reader.CleanAsync(stoppingToken);
                cleaned = DateTime.UtcNow;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The models could not read what is new");
            }
    }
}

/// <summary>A feeder on which cables or joints give way for a moment and recover. That often comes before a real fault.</summary>
public sealed record CableWarning(string Feeder, int Count, DateTime First, DateTime Last);

public static class CableWarnings
{
    public const int Days = 90, Least = 2;

    public static async Task<IReadOnlyList<CableWarning>> FindAsync(DmsDb db, string scope, DateTime now)
    {
        var since = now.AddDays(-Days);
        var kind = nameof(WaveKind.SelfClearing);
        var rows = await db.FaultRecordings.AsNoTracking().Where(r => r.Feeder != null && r.TriggerAt >= since && db.ModelAnswers.Any(a => a.Scope == scope && a.Task == "wave" && a.Subject == r.Id.ToString()
            && (a.Verdict == ModelVerdict.Corrected ? a.Correction == kind : a.Answer == kind))).Select(r => new { r.Feeder, r.TriggerAt }).ToListAsync();
        return [.. rows.GroupBy(r => r.Feeder!).Where(g => g.Count() >= Least).Select(g => new CableWarning(g.Key, g.Count(), g.Min(r => r.TriggerAt), g.Max(r => r.TriggerAt))).OrderByDescending(w => w.Count)];
    }
}
