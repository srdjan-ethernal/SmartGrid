using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;
using SmartGrid.Web.Upkeep;

namespace SmartGrid.Tests;

/// <summary>Exercises in the running application: who may do what, and that nothing of them reaches the real network.</summary>
public sealed class TrainingHallTests : AppTest
{
    private static readonly TrainingScenario Simple = new("Proba", "Vrati napon", new(2026, 12, 15, 10, 0, 0), 60, 100, true,
        [new(0, TrainingEventKind.Fault, "Z12-Z13"), new(0, TrainingEventKind.Call, "Z13", Text: "Mrak")]);

    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();
    private static TrainingDesk Desk(WebApplicationFactory<Program> app, AccessGuard guard) => ActivatorUtilities.CreateInstance<TrainingDesk>(app.Services, guard);
    private static async Task<TrainingDesk> DeskAsync(WebApplicationFactory<Program> app, string name, string role) => Desk(app, await WebTests.SignInAsync(app, name, role));

    private static async Task WaitAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 300; i++)
        {
            if (await done()) return;
            await Task.Delay(100);
        }
        Assert.Fail("It did not happen in time.");
    }

    private static Task SavedAsync(WebApplicationFactory<Program> app, int id) => WaitAsync(() => Task.FromResult(Get<TrainingHall>(app).Find(id) is null));

    private static async Task<int> BeginAsync(TrainingDesk instructor, TrainingDesk trainee)
    {
        Assert.True((await instructor.SaveAsync(0, Simple)).Ok);
        var (id, refusal) = await trainee.ChooseAsync((await trainee.OffersAsync()).Last().Id);
        Assert.Null(refusal);
        return id!.Value;
    }

    [Fact]
    public async Task Exercise_goes_from_the_instructor_to_the_result_without_touching_the_real_network()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Viewer));
        Assert.True((await instructor.SaveAsync(0, Simple)).Ok);
        var offer = Assert.Single(await ana.OffersAsync());
        Assert.True((await instructor.AssignAsync(offer.Id, "ana")).Ok);
        var assigned = Assert.Single(await ana.RunsAsync());
        Assert.Empty((await ana.ResultAsync(assigned.Id))!.Scenario.Events); // a secret until the end

        var real = Get<GridHost>(app).Current;
        var positions = real.Snapshot.Closed.ToArray();
        var (id, refusal) = await ana.StartAsync(assigned.Id);
        Assert.Null(refusal);
        Assert.Equal(assigned.Id, id);
        Assert.NotNull((await ana.ChooseAsync(offer.Id)).Refusal); // one at a time
        Assert.Single(await ana.RunsAsync());

        var (seat, watching) = ((await ana.SeatAsync(id!.Value))!, (await instructor.SeatAsync(id.Value))!);
        Assert.NotSame(real, seat.Engine);
        Assert.Single(seat.Engine.Snapshot.Faults);
        var breaker = seat.Engine.Snapshot.Faults.Single().TrippedBreaker;
        Assert.False(seat.Preview(breaker, true).Allowed);
        Assert.Contains(seat.Session.Run.Progress.Log, e => e.Text.StartsWith("Odbijeno"));
        // A viewer may command here, because this moves nothing.
        var open = real.Model.SwitchById("Z13/Z14").Index;
        Assert.True((await seat.OperateAsync((e, user) => e.Operate(open, false, user))).Ok);
        Assert.False(seat.Engine.Snapshot.Closed[open]);
        Assert.False((await watching.OperateAsync((e, user) => e.Operate(open, true, user))).Ok);
        Assert.False((await seat.InjectAsync(new(0, TrainingEventKind.Load, Percent: 150))).Ok);
        Assert.True((await watching.InjectAsync(new(0, TrainingEventKind.Load, Percent: 150))).Ok);
        Assert.True((await seat.AnswerAsync(1, TrainingAnswer.KnownOutage)).Ok);
        Assert.True((await watching.PauseAsync(true)).Ok);
        Assert.False((await seat.OperateAsync((e, user) => e.Operate(open, true, user))).Ok);
        Assert.True((await seat.FinishAsync()).Ok);
        await SavedAsync(app, id.Value);

        var result = (await ana.ResultAsync(id.Value))!;
        Assert.Equal(TrainingRunStatus.Finished, result.Row.Status);
        Assert.Equal(result.Grade!.Points, result.Row.Points);
        Assert.NotNull(result.Record!.Reference);
        Assert.Single(result.Record.Mistakes);
        Assert.Equal(3, result.Record.Happened.Count);
        Assert.True(result.Record.Calls.Single().IsRight);

        Assert.Equal(positions, real.Snapshot.Closed);
        Assert.Empty(real.Snapshot.Faults);
        Assert.DoesNotContain(real.PrepareSave().Events, e => e.Source is "ana" or "Vežba");
        await using var db = OpenDatabase();
        Assert.Equal((0, 0), (await db.Calls.CountAsync(), await db.Outages.CountAsync()));
        Assert.DoesNotContain(await db.Events.ToListAsync(), e => e.Source is "ana" or "Vežba");

        Assert.False((await ana.ConcludeAsync(id.Value, true, "")).Ok);
        Assert.True((await instructor.ConcludeAsync(id.Value, false, "Prvo proveri mesto kvara.")).Ok);
        Assert.False((await ana.ResultAsync(id.Value))!.Row.Passed);
    }

    [Fact]
    public async Task Nobody_sees_the_exercise_of_somebody_else()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        var other = await DeskAsync(app, "petar", Roles.Dispatcher);
        var crew = await DeskAsync(app, "ekipa", Roles.Crew);
        var id = await BeginAsync(instructor, ana);
        Assert.Null(await other.SeatAsync(id));
        Assert.Null(await other.ResultAsync(id));
        Assert.Empty(await other.RunsAsync());
        Assert.Empty(await crew.OffersAsync());
        Assert.NotNull((await crew.ChooseAsync(1)).Refusal);
        Assert.False((await other.SaveAsync(0, Simple)).Ok);
        Assert.False((await other.AssignAsync(1, "ana")).Ok);
        Assert.False((await other.ProposeAsync()).Ok);
        Assert.Null(await other.ScenarioAsync(1));
        Assert.False((await instructor.AssignAsync(1, "ekipa")).Ok);
        // An instructor never concludes an exercise of their own.
        var own = await BeginAsync(instructor, instructor);
        await (await instructor.SeatAsync(own))!.FinishAsync();
        await SavedAsync(app, own);
        Assert.False((await instructor.ConcludeAsync(own, true, "")).Ok);
    }

    [Fact]
    public async Task Role_that_was_taken_away_stops_the_commands_at_once()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        var seat = (await ana.SeatAsync(await BeginAsync(instructor, ana)))!;
        await using (var db = OpenDatabase()) await db.Users.Where(u => u.UserName == "ana").ExecuteUpdateAsync(u => u.SetProperty(x => x.Active, false));
        Assert.False((await seat.OperateAsync((e, user) => e.Operate(e.Model.SwitchById("Z13/Z14").Index, false, user))).Ok);
    }

    [Fact]
    public async Task Time_passes_only_while_the_trainee_is_there()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        var session = (await ana.SeatAsync(await BeginAsync(instructor, ana)))!.Session;
        await Task.Delay(2500);
        Assert.Equal(Simple.Start, session.Run.Progress.Time);
        session.Sit();
        await WaitAsync(() => Task.FromResult(session.Run.Progress.Time > Simple.Start));
        session.Leave();
        await Task.Delay(1200);
        var stopped = session.Run.Progress.Time;
        await Task.Delay(2200);
        Assert.Equal(stopped, session.Run.Progress.Time);
    }

    [Fact]
    public async Task Server_has_room_for_so_many_exercises()
    {
        var app = Start(configure: b => b.UseSetting("Training:MaxRuns", "1"));
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        await BeginAsync(instructor, ana);
        var (id, refusal) = await (await DeskAsync(app, "petar", Roles.Dispatcher)).ChooseAsync(1);
        Assert.Null(id);
        Assert.Contains("najviše 1", refusal);
        Assert.Single(await instructor.RunsAsync()); // the refused one left nothing behind
    }

    [Fact]
    public async Task Exercise_that_was_running_when_the_server_stopped_is_interrupted()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        var id = await BeginAsync(instructor, ana);
        app.Dispose();
        Start();
        await WaitAsync(async () =>
        {
            await using var db = OpenDatabase();
            return (await db.TrainingRuns.AsNoTracking().SingleAsync(r => r.Id == id)).Status == TrainingRunStatus.Interrupted;
        });
        await using var after = OpenDatabase();
        Assert.NotNull((await after.TrainingRuns.SingleAsync()).EndedAt);
    }

    [Fact]
    public async Task Proposals_are_added_once_and_withdrawn_work_leaves_no_trace()
    {
        var app = Start();
        var (instructor, ana) = (await DeskAsync(app, "sef", Roles.Administrator), await DeskAsync(app, "ana", Roles.Dispatcher));
        Assert.True((await instructor.ProposeAsync()).Ok);
        var count = (await ana.OffersAsync()).Count;
        Assert.True(count >= 3);
        Assert.False((await instructor.ProposeAsync()).Ok);
        Assert.Equal(count, (await ana.OffersAsync()).Count);
        Assert.True((await instructor.ArchiveAsync(1)).Ok);
        Assert.Equal(count - 1, (await ana.OffersAsync()).Count);
        Assert.False((await instructor.AssignAsync(1, "ana")).Ok);
        Assert.True((await instructor.AssignAsync(2, "ana")).Ok);
        var run = Assert.Single(await ana.RunsAsync());
        Assert.True((await instructor.WithdrawAsync(run.Id)).Ok);
        Assert.Empty(await ana.RunsAsync());
        Assert.NotNull((await ana.StartAsync(run.Id)).Refusal);
    }

    [Fact]
    public async Task Old_results_are_deleted_only_after_the_agreed_time()
    {
        var app = Start();
        await using (var db = OpenDatabase())
        {
            db.TrainingRuns.Add(new() { Name = "Stara", Trainee = "ana", Status = TrainingRunStatus.Finished, CreatedAt = DateTime.UtcNow.AddDays(-400), EndedAt = DateTime.UtcNow.AddDays(-400) });
            db.TrainingRuns.Add(new() { Name = "Nova", Trainee = "ana", Status = TrainingRunStatus.Finished, CreatedAt = DateTime.UtcNow, EndedAt = DateTime.UtcNow });
            db.TrainingRuns.Add(new() { Name = "Zadata", Trainee = "ana", CreatedAt = DateTime.UtcNow.AddDays(-400) });
            await db.SaveChangesAsync();
        }
        var retention = Get<Retention>(app);
        Assert.Equal(0, await retention.RunAsync());
        Assert.Equal(1, await retention.CountAsync(KeptData.Training, 365));
        Assert.True((await ActivatorUtilities.CreateInstance<UpkeepDesk>(app.Services, await WebTests.SignInAsync(app, "sef", Roles.Administrator)).KeepAsync(KeptData.Training, 365)).Ok);
        Assert.Equal(0, await retention.CountAsync(KeptData.Training, 365)); // the new term applies at once
        await using var after = OpenDatabase();
        Assert.Equal(["Nova", "Zadata"], await after.TrainingRuns.OrderBy(r => r.Id).Select(r => r.Name).ToListAsync());
    }
}
