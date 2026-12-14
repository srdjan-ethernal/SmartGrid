using System.Text.Json;
using SmartGrid.Core;

namespace SmartGrid.Tests;

public class PersistenceTests
{
    private static readonly GridModel Model = SampleGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);

    private static GridEngine Reload(GridEngine engine)
    {
        var batch = engine.PrepareSave();
        var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(batch.State))!;
        return GridEngine.Restore(SampleGrid.Create(), state, batch.History, batch.Events.Reverse());
    }

    [Theory]
    [InlineData(0.3)]   // during remote switching
    [InlineData(20)]    // while the crew is looking for the fault
    [InlineData(50)]    // plan waiting for approval
    public void Fault_cycle_continues_after_a_restart(double minutes)
    {
        var engine = new GridEngine(SampleGrid.Create(), Evening, warmUp: false);
        engine.InjectFault(Model.BranchById("Z12-Z13").Index, "test");
        engine.Advance(TimeSpan.FromMinutes(minutes));
        var before = engine.Snapshot;

        engine = Reload(engine);
        Assert.Equal(before.Time, engine.Snapshot.Time);
        Assert.Equal(before.Closed, engine.Snapshot.Closed);
        Assert.Equal(before.CustomersOut, engine.Snapshot.CustomersOut);
        Assert.Equal(before.Plan!.Id, engine.Snapshot.Plan!.Id);
        Assert.Equal(before.Faults.Single().Nodes.Order(), engine.Snapshot.Faults.Single().Nodes.Order());

        if (minutes < 50) engine.Advance(TimeSpan.FromMinutes(50 - minutes));
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(30));
        engine = Reload(engine);
        engine.Advance(GridEngine.RepairTime);
        Assert.Empty(engine.Snapshot.Faults);
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        engine.Advance(TimeSpan.FromHours(1));
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void Tags_crew_jobs_and_outage_records_survive_a_restart()
    {
        var engine = new GridEngine(SampleGrid.Create(), Evening, warmUp: false);
        var tagged = Model.SwitchById("Z13/Z14").Index;
        var manual = Model.SwitchById("Z14/Z15").Index;
        engine.SetTag(tagged, "Radovi", "test");
        engine.Operate(manual, false, "test");
        engine.Operate(Model.SwitchById("Z13/Z16").Index, false, "test");
        engine.Advance(TimeSpan.FromMinutes(6));
        var reliability = engine.Snapshot.Reliability;

        engine = Reload(engine);
        Assert.Equal("Radovi", engine.Snapshot.Tags[tagged]);
        Assert.Equal(reliability, engine.Snapshot.Reliability);
        Assert.True(engine.Snapshot.Closed[manual]);
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.False(engine.Snapshot.Closed[manual]);
    }

    [Fact]
    public void Events_are_handed_over_once_and_only_after_confirmation()
    {
        var engine = new GridEngine(SampleGrid.Create(), Evening, warmUp: false);
        engine.Audit("ana", "Prijava");
        var first = engine.PrepareSave();
        var retry = engine.PrepareSave();
        Assert.Equal(first.Events, retry.Events);
        Assert.Contains(first.Events, e => e is { Source: "ana", Text: "Prijava" });

        engine.Audit("ana", "Odjava"); // arrives while the batch is being written
        engine.ConfirmSaved(first);
        Assert.Equal("Odjava", Assert.Single(engine.PrepareSave().Events).Text);
    }

    [Fact]
    public void State_of_another_network_is_refused()
    {
        var state = new GridEngine(SampleGrid.Create(), Evening, warmUp: false).PrepareSave().State;
        Assert.Throws<InvalidOperationException>(() =>
            GridEngine.Restore(SampleGrid.Create(), state with { ModelFingerprint = "other" }, [], []));
    }
}
