using System.Text.Json;
using System.Text.Json.Nodes;
using SmartGrid.Core;
using SmartGrid.Scada;
using Xunit.Abstractions;

namespace SmartGrid.Tests;

/// <summary>Several plans at the same time, each in its own part of the network.</summary>
public class ParallelPlanTests(ITestOutputHelper output)
{
    private static readonly GridModel Model = LargeGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);

    private static GridEngine Engine(bool background = false) => new(Model, Evening, warmUp: false) { PlansInBackground = background };

    /// <summary>A trunk cable in the middle of the given feeder.</summary>
    private static int Cable(string feeder) => Model.BranchById($"{feeder}05-{feeder}06").Index;

    private static void AssertSafe(GridSnapshot s)
    {
        Assert.True(s.Topology.IsRadial);
        Assert.True(s.Flow.Converged);
        foreach (var f in s.Faults) Assert.False(s.Topology.IsLive(Model.BranchNode(f.Branch)), "fault is energised");
        var held = s.Plans.Where(p => p.Status == PlanStatus.Executing).SelectMany(p => p.Area!).ToList();
        Assert.Equal(held.Count, held.Distinct().Count());
    }

    private static void Settle(GridEngine engine) => Assert.True(SpinWait.SpinUntil(() => engine.Snapshot.PlansPending == 0, TimeSpan.FromSeconds(30)));

    [Theory, InlineData(false), InlineData(true)]
    public void Faults_far_apart_are_restored_at_the_same_time(bool background)
    {
        var engine = Engine(background);
        engine.InjectFault(Cable("1A"), "test");
        engine.InjectFault(Cable("7F"), "test");
        Settle(engine);
        Assert.Equal(2, engine.Snapshot.Plans.Count(p => p.Status == PlanStatus.Executing));
        var dark = engine.Snapshot.CustomersOut;
        for (var i = 0; i < 20; i++) { engine.Advance(TimeSpan.FromSeconds(15)); AssertSafe(engine.Snapshot); }
        Assert.Equal(2, engine.Snapshot.Plans.Count(p => p.Status == PlanStatus.Completed));
        Assert.True(engine.Snapshot.CustomersOut < dark);
        Assert.Equal(engine.Snapshot.Plans.Sum(p => p.CustomersOutAfter), engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void Commands_are_refused_only_where_a_plan_is_running()
    {
        var engine = Engine();
        engine.InjectFault(Cable("1A"), "test");
        var plan = engine.Snapshot.Plans.Single();
        var inside = Model.Switches.First(s => s.Remote && engine.Snapshot.Closed[s.Index] && plan.Area!.Contains(s.Bus)
            && plan.Steps.All(x => x.Switch != s.Index));
        Assert.Contains(plan.Place, engine.Preview(inside.Index, false).Reason);
        Assert.True(engine.Operate(Model.Feeders.First(f => f.Id == "7F").HeadSwitch, false, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plans.First(p => p.Id == plan.Id).Status);
        Assert.Null(engine.Preview(inside.Index, false).Reason);
    }

    [Fact]
    public void A_reserve_held_by_one_plan_is_not_used_by_another()
    {
        // 1B is the neighbour of both 1A and 1C. Only one of them may count on it at a time.
        var engine = Engine();
        engine.InjectFault(Cable("1A"), "test");
        engine.InjectFault(Cable("1C"), "test");
        for (var i = 0; i < 40; i++) { engine.Advance(TimeSpan.FromSeconds(10)); AssertSafe(engine.Snapshot); }
        Assert.Equal(0, engine.Snapshot.Plans.Count(p => p.IsActive));
        Assert.All(engine.Snapshot.Plans, p => Assert.True(p.MaxLoadingAfter <= SwitchingPlanner.MaxLoadingPercent));
    }

    [Fact]
    public void Plan_is_named_after_the_feeder_that_failed()
    {
        // Both use a reserve, and by the reserve alone nobody could tell which plan is for which fault.
        var engine = Engine();
        engine.SetAutoFlisr(false, "test");
        foreach (var id in new[] { "2B", "6G" }) engine.InjectFault(Cable(id), "test");
        engine.Advance(TimeSpan.FromMinutes(1));
        var places = engine.Snapshot.Plans.Where(p => p.Status == PlanStatus.Proposed).Select(p => p.Place.Split(", ")).ToList();
        Assert.Equal(["2B", "6G"], places.Select(p => p[0]).Order());
        Assert.All(places, p => Assert.True(p.Length > 1));
    }

    [Fact]
    public void Every_part_returns_to_normal_on_its_own()
    {
        var engine = Engine();
        engine.Operate(Model.Feeders.First(f => f.Id == "2B").HeadSwitch, false, "test");
        engine.Operate(Model.Feeders.First(f => f.Id == "6G").HeadSwitch, false, "test");
        engine.InjectFault(Cable("4D"), "test");
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "test").Ok); // the fault elsewhere does not matter
        var plans = engine.Snapshot.Plans.Where(p => p.Status == PlanStatus.Proposed).ToList();
        Assert.Equal(["2B", "6G"], plans.Select(p => p.Place).Order());
        Assert.All(plans, p => Assert.True(engine.ApprovePlan(p.Id, "test").Ok));
        engine.Advance(TimeSpan.FromMinutes(2));
        Assert.All(new[] { "2B", "6G" }, f => Assert.True(engine.Snapshot.Closed[Model.Feeders.First(x => x.Id == f).HeadSwitch]));
    }

    [Theory, InlineData(1, false), InlineData(2, false), InlineData(3, false), InlineData(4, true), InlineData(5, true)]
    public void A_storm_is_worked_off_safely(int seed, bool background)
    {
        var random = new Random(seed);
        var engine = Engine(background);
        var together = 0;
        for (var i = 0; i < 18; i++)
        {
            engine.InjectFault(random.Next(Model.Branches.Count), "test");
            for (var k = 0; k < 1 + random.Next(3); k++) Step(TimeSpan.FromSeconds(random.Next(5, 40)));
        }
        Settle(engine);
        Assert.True(engine.Snapshot.Faults.Count > 8);
        for (var i = 0; i < 150 && engine.Snapshot.Faults.Count > 0; i++) Step(TimeSpan.FromMinutes(5));
        Assert.Empty(engine.Snapshot.Faults);
        for (var i = 0; i < 60 && !engine.Snapshot.IsNormalState; i++)
        {
            if (!engine.Snapshot.Plans.Any(p => p.IsActive)) engine.RequestPlan(PlanKind.ReturnToNormal, "test");
            Step(TimeSpan.FromMinutes(5));
        }
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.Empty(engine.Snapshot.Outages);
        Assert.True(together > 1);
        output.WriteLine($"plans at the same time: {together}");

        void Step(TimeSpan time)
        {
            foreach (var p in engine.Snapshot.Plans.Where(p => p.Status == PlanStatus.Proposed)) engine.ApprovePlan(p.Id, "test");
            engine.Advance(time);
            if (background) Settle(engine);
            AssertSafe(engine.Snapshot);
            together = Math.Max(together, engine.Snapshot.Plans.Count(p => p.Status == PlanStatus.Executing));
        }
    }

    [Fact]
    public void Interrupting_one_plan_leaves_the_others_alone()
    {
        var engine = Engine();
        engine.InjectFault(Cable("1A"), "test");
        engine.InjectFault(Cable("7F"), "test");
        var (first, second) = (engine.Snapshot.Plans[0], engine.Snapshot.Plans[1]);
        Assert.True(engine.DismissPlan(first.Id, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal([PlanStatus.Aborted, PlanStatus.Completed], engine.Snapshot.Plans.Select(p => p.Status));
        Assert.Equal([first.Id, second.Id], engine.Snapshot.Plans.Select(p => p.Id));
    }

    [Fact]
    public void Running_plans_continue_after_a_restart_of_the_simulation()
    {
        var engine = Engine();
        engine.InjectFault(Cable("1A"), "test");
        engine.InjectFault(Cable("7F"), "test");
        engine.Advance(TimeSpan.FromSeconds(20));
        var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(engine.PrepareSave().State))!;
        var next = GridEngine.Restore(Model, state, [], []);
        Assert.Equal(2, next.Snapshot.Plans.Count(p => p.Status == PlanStatus.Executing));
        Assert.False(next.Preview(Model.Feeders.First(f => f.Id == "1A").HeadSwitch, true).Allowed);
        next.Advance(TimeSpan.FromMinutes(5));
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(engine.Snapshot.Closed, next.Snapshot.Closed);
        Assert.Equal(2, next.Snapshot.Plans.Count(p => p.Status == PlanStatus.Completed));
    }

    [Theory, InlineData(true), InlineData(false)]
    public void State_saved_with_a_single_plan_is_still_readable(bool executing)
    {
        var engine = Engine();
        engine.SetAutoFlisr(executing, "test");
        engine.InjectFault(Cable("1A"), "test");
        var json = JsonNode.Parse(JsonSerializer.Serialize(engine.PrepareSave().State))!.AsObject();
        var plan = json["Plans"]![0]!.DeepClone().AsObject();
        foreach (var name in new[] { "Core", "Area", "Substations", "Place", "Blocked" }) plan.Remove(name);
        foreach (var name in new[] { "Plans", "PlanRequests", "MovedBy" }) json.Remove(name);
        json["Plan"] = plan;

        var next = GridEngine.Restore(Model, json.Deserialize<EngineState>()!, [], []);
        if (executing)
        {
            // The old version counted on the whole network.
            Assert.False(next.Preview(Model.Feeders.First(f => f.Id == "7F").HeadSwitch, false).Allowed);
            next.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(PlanStatus.Completed, next.Snapshot.Plan!.Status);
            Assert.True(next.Preview(Model.Feeders.First(f => f.Id == "7F").HeadSwitch, false).Allowed);
        }
        else
        {
            Assert.False(next.Snapshot.Plan!.IsActive);
            Assert.True(next.RequestPlan(PlanKind.Restoration, "test").Ok);
            Assert.True(next.ApprovePlan(next.Snapshot.Plan!.Id, "test").Ok);
        }
    }

    [Fact]
    public void Commands_wait_for_each_other_only_on_the_same_feeders()
    {
        var sample = SampleGrid.Create();
        var map = FieldMap.Create(ScadaConfig.Propose(sample), sample, trial: true).Map!;
        var engine = new GridEngine(map.Model, Evening, live: map.Setup);
        var sent = new List<PendingCommand>();
        engine.CommandIssued += sent.Add;
        engine.Receive([.. sample.Switches.Where(s => map.Setup.Telemetered[s.Index]).Select(s => new FieldValue(SignalKind.Position, s.Index, s.NormallyClosed ? 1 : 0, true))]);
        engine.SetControl(true, "ana");
        int Sw(string id) => sample.SwitchById(id).Index;
        Assert.True(engine.Operate(Sw("Z13/Z14"), false, "ana").Ok);
        Assert.Contains("Z13/Z14", engine.Operate(sample.Feeders[0].HeadSwitch, false, "ana").Message);
        Assert.True(engine.Operate(sample.Feeders[^1].HeadSwitch, false, "ana").Ok);
        Assert.Equal(2, sent.Count);
    }

    [Fact]
    public void Interlocks_agree_with_tracing_the_whole_network()
    {
        var random = new Random(3);
        var tags = new string?[Model.Switches.Count];
        var (allowed, refused) = (0, 0);
        for (var round = 0; round < 12; round++)
        {
            var closed = Model.NormalState();
            for (var i = 0; i < 25; i++) if (random.Next(Model.Switches.Count) is var sw && Model.Switches[sw].IsOperable) closed[sw] = false;
            var faults = Enumerable.Range(0, 3).SelectMany(_ => Model.SolidSection(Model.BranchNode(random.Next(Model.Branches.Count))))
                .Where(n => !Topology.Trace(Model, closed).IsLive(n)).ToHashSet();
            foreach (var s in Model.Switches.Where(s => s.IsOperable && !closed[s.Index]).OrderBy(_ => random.Next()).Take(60))
            {
                var after = (bool[])closed.Clone();
                after[s.Index] = true;
                var joined = Topology.Flood(Model, after, [s.Bus]);
                var fault = joined.Overlaps(faults) && (Model.Substations.Any(x => joined.Contains(x.Bus)) || faults.Contains(s.Bus) || faults.Contains(Model.BranchNode(s.Branch)));
                var free = !fault && !Topology.Flood(Model, closed, [s.Bus]).Contains(Model.BranchNode(s.Branch)) && Topology.Trace(Model, after).IsRadial;
                Assert.Equal(free, Interlock.Check(Model, closed, tags, faults, s.Index, true) is null);
                if (!free) { refused++; continue; }
                allowed++;
                closed = after;
            }
        }
        Assert.True(allowed > 50 && refused > 50, $"{allowed} {refused}");
    }
}
