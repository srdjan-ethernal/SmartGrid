using SmartGrid.Core;

namespace SmartGrid.Tests;

public class NetworkChangeTests
{
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);
    private static readonly GridModel Old = SampleGrid.Create();

    private static GridEngine Engine() => new(SampleGrid.Create(), Evening, warmUp: false);

    private static GridEngine Continue(GridEngine engine, GridModel next)
    {
        engine.Retire();
        return engine.ContinueWith(next, "admin");
    }

    /// <summary>The same network with the rows in another order and without one lateral, as a new export could look.</summary>
    internal static GridModel NewVersion(bool withLateral = true)
    {
        var buses = Old.Buses.Where(b => withLateral || b.Id != "Z17").Reverse().Select((b, i) => b with { Index = i }).ToList();
        var index = buses.ToDictionary(b => b.Id, b => b.Index);
        var branches = new List<Branch>();
        var switches = new List<Switch>();
        foreach (var b in Old.Branches.Reverse())
        {
            if (!index.TryGetValue(Old.Buses[b.From].Id, out var from) || !index.TryGetValue(Old.Buses[b.To].Id, out var to)) continue;
            var i = branches.Count;
            switches.Add(Old.Switches[b.SwitchFrom] with { Index = 2 * i, Bus = from, Branch = i });
            switches.Add(Old.Switches[b.SwitchTo] with { Index = 2 * i + 1, Bus = to, Branch = i });
            branches.Add(b with { Index = i, From = from, To = to, SwitchFrom = 2 * i, SwitchTo = 2 * i + 1 });
        }
        return new GridModel
        {
            Name = "Nova verzija", NominalKv = 10, Buses = buses, Branches = branches, Switches = switches,
            Substations = [.. Old.Substations.Select(s => s with { Bus = index[Old.Buses[s.Bus].Id] })],
            Feeders = [.. Old.Feeders.Select(f => f with { HeadSwitch = switches.First(s => s.Id == Old.Switches[f.HeadSwitch].Id).Index })],
            Plants = [.. Old.Plants.Select(p => p with { Bus = index[Old.Buses[p.Bus].Id] })],
        };
    }

    [Fact]
    public void Positions_bans_and_outages_follow_the_apparatus_into_the_new_version()
    {
        var engine = Engine();
        engine.SetTag(Old.SwitchById("Z13/Z14").Index, "Radovi", "ana");
        engine.Operate(Old.SwitchById("Z13/Z16").Index, false, "ana");
        engine.SetTapManual(1, true, "ana");
        engine.MoveTap(1, 1, "ana");
        engine.Advance(TimeSpan.FromMinutes(10));
        var before = engine.Snapshot;

        var model = NewVersion();
        var after = Continue(engine, model).Snapshot;
        Assert.Equal("Radovi", after.Tags[model.SwitchById("Z13/Z14").Index]);
        Assert.Single(after.Tags, t => t is not null);
        Assert.False(after.Closed[model.SwitchById("Z13/Z16").Index]);
        Assert.Equal(before.CustomersOut, after.CustomersOut);
        Assert.Equal(before.Time, after.Time);
        Assert.Equal(before.Reliability.CustomerMinutes, after.Reliability.CustomerMinutes, 0.01);
        Assert.Equal(before.Taps[1], after.Taps[1]);
        Assert.Contains(after.Alarms, a => a.Key == "outage" && a.Active);
        Assert.Equal("admin", after.Events[0].Source == "Alarm" ? after.Events[1].Source : after.Events[0].Source);
    }

    [Fact]
    public void Corrected_data_of_the_same_network_keep_everything_including_trends()
    {
        var engine = new GridEngine(SampleGrid.Create(), Evening);
        var corrected = SampleGrid.Create();
        corrected = new GridModel
        {
            Name = corrected.Name, NominalKv = corrected.NominalKv, Buses = corrected.Buses, Switches = corrected.Switches,
            Substations = corrected.Substations, Feeders = corrected.Feeders,
            Branches = [.. corrected.Branches.Select(b => b with { LengthKm = b.LengthKm * 1.1 })],
        };
        Assert.Equal(engine.Snapshot.History, Continue(engine, corrected).Snapshot.History);
    }

    [Fact]
    public void Ban_on_an_apparatus_missing_from_the_new_network_stops_the_change()
    {
        var engine = Engine();
        engine.SetTag(Old.SwitchById("Z16/Z17").Index, "Radovi", "ana");
        Assert.Throws<InvalidOperationException>(() => Continue(engine, NewVersion(withLateral: false)));
        engine.Resume();
        Assert.True(engine.SetTag(Old.SwitchById("Z16/Z17").Index, null, "ana").Ok);
        Assert.Equal(Old.Buses.Count - 1, Continue(engine, NewVersion(withLateral: false)).Model.Buses.Count);
    }

    [Theory]
    [InlineData("fault")]
    [InlineData("crew")]
    public void Change_waits_for_work_in_progress(string work)
    {
        var engine = Engine();
        if (work == "fault") engine.InjectFault(0, "ana");
        else engine.Operate(Old.SwitchById("Z14/Z15").Index, false, "ana");
        Assert.NotEmpty(NetworkChange.Plan(Old, engine.PrepareSave().State, NewVersion()).Blockers);
    }

    [Fact]
    public void Different_network_starts_in_its_own_normal_state()
    {
        var engine = Engine();
        engine.Operate(Old.SwitchById("Z13/Z16").Index, false, "ana");
        var after = Continue(engine, LargeGrid.Create()).Snapshot;
        Assert.True(after.IsNormalState);
        Assert.Equal(0, after.CustomersOut);
        Assert.Equal(0, after.Reliability.CustomerMinutes);
    }

    [Fact]
    public void Retired_engine_refuses_commands_and_stands_still()
    {
        var engine = Engine();
        engine.Retire();
        var time = engine.Snapshot.Time;
        engine.Tick(TimeSpan.FromSeconds(5));
        Assert.Equal(time, engine.Snapshot.Time);
        Assert.False(engine.Operate(Old.SwitchById("Z13/Z16").Index, false, "ana").Ok);
        Assert.True(engine.Snapshot.Closed[Old.SwitchById("Z13/Z16").Index]);
    }
}
