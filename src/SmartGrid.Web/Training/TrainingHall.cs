using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Training;

/// <param name="MaxRuns">Every exercise calculates a whole network of its own beside the real one.</param>
public sealed record TrainingOptions(bool Enabled, int MaxRuns)
{
    public static TrainingOptions Read(IConfiguration configuration) =>
        new(configuration.GetValue("Training:Enabled", true), Math.Clamp(configuration.GetValue("Training:MaxRuns", 5), 1, 50));
}

/// <summary>An exercise in progress. It lives only in memory, and the real network knows nothing about it.</summary>
public sealed class TrainingSession(int id, TrainingRun run, string trainee, string traineeName)
{
    private int _seats;

    public int Id => id;
    public TrainingRun Run => run;
    public string Trainee => trainee;
    public string TraineeName => traineeName;
    public volatile bool Paused;
    /// <summary>The result is being calculated or saved.</summary>
    public bool Ending => run.Progress.Finished;

    /// <summary>Raised after anything that the engine does not announce itself.</summary>
    public event Action? Changed;
    public void Notify() => Changed?.Invoke();

    /// <summary>Time passes only while the trainee has the page open. Nobody is graded for the time when it was closed.</summary>
    public bool Attended => Volatile.Read(ref _seats) > 0;
    public void Sit() => Interlocked.Increment(ref _seats);
    public void Leave() => Interlocked.Decrement(ref _seats);

    internal long LastTick = Stopwatch.GetTimestamp();
    /// <summary>Time to think that nobody has measured is at least written down.</summary>
    internal long? StoppedAt;
    internal Task<TrainingRecord>? Result;
}

/// <summary>Runs all exercises and stores their results.</summary>
public sealed class TrainingHall(TrainingOptions options, IDbContextFactory<DmsDb> factory, WorkFeed feed, TimeProvider clock, ILogger<TrainingHall> logger) : BackgroundService
{
    private static readonly TimeSpan MaxStep = TimeSpan.FromSeconds(5);
    private readonly ConcurrentDictionary<int, TrainingSession> _sessions = [];
    private readonly SemaphoreSlim _opening = new(1, 1);

    public TrainingOptions Options => options;
    public TrainingSession? Find(int id) => _sessions.GetValueOrDefault(id);

    /// <summary>Begins an exercise whose row is already in the database.</summary>
    public async Task<CommandResult> BeginAsync(int id, GridModel model)
    {
        await _opening.WaitAsync();
        try
        {
            if (!options.Enabled) return new(false, L("Obuka je isključena na ovom serveru"));
            if (_sessions.Count >= options.MaxRuns) return new(false, L($"Na ovom serveru može da teče najviše {options.MaxRuns} vežbi odjednom. Sačekaj da se neka završi."));
            await using var db = await factory.CreateDbContextAsync();
            if (await db.TrainingRuns.FindAsync(id) is not { Status: TrainingRunStatus.Assigned } row) return new(false, L("Vežba je već započeta"));
            if (_sessions.Values.Any(s => s.Trainee == row.Trainee)) return new(false, L("Prvo završi vežbu koja je u toku"));
            var scenario = JsonSerializer.Deserialize<TrainingScenario>(row.ScenarioJson)!;
            if (scenario.Problems(model) is [var problem, ..]) return new(false, L($"Vežba ne odgovara mreži koja je sada u radu: {problem}"));
            // Another seed every time, so that the loads are not always the same.
            var run = await Task.Run(() => new TrainingRun(model, scenario, row.Trainee, id));
            run.Engine.PlansInBackground = run.Engine.WatchLoad = true;
            (row.Status, row.StartedAt, row.Network) = (TrainingRunStatus.Running, clock.GetUtcNow().UtcDateTime, model.Name);
            // First the session, so that the cleaning at the start of the server does not take it for an abandoned one.
            _sessions[id] = new(id, run, row.Trainee, row.TraineeName);
            try { await db.SaveChangesAsync(); }
            catch
            {
                _sessions.TryRemove(id, out _);
                throw;
            }
        }
        finally { _opening.Release(); }
        feed.Notify();
        return new(true, L("Vežba je počela"));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cleaned = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (!cleaned) await CleanAsync(stoppingToken);
                cleaned = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Interrupted exercises could not be marked"); }
            foreach (var session in _sessions.Values)
            {
                try { await TickAsync(session, stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "Exercise {Id} failed to advance", session.Id); }
            }
        }
    }

    /// <summary>What was running when the server stopped cannot be continued.</summary>
    private async Task CleanAsync(CancellationToken cancel)
    {
        var running = _sessions.Keys.ToList();
        var now = clock.GetUtcNow().UtcDateTime;
        await using var db = await factory.CreateDbContextAsync(cancel);
        await db.TrainingRuns.Where(r => r.Status == TrainingRunStatus.Running && !running.Contains(r.Id))
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, TrainingRunStatus.Interrupted).SetProperty(r => r.EndedAt, now), cancel);
    }

    internal async Task TickAsync(TrainingSession session, CancellationToken cancel)
    {
        var elapsed = Stopwatch.GetElapsedTime(session.LastTick);
        session.LastTick = Stopwatch.GetTimestamp();
        if (!session.Ending)
        {
            if (session.Paused || !session.Attended)
            {
                session.StoppedAt ??= session.LastTick;
                return;
            }
            if (session.StoppedAt is { } stopped && Stopwatch.GetElapsedTime(stopped) is var away && away > MaxStep)
                session.Run.Note(L($"Nastavak posle prekida od {(away.TotalMinutes >= 1 ? $"{away.TotalMinutes:0} min" : $"{away.TotalSeconds:0} s")}"));
            session.StoppedAt = null;
            session.Run.Advance(elapsed > MaxStep ? MaxStep : elapsed);
            session.Notify();
            if (!session.Ending) return;
        }
        // The others must not wait for this calculation.
        session.Result ??= Task.Run(() => session.Run.Record(cancel), cancel);
        if (session.Result.IsCompleted) await SaveAsync(session, cancel);
    }

    private async Task SaveAsync(TrainingSession session, CancellationToken cancel)
    {
        TrainingRecord? record = null;
        try { record = await session.Result!; }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "The result of exercise {Id} could not be calculated", session.Id); }
        // When the database does not answer, the next tick tries again.
        await using var db = await factory.CreateDbContextAsync(cancel);
        if (await db.TrainingRuns.FindAsync([session.Id], cancel) is { } row)
        {
            row.EndedAt = clock.GetUtcNow().UtcDateTime;
            row.Status = record is null ? TrainingRunStatus.Interrupted : TrainingRunStatus.Finished;
            if (record is not null) (row.RecordJson, row.Points) = (JsonSerializer.Serialize(record), TrainingScore.Grade(record).Points);
            await db.SaveChangesAsync(cancel);
        }
        _sessions.TryRemove(session.Id, out _);
        session.Notify();
        feed.Notify();
    }
}
