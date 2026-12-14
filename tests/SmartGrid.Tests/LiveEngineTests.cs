using System.Text.Json;
using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>Decisions of the engine about what the equipment reports, without any connection and with its own clock.</summary>
public class LiveEngineTests
{
    private static readonly GridModel Sample = SampleGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);
    private static readonly FieldMap Map = FieldMap.Create(ScadaConfig.Propose(Sample) with { ReclosingSeconds = 5 }, Sample, trial: true).Map!;
    private static readonly int Breaker = Sample.Feeders[0].HeadSwitch;

    private static int Sw(string id) => Sample.SwitchById(id).Index;
    private static FieldValue On(SignalKind kind, int element) => new(kind, element, 1, true);
    private static FieldValue Off(SignalKind kind, int element) => new(kind, element, 0, true);

    private static List<FieldValue> AllGood(bool[] closed)
    {
        var all = new List<FieldValue>();
        foreach (var s in Sample.Switches)
        {
            if (Map.Setup.Telemetered[s.Index]) all.Add(new(SignalKind.Position, s.Index, closed[s.Index] ? 1 : 0, true));
            if (Map.Setup.Trip[s.Index]) all.Add(Off(SignalKind.Trip, s.Index));
            if (Map.Setup.Indicator[s.Index]) all.Add(Off(SignalKind.Indicator, s.Index));
        }
        return all;
    }

    private static (GridEngine Engine, List<PendingCommand> Sent) Start(bool control = true)
    {
        var engine = new GridEngine(Map.Model, Evening, live: Map.Setup);
        var sent = new List<PendingCommand>();
        engine.CommandIssued += sent.Add;
        engine.Receive(AllGood(Sample.NormalState()));
        if (control) engine.SetControl(true, "admin");
        return (engine, sent);
    }

    private static void Seconds(GridEngine engine, double seconds) => engine.Tick(TimeSpan.FromSeconds(seconds));

    /// <summary>Remote switches with an indicator that saw the fault current, as the equipment would report them.</summary>
    private static List<int> Passed(string section)
    {
        var topology = Topology.Trace(Sample, Sample.NormalState());
        return [.. topology.PathToSource(Sample, Sample.BranchNode(Sample.BranchById(section).Index)).Where(sw => sw != Breaker && Map.Setup.Indicator[sw])];
    }

    private static void Trip(GridEngine engine) => engine.Receive([Off(SignalKind.Position, Breaker), On(SignalKind.Trip, Breaker)]);

    private static string Section => Sample.Branches.First(b => Topology.Trace(Sample, Sample.NormalState()).NodeFeeder[Sample.BranchNode(b.Index)] == 0 && Passed(b.Id).Count >= 2).Id;

    [Fact]
    public void Breaker_opened_by_a_command_or_by_hand_is_not_a_fault()
    {
        var (engine, sent) = Start();
        Assert.True(engine.Operate(Breaker, false, "ana").Ok);
        engine.Receive([Off(SignalKind.Position, sent.Single().Switch)]);
        Seconds(engine, 60);
        Assert.Empty(engine.Snapshot.Faults);

        (engine, _) = Start();
        engine.Receive([Off(SignalKind.Position, Breaker)]);
        Seconds(engine, 60);
        Assert.Empty(engine.Snapshot.Faults);
        // A protection signal long after the opening belongs to something else, for example a test of the relay.
        engine.Receive([On(SignalKind.Trip, Breaker)]);
        Seconds(engine, 60);
        Assert.Empty(engine.Snapshot.Faults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Trip_signal_may_come_before_or_after_the_position(bool signalFirst)
    {
        var (engine, _) = Start();
        FieldValue[] order = signalFirst ? [On(SignalKind.Trip, Breaker), Off(SignalKind.Position, Breaker)] : [Off(SignalKind.Position, Breaker), On(SignalKind.Trip, Breaker)];
        engine.Receive([order[0]]);
        Seconds(engine, 2);
        engine.Receive([order[1]]);
        Seconds(engine, 2);
        Assert.Empty(engine.Snapshot.Faults); // reclosing may still succeed
        engine.Receive([Off(SignalKind.Trip, Breaker)]); // a short pulse is enough
        Seconds(engine, 4);
        Assert.Single(engine.Snapshot.Faults);
        Seconds(engine, 120);
        Assert.Single(engine.Snapshot.Faults);
    }

    [Fact]
    public void Nothing_may_energise_a_tripped_feeder_before_the_fault_is_examined()
    {
        var (engine, sent) = Start();
        // The position comes first, and at that moment nothing says yet that it was the protection.
        engine.Receive([Off(SignalKind.Position, Breaker)]);
        Refused();
        Seconds(engine, 1);
        engine.Receive([On(SignalKind.Trip, Breaker)]);
        Refused();
        Seconds(engine, 4);
        Refused();
        Assert.Equal([Breaker], engine.Snapshot.Live!.Undecided);
        Seconds(engine, 2);
        Assert.Empty(engine.Snapshot.Live!.Undecided);
        Assert.Single(engine.Snapshot.Faults);
        Assert.Empty(sent);

        void Refused()
        {
            Assert.False(engine.Operate(Breaker, true, "ana").Ok);
            Assert.False(engine.RequestPlan(PlanKind.ReturnToNormal, "ana").Ok);
            var normal = Topology.Trace(Sample, Sample.NormalState());
            foreach (var tie in Sample.Switches.Where(s => s.IsOperable && !s.NormallyClosed && (normal.NodeFeeder[s.Bus] == 0 || normal.NodeFeeder[Sample.BranchNode(s.Branch)] == 0)))
                Assert.False(engine.Operate(tie.Index, true, "ana").Ok);
        }
    }

    [Fact]
    public void Failed_command_is_shown_until_the_next_one_or_a_change_of_position()
    {
        var (engine, sent) = Start();
        var sw = Sw("Z13/Z16");
        Assert.True(engine.Operate(sw, false, "ana").Ok);
        engine.CommandRejected(sent[^1].Id, "uređaj je odbio");
        Assert.Equal("uređaj je odbio", engine.Snapshot.Live!.Failures[sw]);
        Assert.True(engine.Snapshot.Closed[sw]);

        Assert.True(engine.Operate(sw, false, "ana").Ok);
        Assert.Empty(engine.Snapshot.Live!.Failures);
        Seconds(engine, 120);
        Assert.Contains(sw, engine.Snapshot.Live!.Failures.Keys);
        engine.Receive([Off(SignalKind.Position, sw)]);
        Assert.Empty(engine.Snapshot.Live!.Failures);
    }

    [Fact]
    public void Connecting_for_a_moment_raises_no_alarms_but_a_lasting_loss_does()
    {
        var engine = new GridEngine(Map.Model, Evening, live: Map.Setup);
        engine.SetLinks([new("TS", false, Evening, "Povezivanje")]);
        Seconds(engine, 4);
        Assert.Empty(engine.Snapshot.Alarms);
        Seconds(engine, 7);
        Assert.Equal(2, engine.Snapshot.Alarms.Count(a => a.Active));
    }

    [Fact]
    public void Late_indicator_stops_the_plan_and_moves_the_zone()
    {
        var (engine, sent) = Start();
        engine.SetAutoFlisr(true, "ana");
        var passed = Passed(Section);
        Trip(engine);
        Seconds(engine, 6);
        var first = engine.Snapshot.Faults.Single();
        Assert.Equal(PlanStatus.Executing, engine.Snapshot.Plan!.Status);
        Seconds(engine, 0.1);
        var before = sent.Count;

        engine.Receive([.. passed.Select(sw => On(SignalKind.Indicator, sw))]);
        var s = engine.Snapshot;
        Assert.Contains(Sample.BranchNode(Sample.BranchById(Section).Index), s.Faults.Single().Nodes);
        Assert.False(s.Faults.Single().Nodes.SetEquals(first.Nodes));
        Assert.NotEqual(PlanStatus.Executing, s.Plan!.Status); // a person has to look first
        Seconds(engine, 30);
        Assert.Equal(before, sent.Count);
    }

    [Fact]
    public void Contradictory_indicators_suspect_the_whole_feeder_and_nothing_runs_by_itself()
    {
        var (engine, sent) = Start();
        engine.SetAutoFlisr(true, "ana");
        var passed = Passed(Section);
        // The far one saw the current, the near one claims that it did not.
        var far = passed.MaxBy(sw => Topology.Trace(Sample, Sample.NormalState()).PathToSource(Sample, Sample.BranchNode(Sample.Switches[sw].Branch)).Count());
        engine.Receive([On(SignalKind.Indicator, far), Off(SignalKind.Position, Breaker), On(SignalKind.Trip, Breaker)]);
        Seconds(engine, 10);
        var normal = Topology.Trace(Sample, Sample.NormalState());
        var zone = engine.Snapshot.Faults.Single().Nodes;
        Assert.All(Sample.Branches.Where(b => normal.NodeFeeder[Sample.BranchNode(b.Index)] == 0), b => Assert.Contains(Sample.BranchNode(b.Index), zone));
        Assert.Empty(sent);
        Assert.NotEqual(PlanStatus.Executing, engine.Snapshot.Plan?.Status);
    }

    [Fact]
    public void Indicator_left_on_from_before_or_without_a_link_says_nothing()
    {
        var (engine, _) = Start();
        var passed = Passed(Section);
        engine.Receive([.. passed.Select(sw => On(SignalKind.Indicator, sw))]);
        Seconds(engine, 300);
        // The link breaks and returns: the same old signal must not look new.
        engine.Receive([.. passed.Select(sw => new FieldValue(SignalKind.Indicator, sw, 0, false))]);
        engine.Receive([.. passed.Select(sw => On(SignalKind.Indicator, sw))]);
        Trip(engine);
        Seconds(engine, 10);
        var fault = engine.Snapshot.Faults.Single();
        Assert.Equal([Breaker], fault.Indicators);
        // They neither prove nor exclude anything, so everything behind them stays suspected too.
        Assert.Contains(Sample.BranchNode(Sample.BranchById(Section).Index), fault.Nodes);
    }

    [Fact]
    public void Every_fault_is_inside_the_zone_whatever_indicators_are_silent_because_of_the_link()
    {
        var normal = Topology.Trace(Sample, Sample.NormalState());
        foreach (var branch in Sample.Branches.Where(b => normal.NodeFeeder[Sample.BranchNode(b.Index)] == 0))
            foreach (var dead in Sample.Switches.Where(s => Map.Setup.Indicator[s.Index] && normal.NodeFeeder[Sample.BranchNode(s.Branch)] == 0).Select(s => s.Index).Append(-1))
            {
                var (engine, _) = Start();
                if (dead >= 0) engine.Receive([new(SignalKind.Indicator, dead, 0, false)]);
                engine.Receive([.. Passed(branch.Id).Where(sw => sw != dead).Select(sw => On(SignalKind.Indicator, sw)), Off(SignalKind.Position, Breaker), On(SignalKind.Trip, Breaker)]);
                Seconds(engine, 10);
                Assert.Contains(Sample.BranchNode(branch.Index), engine.Snapshot.Faults.Single().Nodes);
            }
    }

    [Fact]
    public void Unexpected_movement_in_the_field_stops_a_running_plan()
    {
        var (engine, sent) = Start();
        engine.SetAutoFlisr(true, "ana");
        Trip(engine);
        Seconds(engine, 6);
        Assert.Equal(PlanStatus.Executing, engine.Snapshot.Plan!.Status);
        // The plan does not count on this feeder at all.
        engine.Receive([Off(SignalKind.Position, Sample.Feeders[^1].HeadSwitch)]);
        Assert.Equal(PlanStatus.Executing, engine.Snapshot.Plan!.Status);
        var reserve = engine.Snapshot.Plan.Area!.Select(n => engine.Snapshot.Topology.NodeFeeder[n]).First(f => f >= 0);
        engine.Receive([Off(SignalKind.Position, Sample.Feeders[reserve].HeadSwitch)]);
        Assert.Equal(PlanStatus.Aborted, engine.Snapshot.Plan!.Status);
        var count = sent.Count;
        Seconds(engine, 60);
        Assert.Equal(count, sent.Count);
    }

    [Fact]
    public void Switching_control_off_stops_everything_that_would_be_sent()
    {
        var (engine, sent) = Start();
        engine.SetAutoFlisr(true, "ana");
        Trip(engine);
        Seconds(engine, 6);
        var count = sent.Count;
        engine.SetControl(false, "ana");
        foreach (var command in sent.ToList()) engine.Receive([new(SignalKind.Position, command.Switch, command.Close ? 1 : 0, true)]);
        Seconds(engine, 60);
        Assert.Equal(count, sent.Count);
        Assert.False(engine.Snapshot.AutoFlisr);
        Assert.Equal(PlanStatus.Aborted, engine.Snapshot.Plan!.Status);
    }

    [Fact]
    public void Unconfirmed_command_asks_for_the_real_positions_and_raises_an_alarm()
    {
        var (engine, sent) = Start();
        var refresh = 0;
        engine.RefreshWanted += () => refresh++;
        var sw = Sw("Z13/Z16");
        engine.Operate(sw, false, "ana");
        Seconds(engine, 29);
        Assert.Single(engine.Snapshot.Live!.Pending);
        Seconds(engine, 2);
        Assert.Empty(engine.Snapshot.Live!.Pending);
        Assert.Equal(1, refresh);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("Z13/Z16: komanda nije potvrđena"));
        engine.Receive([On(SignalKind.Position, sw)]);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("Z13/Z16: komanda"));
        Assert.Single(sent);
    }

    [Fact]
    public void Network_in_a_loop_is_shown_and_can_be_opened_but_not_planned()
    {
        var (engine, sent) = Start();
        var tie = Sample.Switches.First(s => s.IsOperable && !s.NormallyClosed && Map.Setup.Telemetered[s.Index]);
        engine.Receive([On(SignalKind.Position, tie.Index)]);
        var s = engine.Snapshot;
        Assert.False(s.Topology.IsRadial);
        Assert.Contains(s.Alarms, a => a.Text.Contains("petlji"));
        Assert.Equal(0, s.CustomersOut);
        Assert.False(engine.RequestPlan(PlanKind.ReturnToNormal, "ana").Ok);
        Seconds(engine, 600);
        Assert.True(engine.Operate(tie.Index, false, "ana").Ok);
        engine.Receive([Off(SignalKind.Position, sent.Single().Switch)]);
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active);
    }

    [Fact]
    public void Clock_set_back_does_not_freeze_the_system_or_invent_an_outage()
    {
        var (engine, _) = Start();
        engine.Receive([Off(SignalKind.Position, Sw("Z13/Z16"))]);
        engine.Tick(default, Evening.AddMinutes(10));
        var minutes = engine.Snapshot.Reliability.CustomerMinutes;
        engine.Operate(Sw("Z13/Z14"), false, "ana");

        engine.Tick(default, Evening.AddMinutes(10).AddHours(-1));
        Assert.Equal(Evening.AddMinutes(-50), engine.Snapshot.Time);
        Assert.Equal(minutes, engine.Snapshot.Reliability.CustomerMinutes, 0.01);
        Assert.All(engine.Snapshot.History, p => Assert.True(p.Time <= engine.Snapshot.Time));
        engine.Tick(default, Evening.AddMinutes(-50).AddSeconds(31));
        Assert.Empty(engine.Snapshot.Live!.Pending); // the deadline moved together with the clock
    }

    [Fact]
    public void Trip_seen_from_the_equipment_is_recorded_as_one_outage()
    {
        var (engine, _) = Start(control: false);
        Trip(engine);
        Seconds(engine, 10);
        var outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal((OutageOrigin.Trip, Sample.Switches[Breaker].Id), (outage.Origin, outage.Device));
        Assert.Equal(engine.Snapshot.Faults.Single().Id, outage.FaultId);
        Assert.Equal("trial", engine.Scope);

        var place = engine.Snapshot.Faults.Single().Nodes.Where(Sample.IsBranchNode).Select(Sample.BranchOfNode).First();
        Assert.True(engine.SetFaultPlace(outage.FaultId, place, "ana").Ok);
        Assert.Equal(Sample.Branches[place].Id, engine.Snapshot.Outages.Single().Section);
    }

    [Fact]
    public void Switch_closed_by_hand_at_a_place_of_work_raises_an_alarm()
    {
        var (engine, _) = Start(control: false);
        var element = GridElement.Find(Sample, Section)!;
        var boundary = element.Boundary(Sample);
        foreach (var sw in boundary) engine.Receive([Off(SignalKind.Position, sw)]);
        foreach (var sw in boundary.Where(sw => !Map.Setup.Telemetered[sw])) engine.EnterPosition(sw, false, "ana");
        Assert.True(engine.Secure(boundary, 3, "Nalog 3", "ana").Ok);
        Assert.Null(engine.WorkObstacle(element, 3));

        var remote = boundary.First(sw => Map.Setup.Telemetered[sw]);
        engine.Receive([new(SignalKind.Position, remote, 0, false)]);
        Assert.NotNull(engine.WorkObstacle(element, 3)); // nobody knows any more whether it is open
        engine.Receive([On(SignalKind.Position, remote)]);
        Seconds(engine, 1);
        Assert.NotNull(engine.WorkObstacle(element, 3));
        Assert.Contains(engine.Snapshot.Alarms, a => a is { Active: true, Severity: Severity.Critical } && a.Key.StartsWith("work:") && a.Text.Contains("naloga 3"));
    }

    private static GridEngine Reload(GridEngine engine)
    {
        var batch = engine.PrepareSave();
        var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(batch.State))!;
        return GridEngine.Restore(Map.Model, state, batch.History, batch.Events.Reverse(), live: Map.Setup);
    }

    [Fact]
    public void Nothing_continues_by_itself_after_a_restart()
    {
        var (engine, sent) = Start();
        engine.SetTag(Sw("Z13/Z14"), "Radovi", "ana");
        engine.SetAutoFlisr(true, "ana");
        Trip(engine);
        Seconds(engine, 6);
        Assert.Single(sent);

        engine = Reload(engine);
        var again = new List<PendingCommand>();
        engine.CommandIssued += again.Add;
        Assert.Equal(PlanStatus.Aborted, engine.Snapshot.Plan!.Status);
        Assert.Empty(engine.Snapshot.Live!.Pending);
        Assert.All(Sample.Switches.Where(s => Map.Setup.Telemetered[s.Index]), s => Assert.Equal(PositionQuality.Unknown, engine.Snapshot.Live.Positions[s.Index]));
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("nije potvrđena pre zaustavljanja"));
        Assert.Equal("Radovi", engine.Snapshot.Tags[Sw("Z13/Z14")]);

        // The same trip, still reported by the relay, is not a second fault.
        var now = Sample.NormalState();
        now[Breaker] = false;
        engine.Receive([.. AllGood(now), On(SignalKind.Trip, Breaker)]);
        engine.Tick(default, Evening.AddHours(3));
        Seconds(engine, 60);
        Assert.Single(engine.Snapshot.Faults);
        Assert.Empty(again);
    }

    [Fact]
    public void Time_without_the_system_counts_after_a_restart()
    {
        var (engine, _) = Start();
        engine.Receive([Off(SignalKind.Position, Sw("Z13/Z16"))]);
        var customers = engine.Snapshot.CustomersOut;
        var batch = engine.PrepareSave();
        var s = GridEngine.Restore(Map.Model, batch.State, [], [], live: Map.Setup, wall: Evening.AddHours(2)).Snapshot;
        Assert.Equal(Evening.AddHours(2), s.Time);
        Assert.All(s.Events, e => Assert.Equal(Evening.AddHours(2), e.Time));
        Assert.Equal(customers * 120, s.Reliability.CustomerMinutes, 0.01);
    }

    [Fact]
    public void Trip_just_before_a_restart_is_examined_once_the_position_is_known()
    {
        var (engine, _) = Start();
        Trip(engine);
        engine = Reload(engine);
        engine.Tick(default, Evening.AddMinutes(5));
        Assert.Empty(engine.Snapshot.Faults);
        var now = Sample.NormalState();
        now[Breaker] = false;
        engine.Receive(AllGood(now));
        Seconds(engine, 6);
        Assert.Single(engine.Snapshot.Faults);
    }

    [Fact]
    public void State_of_one_mode_is_never_used_in_another()
    {
        var simulated = new GridEngine(Map.Model, Evening, warmUp: false).PrepareSave().State;
        var trial = Start().Engine.PrepareSave().State;
        Assert.Throws<InvalidOperationException>(() => GridEngine.Restore(Map.Model, simulated, [], [], live: Map.Setup));
        Assert.Throws<InvalidOperationException>(() => GridEngine.Restore(Map.Model, trial, [], []));
        Assert.Throws<InvalidOperationException>(() => GridEngine.Restore(Map.Model, trial, [], [], live: Map.Setup with { Trial = false }));
        Assert.Equal(3, new[] { simulated.Key, trial.Key, (trial with { Trial = false }).Key }.Distinct().Count());
    }

    [Fact]
    public void New_list_of_signals_keeps_positions_and_bans_and_switches_control_off()
    {
        var (engine, _) = Start();
        engine.SetTag(Sw("Z13/Z14"), "Radovi", "ana");
        engine.Receive([Off(SignalKind.Position, Sw("Z13/Z16"))]);
        var config = Map.Config with { Signals = [.. Map.Config.Signals.Where(s => s.Kind != SignalKind.Command || s.Element != "Z13/Z16")] };
        var next = FieldMap.Create(config, Sample, trial: true).Map!;
        engine.Retire();
        var s = engine.ContinueWith(next.Model, "admin", live: next.Setup).Snapshot;
        Assert.False(s.Live!.ControlEnabled);
        Assert.False(s.Closed[Sw("Z13/Z16")]);
        Assert.Equal("Radovi", s.Tags[Sw("Z13/Z14")]);
    }

    [Fact]
    public void Simulation_functions_are_refused_with_equipment()
    {
        var (engine, _) = Start();
        Assert.False(engine.InjectFault(0, "admin").Ok);
        Assert.False(engine.SetClock(true, 600, "admin").Ok);
        Assert.False(engine.SetTapManual(0, true, "admin").Ok);
        Assert.False(engine.MoveTap(0, 1, "admin").Ok);
        var simulation = new GridEngine(Sample, Evening, warmUp: false);
        Assert.False(simulation.SetControl(true, "admin").Ok);
        simulation.Receive([Off(SignalKind.Position, Breaker)]);
        Assert.True(simulation.Snapshot.IsNormalState);
    }

    [Fact]
    public void Manual_switch_waits_for_the_crew_to_report()
    {
        var (engine, sent) = Start();
        var sw = Sw("Z14/Z15");
        Assert.False(Map.Model.Switches[sw].Remote);
        engine.Operate(sw, false, "ana");
        Seconds(engine, 3600);
        Assert.True(engine.Snapshot.Closed[sw]);
        var job = engine.Snapshot.CrewJobs.Single();
        Assert.True(engine.ConfirmCrew(job.Id, "ana").Ok);
        Assert.False(engine.Snapshot.Closed[sw]);
        Assert.Empty(sent);

        Assert.True(engine.EnterPosition(sw, true, "ana").Ok);
        Assert.True(engine.Snapshot.Closed[sw]);
        Assert.False(engine.EnterPosition(Sw("Z13/Z16"), false, "ana").Ok); // the equipment reports this one
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Supply_is_not_interrupted_before_the_crew_is_in_place(bool arrives)
    {
        var (engine, sent) = Start();
        var (crew, remote) = (Sw("Z12/Z11"), Sw("Z17/I17"));
        Assert.True(engine.EnterPosition(crew, false, "ana").Ok);
        engine.Receive([On(SignalKind.Position, remote)]);
        Assert.Equal(0, engine.Snapshot.CustomersOut);

        Assert.True(engine.RequestPlan(PlanKind.ReturnToNormal, "ana").Ok);
        Assert.Equal([remote, crew], engine.Snapshot.Plan!.Steps.Select(s => s.Switch));
        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan.Id, "ana").Ok);
        Seconds(engine, 1);
        Seconds(engine, 1800);
        var job = Assert.Single(engine.Snapshot.CrewJobs);
        Assert.Equal((crew, true), (job.Switch, job.Standby));
        Assert.Empty(sent);
        Assert.Equal(0, engine.Snapshot.CustomersOut);

        if (!arrives)
        {
            Assert.True(engine.CancelCrew(job.Id, "ana").Ok);
            Seconds(engine, 10);
            Assert.Empty(sent);
            Assert.Equal(PlanStatus.Aborted, engine.Snapshot.Plan.Status);
            return;
        }
        Assert.True(engine.ConfirmCrew(job.Id, "ana").Ok);
        Assert.False(engine.Snapshot.Closed[crew]); // being there is not the same as having closed it
        Assert.Equal(remote, Assert.Single(sent).Switch);
        engine.Receive([Off(SignalKind.Position, remote)]);
        Seconds(engine, 1);
        job = Assert.Single(engine.Snapshot.CrewJobs);
        Assert.False(job.Standby);
        Assert.True(engine.ConfirmCrew(job.Id, "ana").Ok);
        Assert.Equal(PlanStatus.Completed, engine.Snapshot.Plan.Status);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(engine.Snapshot.IsNormalState);
    }

    [Fact]
    public void Crew_in_place_does_nothing_when_the_plan_has_stopped()
    {
        var (engine, sent) = Start();
        engine.EnterPosition(Sw("Z12/Z11"), false, "ana");
        engine.Receive([On(SignalKind.Position, Sw("Z17/I17"))]);
        engine.RequestPlan(PlanKind.ReturnToNormal, "ana");
        engine.ApprovePlan(engine.Snapshot.Plan!.Id, "ana");
        Seconds(engine, 1);
        engine.SetControl(false, "ana");
        Assert.True(engine.ConfirmCrew(engine.Snapshot.CrewJobs.Single().Id, "ana").Ok);
        Seconds(engine, 10);
        Assert.Empty(sent);
        Assert.Empty(engine.Snapshot.CrewJobs);
        Assert.False(engine.Snapshot.Closed[Sw("Z12/Z11")]);
    }

    [Fact]
    public void Senseless_measurement_does_not_stop_the_calculation()
    {
        var (engine, _) = Start();
        foreach (var value in new[] { 1e9, -1e9, 0, 250, 1e-9 })
        {
            engine.Receive([new(SignalKind.Power, 0, value, true), new(SignalKind.Current, 1, value, true), new(SignalKind.Voltage, Sample.Substations[0].Bus, value, true)]);
            for (var i = 0; i < 20; i++) Seconds(engine, 1);
            Assert.True(engine.Snapshot.Flow.Converged);
        }
    }
}
