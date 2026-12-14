using SmartGrid.Core;

namespace SmartGrid.Tests;

public class SwitchingTests
{
    private static readonly GridModel Model = SampleGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);
    private static readonly HashSet<int> NoFault = [];

    private static int Sw(string id) => Model.SwitchById(id).Index;
    private static GridEngine Engine(DateTime? at = null) => new(SampleGrid.Create(), at ?? Evening, warmUp: false);

    public static TheoryData<string> LiveBranches() => new(Model.Branches.Select(b => b.Id));

    [Fact]
    public void Closing_a_normally_open_point_is_refused_as_parallel()
    {
        var reason = Interlock.Check(Model, Model.NormalState(), new string?[Model.Switches.Count], NoFault, Sw("Z15/I15"), true);
        Assert.Contains("paralelno", reason);
    }

    [Fact]
    public void Closing_a_ring_inside_one_substation_is_refused()
    {
        var reason = Interlock.Check(Model, Model.NormalState(), new string?[Model.Switches.Count], NoFault, Sw("Z24/Z14"), true);
        Assert.Contains("petlju", reason);
    }

    [Fact]
    public void Tagged_switch_cannot_be_operated()
    {
        var engine = Engine();
        engine.SetTag(Sw("Z13/Z14"), "Radovi", "test");
        Assert.False(engine.Operate(Sw("Z13/Z14"), false, "test").Ok);
        Assert.True(engine.Snapshot.Closed[Sw("Z13/Z14")]);
    }

    [Fact]
    public void Manual_switch_moves_only_after_the_crew_arrives()
    {
        var engine = Engine();
        var sw = Sw("Z14/Z15");
        Assert.True(engine.Operate(sw, false, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(9));
        Assert.True(engine.Snapshot.Closed[sw]);
        engine.Advance(TimeSpan.FromMinutes(2));
        Assert.False(engine.Snapshot.Closed[sw]);
        Assert.Equal(Model.BusById("Z15").Customers, engine.Snapshot.CustomersOut);
    }

    [Theory]
    [MemberData(nameof(LiveBranches))]
    public void Every_fault_is_inside_the_zone_found_from_indicators(string branch)
    {
        var engine = Engine();
        Assert.True(engine.InjectFault(Model.BranchById(branch).Index, "test").Ok);
        var fault = engine.Snapshot.Faults.Single();
        Assert.Contains(Model.BranchNode(fault.Branch), fault.Nodes);
    }

    [Theory]
    [MemberData(nameof(LiveBranches))]
    public void Full_fault_cycle_in_the_evening_peak(string branch) => FullFaultCycle(branch, Evening, peak: true);

    [Theory]
    [MemberData(nameof(LiveBranches))]
    public void Full_fault_cycle_at_night(string branch) => FullFaultCycle(branch, new(2026, 1, 15, 0, 30, 0), peak: false);

    private static void FullFaultCycle(string branch, DateTime at, bool peak)
    {
        var engine = Engine(at);
        var index = Model.BranchById(branch).Index;
        engine.InjectFault(index, "test");
        var outAtFault = engine.Snapshot.CustomersOut;
        Assert.True(outAtFault > 0);

        engine.Advance(TimeSpan.FromMinutes(5));
        var s = engine.Snapshot;
        AssertSafe(s);
        Assert.Equal(PlanStatus.Completed, s.Plan!.Status);
        Assert.Equal(s.Plan.CustomersOutAfter, s.CustomersOut);
        Assert.True(s.CustomersOut < outAtFault);
        // Remote restoration is fast enough for part of the customers to see only a momentary interruption.
        Assert.True(s.Reliability.MomentaryInterruptions > 0);

        // Crew finds the exact cable, operator approves manual switching.
        engine.Advance(GridEngine.FaultLocatingTime);
        s = engine.Snapshot;
        Assert.True(s.Faults.Single().Located);
        Assert.Equal(PlanStatus.Proposed, s.Plan!.Status);
        Assert.True(engine.ApprovePlan(s.Plan.Id, "test").Ok);
        for (var i = 0; i < 100; i++) { engine.Advance(TimeSpan.FromMinutes(1)); AssertSafe(engine.Snapshot); }
        s = engine.Snapshot;
        Assert.Equal(PlanStatus.Completed, s.Plan!.Status);
        // At night there is capacity for everyone. In the peak a shortfall is possible, but must be explained.
        if (!peak || s.Plan.Note is null) Assert.Equal(CustomersWithoutAnyPath(index), s.CustomersOut);
        else Assert.True(s.CustomersOut <= CustomersWithoutAnyPath(index) + 10);
        Assert.Equal(FaultStage.UnderRepair, s.Faults.Single().Stage);

        // Repair, then the approved return to the normal state.
        engine.Advance(GridEngine.RepairTime);
        s = engine.Snapshot;
        Assert.Empty(s.Faults);
        Assert.Equal(PlanKind.ReturnToNormal, s.Plan!.Kind);
        var sustained = s.Reliability.SustainedInterruptions;
        Assert.True(engine.ApprovePlan(s.Plan.Id, "test").Ok);
        for (var i = 0; i < 100; i++) { engine.Advance(TimeSpan.FromMinutes(1)); AssertSafe(engine.Snapshot); }
        s = engine.Snapshot;
        Assert.True(s.IsNormalState);
        Assert.Equal(0, s.CustomersOut);
        Assert.Equal(sustained, s.Reliability.SustainedInterruptions);
    }

    [Theory]
    [MemberData(nameof(LiveBranches))]
    public void Restoration_respects_loading_and_voltage_limits(string branch)
    {
        var engine = Engine();
        engine.InjectFault(Model.BranchById(branch).Index, "test");
        var plan = engine.Snapshot.Plan!;
        Assert.True(plan.MaxLoadingAfter <= SwitchingPlanner.MaxLoadingPercent);
        Assert.True(plan.MinVoltageAfter >= SwitchingPlanner.MinVoltagePu);
    }

    [Fact]
    public void Advisory_mode_waits_for_approval()
    {
        var engine = Engine();
        engine.SetAutoFlisr(false, "test");
        engine.InjectFault(Model.BranchById("Z12-Z13").Index, "test");
        var before = engine.Snapshot.CustomersOut;
        engine.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(PlanStatus.Proposed, engine.Snapshot.Plan!.Status);
        Assert.Equal(before, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void Planner_leaves_tagged_switches_alone()
    {
        var engine = Engine();
        foreach (var id in new[] { "Z15/I15", "Z24/Z14", "Z17/I17" }) engine.SetTag(Sw(id), "Radovi", "test");
        engine.InjectFault(Model.BranchById("Z11-Z12").Index, "test");
        Assert.DoesNotContain(engine.Snapshot.Plan!.Steps, s => engine.Snapshot.Tags[s.Switch] is not null);
    }

    [Theory]
    [MemberData(nameof(LiveBranches))]
    public void Reserve_stays_in_use_while_work_keeps_the_normal_supply_open(string branch)
    {
        var engine = Engine(new DateTime(2026, 1, 15, 2, 0, 0));
        engine.InjectFault(Model.BranchById(branch).Index, "test");
        engine.Advance(GridEngine.FaultLocatingTime);
        if (engine.Snapshot.Plan is { Status: PlanStatus.Proposed } manual) Assert.True(engine.ApprovePlan(manual.Id, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(100));
        var boundary = GridElement.Find(Model, branch)!.Boundary(Model);
        Assert.True(engine.Secure(boundary, 1, "Nalog 1", "test").Ok);
        engine.Advance(GridEngine.RepairTime);
        Assert.Empty(engine.Snapshot.Faults);

        var dark = engine.Snapshot.CustomersOut;
        engine.RequestPlan(PlanKind.ReturnToNormal, "test");
        if (engine.Snapshot.Plan is { Status: PlanStatus.Proposed } partial)
        {
            Assert.True(partial.CustomersOutAfter <= dark);
            Assert.True(engine.ApprovePlan(partial.Id, "test").Ok);
            engine.Advance(TimeSpan.FromMinutes(100));
            Assert.True(engine.Snapshot.CustomersOut <= dark);
        }

        Assert.True(engine.Release(1, "test").Ok);
        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "test").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(100));
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void Proposal_is_withdrawn_when_a_ban_leaves_nothing_to_do()
    {
        var engine = Engine(new DateTime(2026, 1, 15, 2, 0, 0));
        engine.InjectFault(Model.BranchById("Z12-Z13").Index, "test");
        engine.Advance(GridEngine.FaultLocatingTime);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(100) + GridEngine.RepairTime);
        var plan = engine.Snapshot.Plan!;
        Assert.Equal((PlanKind.ReturnToNormal, PlanStatus.Proposed, 0), (plan.Kind, plan.Status, engine.Snapshot.CustomersOut));

        Assert.True(engine.Secure(GridElement.Find(Model, "Z12-Z13")!.Boundary(Model), 1, "Nalog 1", "test").Ok);
        Assert.False(engine.ApprovePlan(plan.Id, "test").Ok);
        Assert.Equal(PlanStatus.Dismissed, engine.Snapshot.Plan!.Status);
        Assert.Contains("zabrane", engine.RequestPlan(PlanKind.ReturnToNormal, "test").Message);

        Assert.True(engine.Release(1, "test").Ok);
        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "test").Ok);
    }

    [Fact]
    public void Stale_proposal_is_replaced_instead_of_executed()
    {
        var engine = Engine();
        engine.SetAutoFlisr(false, "test");
        engine.InjectFault(Model.BranchById("Z11-Z12").Index, "test");
        var plan = engine.Snapshot.Plan!;
        engine.SetTag(plan.Steps[^1].Switch, "Radovi", "test");

        Assert.False(engine.ApprovePlan(plan.Id, "test").Ok);
        Assert.Equal(PlanStatus.Proposed, engine.Snapshot.Plan!.Status);
        Assert.NotEqual(plan.Id, engine.Snapshot.Plan.Id);
    }

    [Fact]
    public void Split_restoration_is_used_when_one_tie_cannot_carry_the_island()
    {
        // Two ties of 60 A each against an island that needs about 100 A.
        var strong = new CableType("strong", 0.1, 0.1, 400);
        var weak = new CableType("weak", 0.1, 0.1, 60);
        var model = new GridBuilder(10)
            .Source("S", "S", 0, 0, 40, 5)
            .Station("A", "A", 1, 0, 100, 10, LoadProfile.Residential)
            .Station("B", "B", 2, 0, 800, 100, LoadProfile.Residential)
            .Station("C", "C", 3, 0, 800, 100, LoadProfile.Residential)
            .Station("D", "D", 1, 1, 10, 1, LoadProfile.Residential)
            .Feeder("F1", "S", "A", 1, strong, remoteTo: true)
            .Section("A", "B", 1, strong, remoteFrom: true, remoteTo: true)
            .Section("B", "C", 1, strong, remoteFrom: true, remoteTo: true)
            .Feeder("F2", "S", "D", 1, strong, remoteTo: true)
            .Section("D", "B", 1, weak, remoteTo: true, openTo: true)
            .Section("D", "C", 1, weak, remoteTo: true, openTo: true)
            .Build();
        var engine = new GridEngine(model, new DateTime(2026, 1, 15, 19, 0, 0), warmUp: false);
        engine.InjectFault(model.BranchById("A-B").Index, "test");
        engine.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(engine.Snapshot.Closed[model.SwitchById("B/D").Index]);
        Assert.True(engine.Snapshot.Closed[model.SwitchById("C/D").Index]);
        Assert.True(engine.Snapshot.Flow.MaxLineLoading <= 100);
    }

    [Fact]
    public void Second_fault_during_restoration_replaces_the_plan()
    {
        var engine = Engine();
        engine.InjectFault(Model.BranchById("Z11-Z12").Index, "test");
        var first = engine.Snapshot.Plan!.Id;
        engine.Advance(TimeSpan.FromSeconds(20));
        engine.InjectFault(Model.BranchById("I14-I15").Index, "test");
        Assert.NotEqual(first, engine.Snapshot.Plan!.Id);
        for (var i = 0; i < 10; i++) { engine.Advance(TimeSpan.FromMinutes(1)); AssertSafe(engine.Snapshot); }
        Assert.Equal(2, engine.Snapshot.Faults.Count);
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plan!.Status);
    }

    [Fact]
    public void Outage_duration_does_not_depend_on_the_tick_length()
    {
        var fine = Engine();
        var coarse = Engine();
        foreach (var e in new[] { fine, coarse }) e.InjectFault(Model.BranchById("Z12-Z13").Index, "test");
        for (var i = 0; i < 600; i++) fine.Advance(TimeSpan.FromSeconds(1));
        coarse.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(fine.Snapshot.Reliability.CustomerMinutes, coarse.Snapshot.Reliability.CustomerMinutes, 0.01);
        Assert.Equal(fine.Snapshot.Reliability.MomentaryInterruptions, coarse.Snapshot.Reliability.MomentaryInterruptions);
    }

    [Fact]
    public void Alarm_stays_until_cleared_and_acknowledged()
    {
        var engine = Engine();
        engine.Operate(Sw("Z13/Z14"), false, "test");
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == "outage" && a.Active);
        engine.Operate(Sw("Z13/Z14"), true, "test");
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == "outage" && !a.Active);
        engine.Acknowledge(null, "test");
        engine.Advance(TimeSpan.FromSeconds(1));
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == "outage");
    }

    /// <summary>Customers behind the faulty cable that no switching could ever reach (radial laterals).</summary>
    private static int CustomersWithoutAnyPath(int branch)
    {
        var all = Enumerable.Repeat(true, Model.Switches.Count).ToArray();
        all[Model.Branches[branch].SwitchFrom] = all[Model.Branches[branch].SwitchTo] = false;
        var reachable = Topology.Flood(Model, all, Model.Substations.Select(s => s.Bus));
        return Model.Buses.Where(b => !reachable.Contains(b.Index)).Sum(b => b.Customers);
    }

    private static void AssertSafe(GridSnapshot s)
    {
        Assert.True(s.Topology.IsRadial);
        Assert.True(s.Flow.Converged);
        foreach (var f in s.Faults) Assert.False(s.Topology.IsLive(Model.BranchNode(f.Branch)), "fault is energised");
    }
}
