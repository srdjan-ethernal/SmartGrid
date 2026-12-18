using SmartGrid.Core;

namespace SmartGrid.Tests;

public class EarthFaultTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    [Fact]
    public void Trials_find_a_simulated_earth_fault_and_isolating_it_takes_the_voltage_away()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        var branch = model.Branches.First(b => b.Id == "Z13-Z14").Index;
        Assert.True(engine.InjectEarthFault(branch, "test").Ok);
        Assert.False(engine.InjectEarthFault(branch, "test").Ok);
        var fault = Assert.Single(engine.EarthFaults);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == $"earth:{fault.Id}" && a.ClearedAt is null);
        Assert.True(engine.EarthVoltage(fault.Id));

        bool Behind(int sw)
        {
            var open = engine.Snapshot.Closed.ToArray();
            open[sw] = false;
            return !Topology.Trace(model, open).IsLive(model.BranchNode(branch));
        }
        Assert.False(engine.TryEarthSwitch(fault.Id, model.Switches.First(s => !s.Remote && engine.Snapshot.Closed[s.Index]).Index, "test").Ok);
        var search = engine.SearchEarthFault(fault.Id)!;
        Assert.True(search.CapacitiveA > 0);
        var before = search.Candidates.Count;
        for (var i = 0; i < 20 && search.Next is { } next; i++)
        {
            // A switch without remote control is tried by a crew, and the result is entered.
            var done = next.Remote ? engine.TryEarthSwitch(fault.Id, next.Switch, "test")
                : engine.RecordEarthTrial(fault.Id, next.Switch, Behind(next.Switch), "test");
            Assert.True(done.Ok, done.Message);
            search = engine.SearchEarthFault(fault.Id)!;
            Assert.True(search.Candidates.Count < before, "every trial narrows it");
            before = search.Candidates.Count;
        }
        Assert.Null(search.Conflict);
        Assert.True(search.Found);
        Assert.Contains(branch, search.Candidates);
        Assert.NotEmpty(search.Isolate);
        Assert.False(engine.CloseEarthFault(fault.Id, "", "test").Ok);

        foreach (var sw in search.Isolate) Assert.True(engine.Operate(sw, false, "test").Ok);
        Assert.False(engine.EarthVoltage(fault.Id));
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == $"earth:{fault.Id}" && a.ClearedAt is null);
        Assert.Equal(fault.Id, Assert.Single(engine.PrepareSave().State.EarthFaults!).Id);
        Assert.True(engine.CloseEarthFault(fault.Id, "otklonjeno", "test").Ok);
        Assert.False(Assert.Single(engine.EarthFaults).Open);
    }

    [Fact]
    public void Without_indicators_entered_results_halve_what_is_left()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        var substation = model.Substations.First().Index;
        Assert.True(engine.ReportEarthFault(substation, "test").Ok);
        var fault = Assert.Single(engine.EarthFaults);
        Assert.Null(engine.EarthVoltage(fault.Id));
        var closed = engine.Snapshot.Closed.ToArray();
        var topology = Topology.Trace(model, closed);
        var area = model.Branches.Where(b => topology.NodeSubstation[model.BranchNode(b.Index)] == substation).ToList();
        var truth = area[area.Count * 2 / 3].Index;
        bool Behind(int sw)
        {
            var open = (bool[])closed.Clone();
            open[sw] = false;
            return !Topology.Trace(model, open).IsLive(model.BranchNode(truth));
        }

        var search = engine.SearchEarthFault(fault.Id)!;
        Assert.Equal(area.Count, search.Candidates.Count);
        Assert.NotEmpty(search.Feeders);
        var trials = 0;
        while (search.Next is { } next && trials < 30)
        {
            Assert.True(engine.RecordEarthTrial(fault.Id, next.Switch, Behind(next.Switch), "test").Ok);
            search = engine.SearchEarthFault(fault.Id)!;
            trials++;
        }
        Assert.True(search.Found, search.Conflict);
        Assert.Contains(truth, search.Candidates);
        Assert.True(trials <= area.Count / 2, $"proba {trials} za {area.Count} deonica");
    }

    [Fact]
    public void Only_the_first_switch_on_each_way_out_is_opened()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        var branch = model.Branches.First(b => b.Id == "Z24-Z25").Index;
        Assert.True(engine.InjectEarthFault(branch, "test").Ok);
        var id = Assert.Single(engine.EarthFaults).Id;
        var search = engine.SearchEarthFault(id)!;
        for (var i = 0; i < 20 && search.Next is { } next; i++)
        {
            var open = engine.Snapshot.Closed.ToArray();
            open[next.Switch] = false;
            engine.RecordEarthTrial(id, next.Switch, !Topology.Trace(model, open).IsLive(model.BranchNode(branch)), "test");
            search = engine.SearchEarthFault(id)!;
        }
        Assert.Equal([branch], search.Candidates);
        Assert.Equal(["Z24/Z25", "Z25/Z24"], search.Isolate.Select(sw => model.Switches[sw].Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Contradicting_results_are_reported()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening);
        Assert.True(engine.ReportEarthFault(0, "test").Ok);
        var id = Assert.Single(engine.EarthFaults).Id;
        var heads = engine.SearchEarthFault(id)!.Feeders;
        Assert.True(heads.Count >= 2);
        engine.RecordEarthTrial(id, heads[0].Switch, true, "test");
        engine.RecordEarthTrial(id, heads[1].Switch, true, "test");
        Assert.NotNull(engine.SearchEarthFault(id)!.Conflict);
    }
}
