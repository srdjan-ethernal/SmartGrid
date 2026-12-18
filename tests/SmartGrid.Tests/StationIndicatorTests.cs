using SmartGrid.Core;

namespace SmartGrid.Tests;

public class StationIndicatorTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 19, 0, 0);

    private static (GridModel Model, GridEngine Engine, Fault Fault) FaultBehindZ23()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z24-Z25").Index, "ana").Ok);
        return (model, engine, Assert.Single(engine.Snapshot.Faults));
    }

    private static int Node(GridModel model, string branch) => model.BranchNode(model.Branches.First(b => b.Id == branch).Index);

    [Fact]
    public void The_suspected_section_behind_the_remote_station_holds_several_stations()
    {
        var (model, _, fault) = FaultBehindZ23();
        Assert.Contains(model.BusById("Z24").Index, fault.Nodes);
        Assert.Contains(model.BusById("Z25").Index, fault.Nodes);
        Assert.Contains(Node(model, "Z23-Z24"), fault.Nodes);
        Assert.True(fault.Entry >= 0);
    }

    [Fact]
    public void An_indicator_that_saw_the_current_and_one_that_did_not_leave_only_the_part_between()
    {
        var (model, engine, fault) = FaultBehindZ23();
        var (z24, z25) = (model.BusById("Z24").Index, model.BusById("Z25").Index);
        engine.SetStationIndicators(new Dictionary<int, (bool, DateTime)> { [z24] = (true, DateTime.UtcNow) });
        var narrowed = Assert.Single(engine.Snapshot.Faults);
        Assert.Contains(Node(model, "Z24-Z25"), narrowed.Nodes);
        Assert.DoesNotContain(Node(model, "Z23-Z24"), narrowed.Nodes);
        Assert.Contains(z25, narrowed.Nodes);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("struja kvara je prošla kroz Z24"));

        // "Nothing seen" right after the trip is too early to count.
        engine.SetStationIndicators(new Dictionary<int, (bool, DateTime)> { [z24] = (true, DateTime.UtcNow), [z25] = (false, DateTime.UtcNow) });
        Assert.Contains(z25, engine.Snapshot.Faults.Single().Nodes);
        engine.Advance(TimeSpan.FromMinutes(1));
        engine.SetStationIndicators(new Dictionary<int, (bool, DateTime)> { [z24] = (true, DateTime.UtcNow), [z25] = (false, DateTime.UtcNow.AddSeconds(1)) });
        var nodes = engine.Snapshot.Faults.Single().Nodes;
        Assert.DoesNotContain(z25, nodes);
        Assert.Contains(Node(model, "Z24-Z25"), nodes);
        Assert.Contains(z24, nodes);
        Assert.True(nodes.Count < fault.Nodes.Count);
    }

    [Fact]
    public void Indicators_off_the_way_of_the_current_or_from_before_the_fault_change_nothing()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        // On long before the fault: an old latch, not this fault.
        engine.SetStationIndicators(new Dictionary<int, (bool, DateTime)> { [model.BusById("Z24").Index] = (true, DateTime.UtcNow) });
        engine.Advance(TimeSpan.FromMinutes(10));
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z24-Z25").Index, "ana").Ok);
        var before = engine.Snapshot.Faults.Single().Nodes;
        engine.SetStationIndicators(new Dictionary<int, (bool, DateTime)> { [model.BusById("Z24").Index] = (true, DateTime.UtcNow) });
        Assert.True(before.SetEquals(engine.Snapshot.Faults.Single().Nodes));
    }

    [Fact]
    public void The_simulation_knows_which_stations_the_fault_current_went_through()
    {
        var (model, engine, _) = FaultBehindZ23();
        var passage = engine.FaultPassage().Select(b => model.Buses[b].Id).ToHashSet();
        Assert.Equal(["Z21", "Z22", "Z23", "Z24"], passage.Order());
    }
}
