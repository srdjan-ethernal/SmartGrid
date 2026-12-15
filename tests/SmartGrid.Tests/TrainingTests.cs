using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>Exercises for dispatchers: what happens in them, what is recorded and how it is graded.</summary>
public sealed class TrainingTests
{
    private static readonly GridModel Grid = SampleGrid.Create();
    private static readonly DateTime Morning = new(2026, 12, 15, 10, 0, 0);

    private static TrainingScenario Scenario(bool advice, params TrainingEvent[] events) => new("Proba", "", Morning, 360, 100, advice, events);
    private static TrainingEvent Fault(double minute, string section) => new(minute, TrainingEventKind.Fault, section);
    private static int Sw(string id) => Grid.SwitchById(id).Index;

    private static void Pass(TrainingRun run, double minutes)
    {
        var until = run.Progress.Time.AddMinutes(minutes);
        while (!run.Progress.Finished && run.Progress.Time < until) run.Advance(TimeSpan.FromSeconds(10));
    }

    /// <summary>Accepts everything the system proposes, as soon as it is there.</summary>
    private static void Accept(TrainingRun run, double minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            foreach (var plan in run.Engine.Snapshot.Plans.Where(p => p.Status == PlanStatus.Proposed).ToList()) run.Do((e, u) => e.ApprovePlan(plan.Id, u));
            Pass(run, 1);
        }
    }

    private static void Ban(TrainingRun run, string section, string? reason)
    {
        foreach (var sw in GridElement.Find(Grid, section)!.Boundary(Grid)) Assert.True(run.Do((e, u) => e.SetTag(sw, reason, u)).Ok);
    }

    [Fact]
    public void Good_work_gets_all_points()
    {
        var run = new TrainingRun(Grid, Scenario(true, Fault(2, "Z12-Z13")), "ana");
        Pass(run, 3);
        Assert.True(run.Engine.Snapshot.CustomersOut > 0);
        Accept(run, 70);
        Assert.Equal(FaultStage.UnderRepair, run.Engine.Snapshot.Faults.Single().Stage);
        Ban(run, "Z12-Z13", "Radovi");
        Accept(run, 200);
        Ban(run, "Z12-Z13", null);
        run.Do((e, u) => e.RequestPlan(PlanKind.ReturnToNormal, u));
        Accept(run, 120);
        Assert.True(run.Progress.Finished);

        var record = run.Record();
        Assert.Equal(0, record.Trainee.OutAtEnd);
        Assert.True(record.Reference!.CustomerMinutes > 0);
        Assert.True(record.Faults.Single().Secured);
        var grade = TrainingScore.Grade(record);
        Assert.True(grade.Points == 100, string.Join("\n", grade.Marks));
        Assert.Null(grade.Note);
    }

    [Fact]
    public void Whoever_does_nothing_loses_points_and_so_does_whoever_leaves_at_once()
    {
        var idle = new TrainingRun(Grid, Scenario(true, Fault(2, "Z12-Z13")), "ana");
        Pass(idle, 400);
        var marks = TrainingScore.Grade(idle.Record());
        Assert.Equal(0, marks.Marks.Single(m => m.Max == 50).Points);
        Assert.Equal(0, marks.Marks.Single(m => m.Name.StartsWith("Prva radnja")).Points);
        Assert.Equal(0, marks.Points);

        var gone = new TrainingRun(Grid, Scenario(true, Fault(2, "Z12-Z13")), "ana");
        Pass(gone, 3);
        gone.Finish();
        Assert.Equal(0, TrainingScore.Grade(gone.Record()).Marks.Single(m => m.Max == 50).Points);

        // The first part was done as well as the system would do it, but the rest of the customers were left in the dark.
        var half = new TrainingRun(Grid, Scenario(true, Fault(2, "Z12-Z13")), "ana");
        Accept(half, 30);
        Assert.True(half.Engine.Snapshot.CustomersOut > 0);
        half.Finish();
        var left = TrainingScore.Grade(half.Record());
        Assert.InRange(left.Marks.Single(m => m.Max == 50).Points, 0, 45);
        Assert.Contains("pre planiranog kraja", left.Note);

        var before = new TrainingRun(Grid, Scenario(true, Fault(2, "Z12-Z13")), "ana");
        before.Finish();
        Assert.Equal(0, TrainingScore.Grade(before.Record()).Points);
        Assert.NotNull(TrainingScore.Grade(before.Record()).Note);
    }

    [Fact]
    public void Closing_onto_a_fault_is_refused_and_remembered()
    {
        var run = new TrainingRun(Grid, Scenario(false, Fault(2, "Z12-Z13")), "ana");
        Pass(run, 3);
        var breaker = run.Engine.Snapshot.Faults.Single().TrippedBreaker;
        Assert.False(run.Preview(breaker, true, asked: false).Allowed);
        Assert.Equal(0, run.Progress.Log.Count(e => e.Text.StartsWith("Odbijeno")));
        Assert.False(run.Preview(breaker, true, asked: true).Allowed);
        Assert.False(run.Preview(breaker, true, asked: true).Allowed); // an impatient second click
        Assert.True(run.Do((e, u) => e.Operate(Sw("Z13/Z14"), false, u)).Ok);
        run.Finish();
        var record = run.Record();
        Assert.Single(record.Mistakes);
        Assert.Equal(5, TrainingScore.Grade(record).Marks.Single(m => m.Max == 15).Points);
    }

    [Fact]
    public void Broken_drive_is_a_surprise_and_a_crew_can_still_operate_it()
    {
        // What the system would close by itself.
        var healthy = new TrainingRun(Grid, Scenario(true, Fault(1, "Z12-Z13")), "ana");
        Pass(healthy, 2);
        var closing = healthy.Engine.Snapshot.Plan!.Steps.First(s => s.Close && Grid.Switches[s.Switch].Remote).Switch;
        var id = Grid.Switches[closing].Id;

        var run = new TrainingRun(Grid, Scenario(true, new(0, TrainingEventKind.DriveFails, id), Fault(1, "Z12-Z13")), "ana");
        Pass(run, 2);
        var s = run.Engine.Snapshot;
        Assert.DoesNotContain(s.Alarms, a => a.Text.Contains("ne izvršava"));
        Assert.DoesNotContain(run.Progress.Log, e => e.Text.Contains("Z12-Z13") && e.Text.StartsWith("Simuliran"));
        Assert.True(run.Do((e, u) => e.ApprovePlan(s.Plan!.Id, u)).Ok);
        Pass(run, 3);
        s = run.Engine.Snapshot;
        Assert.False(s.Closed[closing]);
        Assert.False(s.IsRemote(Grid.Switches[closing]));
        Assert.Contains(s.Alarms, a => a.Text.Contains(id) && a.Text.Contains("ne izvršava"));
        var next = Assert.Single(s.Plans, p => p.Status == PlanStatus.Proposed); // found again by itself
        Assert.True(run.Do((e, u) => e.ApprovePlan(next.Id, u)).Ok);
        Pass(run, 40);
        Assert.True(run.Engine.Snapshot.CustomersOut < s.CustomersOut);

        // A command given by hand finds it out as well, and then a crew goes there.
        run = new TrainingRun(Grid, Scenario(true, new(0, TrainingEventKind.DriveFails, "Z13/Z14"), Fault(300, "Z12-Z13")), "ana");
        Assert.False(run.Do((e, u) => e.Operate(Sw("Z13/Z14"), false, u)).Ok);
        Assert.True(run.Engine.Snapshot.Closed[Sw("Z13/Z14")]);
        Assert.True(run.Do((e, u) => e.Operate(Sw("Z13/Z14"), false, u)).Ok);
        Pass(run, 11);
        Assert.False(run.Engine.Snapshot.Closed[Sw("Z13/Z14")]);
    }

    [Fact]
    public void Silent_station_widens_the_zone_of_the_fault()
    {
        int Zone(params TrainingEvent[] events)
        {
            var run = new TrainingRun(Grid, Scenario(true, events), "ana");
            Pass(run, 3);
            return run.Engine.Snapshot.Faults.Single().Nodes.Count;
        }
        Assert.True(Zone(new(0, TrainingEventKind.LinkLost, "Z13"), Fault(1, "Z13-Z14")) > Zone(Fault(1, "Z13-Z14")));
    }

    [Fact]
    public void Without_advice_there_are_no_plans()
    {
        var run = new TrainingRun(Grid, Scenario(false, Fault(1, "Z12-Z13")), "ana");
        Pass(run, 120);
        Assert.Empty(run.Engine.Snapshot.Plans);
        Assert.False(run.Do((e, u) => e.RequestPlan(PlanKind.Restoration, u)).Ok);
        Assert.False(run.Do((e, u) => e.SetAutoFlisr(true, u)).Ok);
        run.Finish();
        Assert.True(run.Record().Reference!.CustomerMinutes < run.Record().Trainee.CustomerMinutes);
    }

    [Fact]
    public void Time_slows_down_when_something_happens()
    {
        var run = new TrainingRun(Grid, Scenario(true, Fault(30, "Z12-Z13")), "ana");
        run.SetSpeed(60);
        for (var i = 0; i < 40 && run.Progress.Speed == 60; i++) run.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, run.Progress.Speed);
        Assert.Equal(Morning.AddMinutes(30), run.Progress.Time);
        Assert.Single(run.Engine.Snapshot.Faults);
    }

    [Fact]
    public void Calls_are_right_when_the_trainee_looks_at_the_station()
    {
        var run = new TrainingRun(Grid, Scenario(true, new(1, TrainingEventKind.Call, "I14"), Fault(2, "Z11-Z12"), new(3, TrainingEventKind.Call, "Z12")), "ana");
        Pass(run, 4);
        var calls = run.Progress.Calls;
        Assert.Equal([false, true], calls.Select(c => c.Dark));
        Assert.True(run.Answer(calls[0].Id, TrainingAnswer.KnownOutage).Ok);
        Assert.True(run.Answer(calls[1].Id, TrainingAnswer.KnownOutage).Ok);
        Assert.False(run.Answer(calls[1].Id, TrainingAnswer.LocalFault).Ok);
        run.Finish();
        Assert.Equal([false, true], run.Record().Calls.Select(c => c.IsRight));
    }

    [Fact]
    public void Instructor_adds_events_and_hears_when_they_are_not_possible()
    {
        var run = new TrainingRun(Grid, Scenario(true, Fault(100, "Z12-Z13")), "ana");
        Pass(run, 1);
        Assert.False(run.Inject(new(0, TrainingEventKind.Fault, "nema je")).Ok);
        Assert.True(run.Inject(new(0, TrainingEventKind.Fault, "I12-I13")).Ok);
        Assert.False(run.Inject(new(0, TrainingEventKind.Fault, "I13-I14")).Ok); // no voltage there any more
        Assert.True(run.Inject(new(0, TrainingEventKind.Load, Percent: 140)).Ok);
        Assert.Equal(3, run.Progress.Happened.Count);
        run.Finish();
        Assert.False(run.Inject(new(0, TrainingEventKind.Fault, "Z12-Z13")).Ok);
        Assert.True(run.Record().Reference!.CustomerMinutes >= 0);
    }

    [Fact]
    public void Scenario_for_another_network_is_refused()
    {
        Assert.Contains(Scenario(true, Fault(1, "A-B")).Problems(Grid), p => p.Contains("A-B"));
        Assert.NotEmpty(Scenario(true).Problems(Grid));
        Assert.NotEmpty((Scenario(true, Fault(1, "Z12-Z13")) with { Percent = double.NaN }).Problems(Grid));
        Assert.NotEmpty(Scenario(true, Fault(400, "Z12-Z13")).Problems(Grid));
        Assert.NotEmpty(Scenario(true, new TrainingEvent(1, TrainingEventKind.DriveFails, "Z11/Z12")).Problems(Grid)); // manual
        Assert.Throws<ArgumentException>(() => new TrainingRun(Grid, Scenario(true, Fault(1, "A-B")), "ana"));
    }

    [Fact]
    public void Exercise_never_runs_on_an_engine_with_equipment_and_ordinary_engines_have_no_tricks()
    {
        var ordinary = new GridEngine(Grid, Morning, warmUp: false);
        Assert.Null(ordinary.Snapshot.Training);
        Assert.Throws<InvalidOperationException>(() => ordinary.BreakDrive(Sw("Z13/Z14")));
        Assert.Throws<InvalidOperationException>(() => ordinary.TakeTrainingLog());
    }

    [Fact]
    public void Proposed_exercises_can_be_done_in_any_network()
    {
        foreach (var model in new[] { Grid, SampleGrid.CreateWithSupply() })
        {
            var proposals = TrainingProposals.For(model, new(2026, 12, 15));
            Assert.Equal(5, proposals.Count);
            foreach (var scenario in proposals)
            {
                Assert.Empty(scenario.Problems(model));
                var run = new TrainingRun(model, scenario, "ana");
                Accept(run, 30);
                run.Finish();
                var record = run.Record();
                Assert.All(record.Happened, h => Assert.Null(h.Refusal));
                Assert.InRange(TrainingScore.Grade(record).Points, 0, 100);
            }
        }
    }
}
