using System.Text.Json;
using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>Switching a place of work off with as few customers without supply as possible.</summary>
public class PlannedWorkTests
{
    private static readonly DateTime Morning = new(2026, 5, 14, 8, 0, 0);

    private static GridElement Element(GridModel model, string id) => GridElement.Find(model, id)!;

    private static WorkProgram Plan(GridEngine engine, string element, DateTime? from = null, double hours = 6, params WorkProgram[] others)
    {
        var start = from ?? Morning;
        var (program, problem) = engine.PlanWork(Element(engine.Model, element), start, start.AddHours(hours), others);
        Assert.True(program is not null, problem);
        return program;
    }

    private static string Steps(IEnumerable<WorkStep> steps) => string.Join(" ", steps.Select(s => (s.Close ? "+" : "-") + s.Switch));

    /// <summary>Carries the steps out one by one and fails where the interlock would not let them through.</summary>
    private static bool[] Walk(GridModel model, WorkProgram program, bool[]? from = null)
    {
        var closed = from ?? model.NormalState();
        foreach (var step in program.Steps)
        {
            var sw = model.SwitchById(step.Switch).Index;
            Assert.Null(Interlock.Check(model, closed, new string?[closed.Length], new HashSet<int>(), sw, step.Close));
            closed[sw] = step.Close;
        }
        return closed;
    }

    /// <summary>Feeder F1 feeds A1 and B1, and F2 can take B1 over only when the demand is low.</summary>
    private static GridModel Narrow()
    {
        var cable = new CableType("cable", 0.1, 0.1, 150);
        var model = new GridBuilder(10).Source("S", "S", 0, 0, 40, 5);
        foreach (var (feeder, first, second) in new[] { (1, 200, 1000), (2, 900, 900) })
            model.Station($"A{feeder}", $"A{feeder}", 1, feeder, first, 100, LoadProfile.Industrial)
                .Station($"B{feeder}", $"B{feeder}", 2, feeder, second, 10 * feeder, LoadProfile.Industrial)
                .Feeder($"F{feeder}", "S", $"A{feeder}", 1, cable, remoteTo: true).Section($"A{feeder}", $"B{feeder}", 1, cable, remoteFrom: true, remoteTo: true);
        return model.Section("B1", "B2", 1, cable, remoteFrom: true, openFrom: true).Build();
    }

