using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>Overload that is expected without any fault: the warning, the plan against it and the way back.</summary>
public class ReliefTests
{
    private static readonly DateTime Afternoon = new(2026, 1, 15, 14, 45, 0);

    /// <summary>The demand of F1 passes the limit about 18 h. Both of its stations can go to F2 or F3 on their own.</summary>
    private static GridModel Feeders(double a = 1200, double b = 1500, double others = 400, bool remote = true, double mva = 40, LoadProfile profile = LoadProfile.Residential)
    {
        var cable = new CableType("cable", 0.1, 0.1, 150);
        return new GridBuilder(10).Source("S", "S", 0, 0, mva, 5).Source("T", "T", 0, 5, 40, 5)
            .Station("A1", "A1", 1, 1, a, 100, profile).Station("B1", "B1", 2, 1, b, 40, profile)
            .Station("A2", "A2", 1, 2, others, 100, profile).Station("B2", "B2", 2, 2, others, 100, profile)
            .Feeder("F1", "S", "A1", 1, cable, remoteTo: true).Section("A1", "B1", 1, cable, remoteFrom: remote, remoteTo: remote)
            .Feeder("F2", "T", "A2", 1, cable, remoteTo: true).Section("A2", "B2", 1, cable, remoteFrom: true, remoteTo: true)
            .Section("B1", "B2", 1, cable, remoteFrom: remote, openFrom: true).Build();
    }

    private static GridEngine Watch(GridModel model, DateTime? at = null)
    {
        var engine = new GridEngine(model, at ?? Afternoon, warmUp: false) { WatchLoad = true };
        engine.Advance(TimeSpan.FromSeconds(5));
        return engine;
    }

    /// <summary>The same switches in a network that may have another demand.</summary>
    private static GridEngine Restore(GridModel model, EngineState state)
    {
        var known = new GridEngine(model, Afternoon, warmUp: false).PrepareSave().State.ModelFingerprint;
        var engine = GridEngine.Restore(model, state with { ModelFingerprint = known }, [], []);
        engine.WatchLoad = true;
        return engine;
    }

    private static void Run(GridEngine engine, TimeSpan time, Action<GridSnapshot>? check = null)
    {
        for (var t = TimeSpan.Zero; t < time; t += TimeSpan.FromMinutes(1))
        {
            engine.Advance(TimeSpan.FromMinutes(1));
            check?.Invoke(engine.Snapshot);
        }
    }

    private static string Steps(GridModel model, SwitchingPlan plan) => string.Join(" ", plan.Steps.Select(s => (s.Close ? "+" : "-") + model.Switches[s.Switch].Id));
    private static bool Warned(GridSnapshot s) => s.Alarms.Any(a => a.Active && a.Key.StartsWith("ahead:"));

    [Fact]
    public void Warning_and_proposal_come_hours_before_the_overload_and_nothing_is_done_alone()
    {
        var model = Feeders();
        var engine = Watch(model);
        var risk = Assert.Single(engine.Snapshot.Expected);
        Assert.Equal((OverloadKind.Line, "S-A1", "F1"), (risk.Kind, risk.Element, risk.Place));
        Assert.InRange(risk.Value, 105, 125);
        Assert.Contains($"oko {risk.At:HH:mm}", engine.Snapshot.Alarms.Single(a => a.Key == "ahead:Line:S-A1").Text);

        var plan = Assert.Single(engine.Snapshot.Plans);
        Assert.Equal((PlanKind.Relief, PlanStatus.Proposed), (plan.Kind, plan.Status));
        Assert.Equal("-A1/B1 +B1/B2", Steps(model, plan));
        Assert.Equal(40, plan.CustomersInterrupted);
        Assert.InRange(plan.MaxLoadingAfter, 50, 100);

        // Nobody answers: the overload really comes, about when it was expected.
        DateTime? over = null;
        Run(engine, TimeSpan.FromHours(4), s => over ??= s.Flow.MaxLineLoading > 100 ? s.Time : null);
        Assert.NotNull(over);
        Assert.InRange(over.Value, risk.At.AddMinutes(-35), risk.At.AddMinutes(30));
        Assert.True(engine.Snapshot.IsNormalState);
    }

