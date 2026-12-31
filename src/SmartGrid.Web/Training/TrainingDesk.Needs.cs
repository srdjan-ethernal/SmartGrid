using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Training;

/// <param name="Weakest">What the last exercises went worst in.</param>
/// <param name="Waiting">An exercise already waits for this person.</param>
public sealed record TraineeNeed(string Trainee, string Name, IReadOnlyList<TrainingNeed> Weakest, bool Waiting);

public sealed partial class TrainingDesk
{
    private const int NeedDays = 365;

    /// <summary>What each person should practise: everybody for the instructor, only oneself for the others.</summary>
    public async Task<IReadOnlyList<TraineeNeed>> NeedsAsync()
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return [];
        var (all, mine, since) = (user.Role == Roles.Administrator, user.UserName!, Utc.AddDays(-NeedDays));
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.TrainingRuns.AsNoTracking().Where(r => r.Status == TrainingRunStatus.Finished && r.RecordJson != null && r.StartedAt >= since && (all || r.Trainee == mine))
            .OrderByDescending(r => r.Id).Select(r => new { r.Id, r.Trainee, r.TraineeName }).Take(500).ToListAsync();
        var waiting = (await db.TrainingRuns.AsNoTracking().Where(r => r.Status == TrainingRunStatus.Assigned || r.Status == TrainingRunStatus.Running).Select(r => r.Trainee).ToListAsync()).ToHashSet();
        List<TraineeNeed> needs = [];
        foreach (var person in rows.GroupBy(r => r.Trainee).Where(g => g.Count() >= TrainingNeeds.LeastRuns))
            if (TrainingNeeds.Find([.. (await RecordsAsync(db, person.Take(TrainingNeeds.LastRuns).Select(r => r.Id))).Select(r => TrainingScore.Grade(r.Record))]) is { Count: > 0 } weakest)
                needs.Add(new(person.Key, person.First().TraineeName, weakest, waiting.Contains(person.Key)));
        return [.. needs.OrderBy(n => n.Name)];
    }

    /// <summary>Makes an exercise about what this person is weakest at and gives it to them. Anybody may do it for oneself.</summary>
    public async Task<CommandResult> MakeForAsync(string trainee, CancellationToken cancel = default)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user || user.Role != Roles.Administrator && user.UserName != trainee) return Denied;
        if ((await NeedsAsync()).FirstOrDefault(n => n.Trainee == trainee) is not { } need) return new(false, L("Za ovu osobu još nema dovoljno urađenih vežbi, ili joj ništa posebno ne ide loše."));
        if (need.Waiting) return new(false, L("Jedna vežba već čeka ovu osobu."));
        var model = host.Current.Model;
        await using var db = await factory.CreateDbContextAsync(cancel);
        if (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserName == trainee && u.Active, cancel) is not { } person) return new(false, L("Izaberi polaznika"));
        var ids = await db.TrainingRuns.AsNoTracking().Where(r => r.Trainee == trainee).OrderByDescending(r => r.Id).Take(20).Select(r => r.ScenarioJson).ToListAsync(cancel);
        var had = ids.SelectMany(json => Read(json).Events).Where(e => e.Kind == TrainingEventKind.Fault).Select(e => e.Element).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var day = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var made = await Task.Run(() => need.Weakest.Select(w => TrainingProposals.Aimed(model, day, w.Skill, had, cancel)).FirstOrDefault(s => s is not null), cancel);
        if (made is null) return new(false, L("U ovoj mreži nije nađen kvar na kome bi se to vežbalo."));
        // It is made for one person, so it does not stand among the exercises for everybody.
        var scenario = new TrainingScenarioRow { CreatedBy = user.UserName!, CreatedAt = Utc, Archived = true };
        Fill(scenario, made, model);
        db.TrainingScenarios.Add(scenario);
        await db.SaveChangesAsync(cancel);
        db.TrainingRuns.Add(new()
        {
            ScenarioId = scenario.Id, Name = scenario.Name, ScenarioJson = scenario.Json, Network = scenario.Network, Trainee = person.UserName!, TraineeName = person.DisplayName,
            AssignedBy = user.UserName!, Status = TrainingRunStatus.Assigned, CreatedAt = Utc,
        });
        await db.SaveChangesAsync(cancel);
        feed.Notify();
        return new(true, L($"Zadata je „{made.Name}“. Polaznik: {person.DisplayName}"));
    }

    private static async Task<List<(int Id, TrainingRecord Record)>> RecordsAsync(DmsDb db, IEnumerable<int> runs)
    {
        var ids = runs.ToList();
        return [.. (await db.TrainingRuns.AsNoTracking().Where(r => ids.Contains(r.Id)).OrderByDescending(r => r.Id).Select(r => new { r.Id, r.RecordJson }).ToListAsync())
            .Select(r => (r.Id, JsonSerializer.Deserialize<TrainingRecord>(r.RecordJson!)!))];
    }
}