    [Fact]
    public void Everybody_behind_the_place_of_work_moves_to_a_reserve_first()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Morning, warmUp: false);
        var program = Plan(engine, "Z13");
        Assert.Equal(["Z13"], program.Dark.Select(s => s.Id));
        Assert.Equal(["Z14", "Z15", "Z16", "Z17"], program.Brief.Select(s => s.Id).Order());
        Assert.All(program.Brief, s => Assert.InRange(s.Minutes, 0.1, 5));
        Assert.Equal("Z13/Z12", program.Steps[^1].Switch); // its own supply comes last
        Assert.False(program.Steps[^1].Close);

        var closed = Walk(model, program);
        var after = Topology.Trace(model, closed);
        Assert.All(program.Bans, b => Assert.False(closed[model.SwitchById(b).Index]));
        Assert.Equal(["Z13"], model.Buses.Where(b => !after.IsLive(b.Index)).Select(b => b.Id));
        Assert.InRange(program.MaxLoading, 1, 100);
        Assert.True(program.EnergyKwh > 0);
        Assert.NotEmpty(program.Return);
        foreach (var step in program.Return) closed[model.SwitchById(step.Switch).Index] = step.Close;
        Assert.Equal(model.NormalState(), closed);
        // Nothing has happened in the network itself.
        Assert.Equal(model.NormalState(), engine.Snapshot.Closed);
        Assert.Null(engine.Snapshot.Plan);
    }

    [Theory]
    [InlineData("Z12-Z13")]
    [InlineData("Z15")]
    [InlineData("TSZ-Z11")]
    public void Every_kind_of_place_can_be_switched_off(string place)
    {
        var model = SampleGrid.Create();
        var program = Plan(new GridEngine(model, Morning, warmUp: false), place);
        var after = Topology.Trace(model, Walk(model, program));
        Assert.DoesNotContain(Element(model, place).Nodes(model), after.IsLive);
        Assert.Equal(program.Dark.Select(s => s.Id).Order(), model.Buses.Where(b => !after.IsLive(b.Index)).Select(b => b.Id).Order());
    }

    [Fact]
    public void The_switch_that_is_worked_on_needs_both_of_its_sides_without_voltage()
    {
        var model = SampleGrid.Create();
        var sw = model.Switches.First(s => s.IsOperable && s.Bus == model.BusById("Z14").Index && s.NormallyClosed);
        var program = Plan(new GridEngine(model, Morning, warmUp: false), sw.Id);
        Assert.DoesNotContain(program.Steps, s => s.Switch == sw.Id);
        var after = Topology.Trace(model, Walk(model, program));
        Assert.False(after.IsLive(sw.Bus) || after.IsLive(model.BranchNode(sw.Branch)));
    }

    [Fact]
    public void A_whole_substation_is_refused()
    {
        var engine = new GridEngine(SampleGrid.Create(), Morning, warmUp: false);
        var (program, problem) = engine.PlanWork(Element(engine.Model, "TSZ"), Morning, Morning.AddHours(2), []);
        Assert.Null(program);
        Assert.Contains("ne može da se isključi", problem);
    }

    [Fact]
    public void The_hour_decides_how_many_stay_without_supply()
    {
        var engine = new GridEngine(Narrow(), Morning, warmUp: false);
        var day = Plan(engine, "A1", hours: 4);
        Assert.Equal(["A1", "B1"], day.Dark.Select(s => s.Id));
        Assert.NotNull(day.Note);
        var night = Plan(engine, "A1", Morning.Date.AddHours(23), 4);
        Assert.Equal(["A1"], night.Dark.Select(s => s.Id));
        Assert.True(night.EnergyKwh < day.EnergyKwh);
    }

    [Fact]
    public void Works_at_the_same_time_do_not_count_on_the_same_reserve()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Morning, warmUp: false);
        var first = Plan(engine, "Z13");
        var alone = Plan(engine, "Z23");
        var second = Plan(engine, "Z23", others: first);
        Assert.Empty(first.Steps.Select(s => s.Switch).Intersect(second.Steps.Select(s => s.Switch)));
        Assert.True(second.CustomersDark >= alone.CustomersDark);
        var closed = Walk(model, second, Walk(model, first));
        Assert.True(Topology.Trace(model, closed).IsRadial);
        Assert.Null(engine.PlanWork(Element(model, "Z12-Z13"), Morning, Morning.AddHours(1), [first]).Program);
    }

    [Fact]
    public void The_work_is_switched_off_secured_and_returned_to_normal()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Morning, warmUp: false);
        var element = Element(model, "Z13");
        var place = new WorkPlace("Z13", 7, "nalog 7", Morning.AddHours(6));
        Assert.False(engine.RequestIsolation(element, place, _ => "Nije odobreno", "ana").Ok);
        Assert.Null(engine.Snapshot.Plan);

        WorkProgram? seen = null;
        Assert.True(engine.RequestIsolation(element, place, p => { seen = p; return null; }, "ana").Ok);
        Assert.Equal(Steps(Plan(engine, "Z13").Steps), Steps(seen!.Steps));
        var plan = engine.Snapshot.Plan!;
        Assert.Equal((PlanKind.Isolation, 7), (plan.Kind, plan.Work!.Order));
        Assert.True(engine.ApprovePlan(plan.Id, "ana").Ok);
        Assert.False(engine.RequestIsolation(element, place, _ => null, "ana").Ok);

        engine.Advance(TimeSpan.FromMinutes(3));
        engine = GridEngine.Restore(model, JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(engine.PrepareSave().State))!, [], []); // in the middle of it
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plans.Single(p => p.Kind == PlanKind.Isolation).Status);
        Assert.Null(engine.WorkObstacle(element, 7));
        Assert.Equal(element.Nodes(model).Count(n => !model.IsBranchNode(n)), model.Buses.Count(b => !engine.Snapshot.Topology.IsLive(b.Index)));
        Assert.DoesNotContain(engine.Snapshot.Plans, p => p.IsActive);
        var refused = engine.RequestPlan(PlanKind.ReturnToNormal, "ana");
        Assert.False(refused.Ok);
        Assert.Contains("nalogu 7", refused.Message);

        Assert.True(engine.ExtendWork(7, Morning.AddHours(9), accept: false, "ana").Ok);
        Assert.Equal(Morning.AddHours(9), engine.Snapshot.Plans.Single(p => p.Kind == PlanKind.Isolation).Work!.Until);

        Assert.True(engine.Release(7, "ana").Ok);
        var back = engine.Snapshot.Plans.Single(p => p.IsActive);
        Assert.Equal(PlanKind.ReturnToNormal, back.Kind);
        Assert.True(engine.ApprovePlan(back.Id, "ana").Ok);
        engine.Advance(TimeSpan.FromHours(1));
        Assert.Equal(model.NormalState(), engine.Snapshot.Closed);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void A_longer_job_is_checked_against_the_coming_peak()
    {
        var model = Narrow();
        var night = Morning.Date.AddHours(1);
        var engine = new GridEngine(model, night, warmUp: false);
        Assert.True(engine.RequestIsolation(Element(model, "A1"), new("A1", 3, "nalog 3", night.AddHours(3)), _ => null, "ana").Ok);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "ana").Ok);
        engine.Advance(TimeSpan.FromMinutes(40));
        Assert.Null(engine.WorkObstacle(Element(model, "A1"), 3));
        var refused = engine.ExtendWork(3, night.AddHours(10), accept: false, "ana");
        Assert.False(refused.Ok);
        Assert.Contains("%", refused.Message);
        Assert.True(engine.ExtendWork(3, night.AddHours(10), accept: true, "ana").Ok);
    }

    [Fact]
    public void Nothing_is_switched_off_where_there_is_a_fault_or_where_the_network_has_changed()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Morning, warmUp: false);
        var place = new WorkPlace("Z13", 7, "nalog 7", Morning.AddHours(6));
        Assert.True(engine.RequestIsolation(Element(model, "Z13"), place, _ => null, "ana").Ok);
        var plan = engine.Snapshot.Plan!;
        var tie = plan.Steps.First(s => s.Close).Switch;
        Assert.True(engine.SetTag(tie, "ispitivanje", "ana").Ok);
        Assert.False(engine.ApprovePlan(plan.Id, "ana").Ok);
        Assert.DoesNotContain(engine.Snapshot.Plans, p => p.IsActive);

        engine.InjectFault(model.BranchById("Z12-Z13").Index, "test");
        Assert.False(engine.RequestIsolation(Element(model, "Z13"), place, _ => null, "ana").Ok);
    }

    [Fact]
    public void Plans_of_a_large_network_can_be_carried_out()
    {
        var model = LargeGrid.Create();
        var engine = new GridEngine(model, Morning, warmUp: false);
        var random = new Random(15);
        var places = model.Buses.Where(b => !b.IsSource).OrderBy(_ => random.Next()).Take(25).Select(b => b.Id)
            .Concat(model.Branches.OrderBy(_ => random.Next()).Take(25).Select(b => b.Id)).ToList();
        var planned = 0;
        foreach (var id in places)
        {
            var (program, problem) = engine.PlanWork(Element(model, id), Morning, Morning.AddHours(6), [], quick: true);
            if (program is null) { Assert.NotNull(problem); continue; }
            planned++;
            var closed = Walk(model, program);
            Assert.All(program.Bans, b => Assert.False(closed[model.SwitchById(b).Index]));
            var after = Topology.Trace(model, closed);
            Assert.True(after.IsRadial);
            Assert.Equal(program.Dark.Select(s => s.Id).Order(), model.Buses.Where(b => !after.IsLive(b.Index)).Select(b => b.Id).Order());
            Assert.Empty(program.Dark.Select(s => s.Id).Intersect(program.Brief.Select(s => s.Id)));
            if (program.Steps.Any(s => s.Close)) Assert.InRange(program.MaxLoading, 0, SwitchingPlanner.MaxLoadingPercent);
        }
        Assert.InRange(planned, 40, 50);
    }
}