    [Fact]
    public void Approved_relief_prevents_the_overload_with_one_short_interruption()
    {
        var model = Feeders();
        var engine = Watch(model);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        Run(engine, TimeSpan.FromHours(9), s => Assert.True(s.Flow.MaxLineLoading <= 100));
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plan!.Status);
        Assert.Equal((0, 40), (engine.Snapshot.Reliability.SustainedInterruptions, engine.Snapshot.Reliability.MomentaryInterruptions));
        Assert.False(Warned(engine.Snapshot));
        Assert.Empty(engine.Snapshot.Expected);
        // Tomorrow would be the same, so nobody is asked to bring it back and then move it again.
        Assert.Single(engine.Snapshot.Plans);
    }

    [Fact]
    public void Load_returns_when_a_whole_day_has_room_for_it()
    {
        var model = Feeders();
        var engine = Watch(model);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        Run(engine, TimeSpan.FromMinutes(20));
        var state = engine.PrepareSave().State;
        // Warmer days: the same network with less demand.
        var later = Restore(Feeders(a: 700, b: 900), state);
        Run(later, TimeSpan.FromMinutes(20));
        var plan = later.Snapshot.Plans.Single(p => p.Status == PlanStatus.Proposed);
        Assert.Equal(PlanKind.ReturnToNormal, plan.Kind);
        Assert.True(later.ApprovePlan(plan.Id, "test").Ok);
        Run(later, TimeSpan.FromMinutes(5));
        Assert.True(later.Snapshot.IsNormalState);
    }

    [Fact]
    public void Nothing_to_move_to_is_said_once_and_the_warning_stays()
    {
        var model = Feeders(others: 1200);
        var engine = Watch(model);
        Run(engine, TimeSpan.FromMinutes(150));
        Assert.Empty(engine.Snapshot.Plans);
        Assert.True(Warned(engine.Snapshot));
        Assert.Contains("nije nađeno prebacivanje", Assert.Single(engine.Snapshot.Expected).Note);
        Assert.Single(engine.Snapshot.Events, e => e.Text.Contains("nije nađeno prebacivanje"));
        Assert.False(engine.RequestRelief(engine.Snapshot.Expected[0].Root, "test").Ok);
    }

    [Fact]
    public void Declined_proposal_is_not_repeated_until_somebody_asks()
    {
        var model = Feeders();
        var engine = Watch(model);
        Assert.True(engine.DismissPlan(engine.Snapshot.Plan!.Id, "test").Ok);
        Run(engine, TimeSpan.FromHours(1));
        Assert.DoesNotContain(engine.Snapshot.Plans, p => p.IsActive);
        Assert.Contains("odbijen", Assert.Single(engine.Snapshot.Expected).Note);
        Assert.True(engine.RequestRelief(engine.Snapshot.Expected[0].Root, "test").Ok);
        Assert.Single(engine.Snapshot.Plans, p => p is { Kind: PlanKind.Relief, Status: PlanStatus.Proposed });
        Assert.Null(engine.Snapshot.Expected[0].Note);
        Assert.False(engine.RequestRelief(engine.Snapshot.Expected[0].Root, "test").Ok);
        Assert.False(engine.RequestRelief(0, "test").Ok);
    }

    [Fact]
    public void Crew_takes_its_place_before_anybody_loses_supply()
    {
        var model = Feeders(remote: false);
        var engine = Watch(model);
        var plan = engine.Snapshot.Plan!;
        Assert.Equal("-A1/B1 +B1/B2", Steps(model, plan));
        Assert.Equal([SwitchingPlanner.CrewTravel, SwitchingPlanner.CrewOnSite], plan.Steps.Select(s => s.Delay));
        Assert.True(engine.ApprovePlan(plan.Id, "test").Ok);
        Run(engine, TimeSpan.FromMinutes(30));
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plans.Single(p => p.Id == plan.Id).Status);
        Assert.Equal(0, engine.Snapshot.Reliability.SustainedInterruptions);
    }

    [Fact]
    public void Transformer_is_relieved_by_another_substation()
    {
        // No cable is full, but both feeders of S together are too much for its transformer.
        var model = Feeders(a: 1200, b: 900, mva: 2);
        var engine = Watch(model);
        var risk = Assert.Single(engine.Snapshot.Expected);
        Assert.Equal((OverloadKind.Transformer, "S", model.Substations[0].Bus), (risk.Kind, risk.Element, risk.Root));
        Assert.Equal("-A1/B1 +B1/B2", Steps(model, engine.Snapshot.Plan!));
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        Run(engine, TimeSpan.FromHours(5), s => Assert.True(s.Flow.MaxSubstationLoading <= 100));
    }

    [Fact]
    public void Proposal_is_withdrawn_when_the_dispatcher_has_done_it_alone()
    {
        var model = Feeders();
        var engine = Watch(model);
        Assert.True(engine.Operate(model.SwitchById("A1/B1").Index, false, "test").Ok);
        Assert.True(engine.Operate(model.SwitchById("B1/B2").Index, true, "test").Ok);
        Run(engine, TimeSpan.FromMinutes(20));
        Assert.DoesNotContain(engine.Snapshot.Plans, p => p.IsActive);
        Assert.False(Warned(engine.Snapshot));
    }

    [Fact]
    public void Switch_with_a_ban_is_not_used()
    {
        var model = Feeders();
        var engine = new GridEngine(model, Afternoon, warmUp: false) { WatchLoad = true };
        Assert.True(engine.SetTag(model.SwitchById("B1/B2").Index, "Radovi", "test").Ok);
        Run(engine, TimeSpan.FromMinutes(1));
        Assert.Empty(engine.Snapshot.Plans);
        Assert.True(Warned(engine.Snapshot));
    }

    [Fact]
    public void Engine_that_does_not_watch_and_an_exercise_without_advice_say_nothing()
    {
        var model = Feeders();
        var quiet = new GridEngine(model, Afternoon, warmUp: false);
        Run(quiet, TimeSpan.FromMinutes(20));
        Assert.Empty(quiet.Snapshot.Plans);
        Assert.False(Warned(quiet.Snapshot));

        foreach (var advice in new[] { false, true })
        {
            var exercise = new GridEngine(model, Afternoon, warmUp: false) { WatchLoad = true };
            exercise.BeginTraining(advice, automatic: false, load: 1);
            Run(exercise, TimeSpan.FromMinutes(20));
            Assert.Equal(advice ? 1 : 0, exercise.Snapshot.Plans.Count);
            Assert.Equal(advice, Warned(exercise.Snapshot));
        }
    }

    [Fact]
    public async Task Proposal_calculated_in_the_background_arrives()
    {
        var engine = new GridEngine(Feeders(), Afternoon, warmUp: false) { WatchLoad = true, PlansInBackground = true };
        engine.Advance(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 200 && engine.Snapshot.Plans.Count == 0; i++) await Task.Delay(25);
        Assert.Equal(PlanKind.Relief, engine.Snapshot.Plan!.Kind);
        Assert.Single(engine.Snapshot.Expected);
    }

    [Fact]
    public void Plan_survives_a_restart_and_its_load_is_still_known_as_moved()
    {
        var model = Feeders();
        var engine = Watch(model);
        var proposed = Restore(model, engine.PrepareSave().State);
        Run(proposed, TimeSpan.FromMinutes(1));
        Assert.Equal(PlanKind.Relief, Assert.Single(proposed.Snapshot.Plans).Kind);
        Assert.True(proposed.ApprovePlan(proposed.Snapshot.Plan!.Id, "test").Ok);
        Run(proposed, TimeSpan.FromMinutes(5));
        Assert.False(proposed.Snapshot.IsNormalState);
    }

    [Theory, InlineData(1.7), InlineData(1.75), InlineData(1.8), InlineData(1.9)]
    public void No_single_move_would_interrupt_fewer_customers(double load)
    {
        var m = SampleGrid.Create();
        var model = new GridModel
        {
            Name = m.Name, Diagram = m.Diagram, NominalKv = m.NominalKv, Buses = [.. m.Buses.Select(b => b with { PeakKw = b.PeakKw * load })],
            Branches = m.Branches, Switches = m.Switches, Substations = m.Substations, Feeders = m.Feeders,
        };
        var engine = Watch(model, new(2026, 1, 15, 7, 0, 0));
        var loads = Demand.ForecastPeak(model, engine.Snapshot.Time, TimeSpan.FromHours(4));
        Assert.NotEmpty(engine.Snapshot.Expected);
        foreach (var risk in engine.Snapshot.Expected.Where(r => model.IsBranchNode(r.Root)))
        {
            var feeder = engine.Snapshot.Topology.NodeFeeder[risk.Root];
            var plan = engine.Snapshot.Plans.FirstOrDefault(p => p.Core[0] == risk.Root);
            int? best = null;
            foreach (var open in model.Switches.Where(s => s.Remote && s.NormallyClosed))
                foreach (var close in model.Switches.Where(s => s.Remote && !s.NormallyClosed))
                {
                    var state = model.NormalState();
                    state[open.Index] = false;
                    var dark = Topology.Trace(model, state).CustomersOut(model);
                    state[close.Index] = true;
                    var topology = Topology.Trace(model, state);
                    if (!topology.IsRadial || topology.CustomersOut(model) > 0 || dark == 0) continue;
                    var flow = VoltageRegulator.SolveSettled(model, topology, loads, new int[model.Substations.Count]);
                    var moved = topology.NodeFeeder[model.Switches[close.Index].Bus];
                    bool Fits(int f) => model.Branches.All(b => topology.NodeFeeder[model.BranchNode(b.Index)] != f || flow.LoadingPercent[b.Index] <= 100)
                        && model.Buses.All(b => topology.NodeFeeder[b.Index] != f || flow.VoltagePu[b.Index] >= SwitchingPlanner.MinVoltagePu);
                    if (flow.MaxSubstationLoading > 100 || !Fits(feeder) || !Fits(moved)) continue;
                    best = Math.Min(best ?? int.MaxValue, dark);
                }
            if (best is { } least && plan is not null && plan.Steps.All(s => model.Switches[s.Switch].Remote))
            {
                Assert.Equal(2, plan.Steps.Count);
                Assert.Equal(least, plan.CustomersInterrupted);
            }
            // Another proposal may hold the same part of the network, and then this one waits for it.
            else if (best is not null) Assert.Contains(engine.Snapshot.Plans, p => p.IsActive && p.Area!.Contains(risk.Root));
        }
    }
}
