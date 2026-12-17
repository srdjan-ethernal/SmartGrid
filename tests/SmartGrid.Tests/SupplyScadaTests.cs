using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;

namespace SmartGrid.Tests;

/// <summary>The 110 and 35 kV network with equipment: its list of signals and what the engine makes of it, without any connection.</summary>
public class SupplyLiveTests
{
    private static readonly GridModel Model = SupplyGrid.Centar();
    private static readonly SupplyNetwork Net = Model.Supply!;
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);
    private static readonly FieldMap Map = FieldMap.Create(ScadaConfig.Propose(Model), Model, trial: true).Map!;

    private static int Sw(string id) => Model.FindSwitch(id);
    private static bool[] Normal => [.. Model.NormalState(), .. Net.NormalState()];
    private static FieldValue Position(string id, bool closed) => new(SignalKind.Position, Sw(id), closed ? 1 : 0, true);
    private static FieldValue Trip(string id, bool on = true) => new(SignalKind.Trip, Sw(id), on ? 1 : 0, true);
    /// <summary>On the medium-voltage busbar of a substation.</summary>
    private static FieldValue Voltage(int substation, double kv) => new(SignalKind.Voltage, Model.Substations[substation].Bus, kv, true);
    private static void Seconds(GridEngine engine, double seconds) => engine.Tick(TimeSpan.FromSeconds(seconds));
    private static bool Alarm(GridEngine engine, string key) => engine.Snapshot.Alarms.Any(a => a.Key == key && a.Active);

    private static (GridEngine Engine, List<PendingCommand> Sent) Start(FieldMap? map = null, bool control = true, bool voltage = true)
    {
        map ??= Map;
        var engine = new GridEngine(map.Model, Evening, live: map.Setup);
        var sent = new List<PendingCommand>();
        engine.CommandIssued += sent.Add;
        var values = new List<FieldValue>();
        for (var sw = 0; sw < Model.SwitchCount; sw++)
        {
            if (map.Setup.Telemetered[sw]) values.Add(new(SignalKind.Position, sw, Normal[sw] ? 1 : 0, true));
            if (map.Setup.Trip[sw]) values.Add(new(SignalKind.Trip, sw, 0, true));
            if (map.Setup.Indicator[sw]) values.Add(new(SignalKind.Indicator, sw, 0, true));
        }
        if (voltage) values.AddRange(Model.Substations.Select(s => Voltage(s.Index, 10.2)));
        engine.Receive(values);
        if (control) Assert.True(engine.SetControl(true, "admin").Ok);
        return (engine, sent);
    }

    // ---- the list of signals -----------------------------------------------------------------------

    [Fact]
    public void Proposed_list_connects_both_networks_and_leaves_the_addresses_of_the_first_unchanged()
    {
        var without = new GridModel
        {
            Name = Model.Name, NominalKv = Model.NominalKv, Buses = Model.Buses, Branches = Model.Branches, Switches = Model.Switches,
            Substations = Model.Substations, Feeders = Model.Feeders,
        };
        var (before, after) = (ScadaConfig.Propose(without), ScadaConfig.Propose(Model));
        Assert.Subset(after.Signals.ToHashSet(), before.Signals.ToHashSet());
        Assert.Equal(before.Connections, after.Connections.Take(before.Connections.Count));

        var (map, problems) = FieldMap.Create(after, Model, trial: true);
        Assert.Empty(problems);
        foreach (var s in Net.Switches)
        {
            Assert.Equal(s.IsOperable, map!.Setup.Telemetered[Model.SupplySwitchNumber(s.Index)]);
            Assert.Equal(s.IsOperable, map.Model.Supply!.Switches[s.Index].Remote);
        }
        Assert.Contains(after.Signals, s => s is { Kind: SignalKind.Voltage, Element: "V" });
        Assert.Contains(after.Signals, s => s is { Kind: SignalKind.Current, Element: "T110" });
        Assert.Contains(after.Signals, s => s is { Kind: SignalKind.Power, Element: "L3" });
        Assert.Equal(after.Signals.Count, after.Signals.Select(s => (s.Connection, s.Station, s.Address)).Distinct().Count());

        var (back, messages) = ExcelSignals.Import(new MemoryStream(ExcelSignals.Export(after)));
        Assert.Empty(messages);
        Assert.Equal(after.Signals, back!.Signals.Select(s => s with { Row = 0 }));
    }

    [Fact]
    public void List_without_the_supply_network_still_holds_and_says_what_is_missing()
    {
        var all = ScadaConfig.Propose(Model);
        var above = Net.Switches.Select(s => s.Id).Concat(Net.Elements.Select(e => e.Id)).Concat(Net.Buses.Select(b => b.Id)).ToHashSet();
        var (map, problems) = FieldMap.Create(all with { Signals = [.. all.Signals.Where(s => !above.Contains(s.Element))] }, Model, trial: true);
        Assert.Contains("nisu u spisku", Assert.Single(problems).Text);
        Assert.False(problems[0].Error);

        // Positions are kept by the dispatcher, and the crew of the substation operates the switches.
        var (engine, sent) = Start(map);
        Assert.Equal(PositionQuality.Entered, engine.Snapshot.Live!.Positions[Sw("T1")]);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(engine.OperateSupply(Net.Switches.First(s => s.Id == "L3/S").Index, false, "ana").Ok);
        Assert.Empty(sent);
        var job = Assert.Single(engine.Snapshot.CrewJobs);
        Assert.Equal(Sw("L3/S"), job.Switch);
        Assert.False(engine.Operate(Sw("L3/S"), false, "ana").Ok); // already given
        Assert.True(engine.Snapshot.IsClosed(Sw("L3/S")));
        Assert.True(engine.ConfirmCrew(job.Id, "ana").Ok);
        Assert.False(engine.Snapshot.IsClosed(Sw("L3/S")));
        Assert.True(engine.EnterPosition(Sw("L3/S"), true, "ana").Ok);
        Assert.True(engine.Snapshot.IsClosed(Sw("L3/S")));

        var (_, partly) = FieldMap.Create(all with { Signals = [.. all.Signals.Where(s => s.Element != "L3/N" && (s.Element, s.Kind) != ("L3/S", SignalKind.Command))] }, Model, trial: true);
        Assert.Equal(2, partly.Count);
        Assert.Contains(partly, p => p.Text.Contains("bez položaja: L3/N"));
        Assert.Contains(partly, p => p.Text.Contains("bez komande: L3/S"));
    }

    [Fact]
    public void Mistakes_about_the_supply_network_are_explained()
    {
        var model = Model.WithSupply(Net.WithSwitches([.. Net.Switches.Select(s => s.Id == "L1/S" ? s with { Kind = SwitchKind.LoadBreak, Remote = false } : s)]));
        var good = ScadaConfig.Propose(model);
        var connection = good.Connections[0].Name;
        Assert.Contains("nije prekidač", Error(new(connection, 1, 99_001, SignalKind.Trip, "L1/S")));
        Assert.Contains("samo u srednjem naponu", Error(new(connection, 1, 99_002, SignalKind.Indicator, "L2/S")));
        Assert.Contains("označen kao ručni", Error(new(connection, 1, 99_003, SignalKind.Command, "L1/S")));
        Assert.Contains("ne postoji u mreži", Error(new(connection, 1, 99_004, SignalKind.Voltage, "L1")));

        string Error(ScadaSignal signal) => Assert.Single(FieldMap.Create(good with { Signals = [.. good.Signals, signal] }, model, trial: true).Problems, p => p.Error).Text;
    }

    [Fact]
    public void Designation_used_in_both_networks_means_the_medium_voltage_one()
    {
        var shared = Model.Branches[0].Id;
        var net = new SupplyNetwork { Buses = Net.Buses, Switches = Net.Switches, Infeeds = Net.Infeeds, Elements = [.. Net.Elements.Select(e => e.Id == "L3" ? e with { Id = shared } : e)] };
        var model = Model.WithSupply(net);
        var config = new ScadaConfig([new("Veza", "", 2404)], [new("Veza", 1, 1, SignalKind.Current, shared)]);
        var (map, problems) = FieldMap.Create(config, model, trial: true);
        Assert.Contains(problems, p => !p.Error && p.Text.Contains("odnose na srednji napon") && p.Text.Contains(shared));
        var engine = new GridEngine(map!.Model, Evening, live: map.Setup);
        engine.Receive([new(SignalKind.Current, 0, 42, true)]);
        Seconds(engine, 1);
        Assert.Equal(42, engine.Snapshot.CurrentA(0));
    }

    // ---- positions and supply ----------------------------------------------------------------------

    [Fact]
    public void Opened_supply_breaker_begins_an_outage_once_the_voltage_is_gone()
    {
        var (engine, _) = Start();
        engine.Receive([Position("L1/S", false)]);
        var s = engine.Snapshot;
        // The measurement of voltage is a moment behind the position. Nobody is without supply on the word of one signal.
        Assert.Equal([0], s.Supply!.Doubtful);
        Assert.Equal(0, s.CustomersOut);
        Assert.Empty(s.Outages);

        engine.Receive([Voltage(0, 0)]);
        Seconds(engine, 1);
        s = engine.Snapshot;
        Assert.Empty(s.Supply!.Doubtful);
        Assert.False(s.Supply.HasSupply(0));
        Assert.Equal(600, s.CustomersOut);
        Assert.Equal("L1/S", Assert.Single(s.Outages).Device);
        Assert.True(Alarm(engine, "nosupply:0"));

        engine.Receive([Position("L1/S", true), Voltage(0, 10.2)]);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.Empty(engine.Snapshot.Outages);
        Assert.Contains(engine.PrepareSave().Outages, o => o.Device == "L1/S" && o.EndedAt is not null);
    }

    [Fact]
    public void Position_that_contradicts_the_voltage_raises_an_alarm_and_not_an_outage()
    {
        var (engine, _) = Start();
        engine.Receive([Position("T1", false)]);
        Seconds(engine, 5);
        Assert.False(Alarm(engine, "doubt:0"));
        Seconds(engine, 6);
        Assert.True(Alarm(engine, "doubt:0"));
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        // A lost measurement proves nothing new.
        engine.Receive([new(SignalKind.Voltage, Model.Substations[0].Bus, 0, false)]);
        Seconds(engine, 1);
        Assert.Equal(0, engine.Snapshot.CustomersOut);

        engine.Receive([Position("T1", true), Voltage(0, 10.2)]);
        Seconds(engine, 1);
        Assert.False(Alarm(engine, "doubt:0"));
        // The other way round: everything is closed, and there is no voltage.
        engine.Receive([Voltage(0, 0.1)]);
        Seconds(engine, 1);
        Assert.False(Alarm(engine, "doubt:0"));
        Seconds(engine, 10);
        Assert.True(Alarm(engine, "doubt:0"));
    }

    [Fact]
    public void Busbar_fed_through_the_coupler_is_not_a_contradiction()
    {
        var (engine, _) = Start();
        engine.Receive([Position("T1", false), Position("A/B", true)]);
        Seconds(engine, 1);
        var s = engine.Snapshot;
        Assert.Empty(s.Supply!.Doubtful);
        Assert.False(s.Supply.HasSupply(0));
        Assert.Equal(0, s.CustomersOut);
        Assert.Equal(1, s.Topology.NodeSubstation[Model.BusById("A2").Index]);
        Assert.Contains("paralelno", engine.Operate(Sw("T1"), true, "ana").Message);
    }

    [Fact]
    public void Measured_values_replace_the_calculated_ones_and_raise_their_alarms()
    {
        var (engine, _) = Start();
        var line = Net.ElementById("L2").Index;
        var bus = Net.Buses.First(b => b.Id == "C2").Index;
        Assert.False(engine.Snapshot.Supply!.CurrentMeasured[line]);
        engine.Receive([new(SignalKind.Current, Model.SupplyCurrentNumber(line), 420, true), new(SignalKind.Power, Model.SupplyPowerNumber(line), 24_000, true),
            new(SignalKind.Voltage, Model.SupplyBusNumber(bus), 30.8, true)]);
        Seconds(engine, 1);
        var view = engine.Snapshot.Supply!;
        Assert.Equal((420, 105, 24_000, 30.8), (view.CurrentA[line], view.LoadingPercent[line], view.FlowKw[line], view.VoltageKv[bus]));
        Assert.True(view.CurrentMeasured[line] && view.FlowMeasured[line] && view.VoltageMeasured[bus]);
        Assert.True(Alarm(engine, "supply:L2"));
        Assert.True(Alarm(engine, "supplyvolt:C2"));
    }

    // ---- commands ----------------------------------------------------------------------------------

    [Fact]
    public void Command_is_sent_and_done_only_when_the_position_is_reported()
    {
        var (engine, sent) = Start(control: false);
        Assert.False(engine.Operate(Sw("L3/S"), false, "ana").Ok);
        Assert.True(engine.SetControl(true, "ana").Ok);
        Assert.True(engine.Operate(Sw("L3/S"), false, "ana").Ok);
        Assert.Equal((Sw("L3/S"), false), (sent.Single().Switch, sent.Single().Close));
        Assert.True(engine.Snapshot.IsClosed(Sw("L3/S")));
        engine.Receive([Position("L3/S", false)]);
        Assert.Empty(engine.Snapshot.Live!.Pending);
        Assert.False(engine.Snapshot.IsClosed(Sw("L3/S")));
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("L3/S") && e.Text.Contains("položaj potvrđen"));

        Assert.True(engine.Operate(Sw("L3/S"), true, "ana").Ok);
        Seconds(engine, Map.Setup.CommandTimeout.TotalSeconds + 1);
        Assert.Contains("L3/S", engine.Snapshot.Alarms.Single(a => a.Key == "command:L3/S").Text);
        Assert.True(engine.Snapshot.Live!.Failures.ContainsKey(Sw("L3/S")));

        engine.Receive([new(SignalKind.Position, Sw("L4/N"), 1, false)]);
        Assert.Equal(PositionQuality.Unknown, engine.Snapshot.Live!.Positions[Sw("L4/N")]);
        Assert.Contains("nije pouzdan", engine.Operate(Sw("L4/N"), false, "ana").Message);
    }

    [Fact]
    public void Command_that_takes_supply_away_waits_alone()
    {
        var (engine, sent) = Start();
        // Without effect on the substations, the medium-voltage network goes on.
        Assert.True(engine.Operate(Sw("L3/S"), false, "ana").Ok);
        Assert.Contains("L3/S", engine.Operate(Sw("L4/N"), false, "ana").Message);
        Assert.True(engine.Operate(Sw("D/D1"), false, "ana").Ok);
        Assert.Contains("Čeka se", engine.Operate(Sw("T1"), false, "ana").Message);
        engine.Receive([Position("L3/S", false), Position("D/D1", false)]);

        Assert.True(engine.Operate(Sw("T1"), false, "ana").Ok);
        Assert.Contains("T1", engine.Operate(Sw("A/A1"), false, "ana").Message);
        Assert.Contains("T1", engine.Operate(Sw("D/D1"), true, "ana").Message);
        Assert.Equal(3, sent.Count);
    }

    [Fact]
    public void Trip_is_recorded_and_the_next_closing_carries_a_warning()
    {
        var (engine, _) = Start();
        engine.Receive([Trip("L1/S"), Position("L1/S", false), Voltage(0, 0)]);
        Seconds(engine, 1);
        Assert.Equal([Net.Switches.First(s => s.Id == "L1/S").Index], engine.Snapshot.Supply!.Trips);
        Assert.True(Alarm(engine, "supplytrip:L1/S"));
        Assert.Equal(("L1/S", OutageOrigin.Trip), (engine.Snapshot.Outages.Single().Device, engine.Snapshot.Outages.Single().Origin));
        Assert.Equal(GridEngine.SupplyTripWarning, engine.Preview(Sw("L1/S"), true).Warning);

        engine.Receive([Position("L1/C1", false)]);
        Assert.Equal(GridEngine.SupplyTripWarning, engine.Preview(Sw("L1/C1"), true).Warning);
        Assert.Null(engine.Preview(Sw("L3/S"), false).Warning);

        engine.Receive([Trip("L1/S", false), Position("L1/S", true)]);
        Seconds(engine, 1);
        Assert.Empty(engine.Snapshot.Supply!.Trips);
        Assert.False(Alarm(engine, "supplytrip:L1/S"));
    }

    [Fact]
    public void Breaker_opened_by_a_command_has_not_tripped()
    {
        var (engine, _) = Start();
        Assert.True(engine.Operate(Sw("L1/S"), false, "ana").Ok);
        engine.Receive([Position("L1/S", false), Voltage(0, 0)]);
        Seconds(engine, 60);
        Assert.Empty(engine.Snapshot.Supply!.Trips);
        Assert.Equal(OutageOrigin.Switching, Assert.Single(engine.Snapshot.Outages).Origin);
    }

    [Fact]
    public void Ban_holds_for_everybody_and_outlives_a_restart_and_a_new_network()
    {
        var (engine, sent) = Start();
        Assert.True(engine.SetTag(Sw("L3/S"), "Radovi na vodu L3", "ana").Ok);
        Assert.Contains("Radovi na vodu L3", engine.Operate(Sw("L3/S"), false, "ana").Message);
        Assert.Empty(sent);

        var state = engine.PrepareSave().State;
        var restored = GridEngine.Restore(Map.Model, state, [], [], live: Map.Setup);
        Assert.Equal("Radovi na vodu L3", restored.Snapshot.Tag(Sw("L3/S")));

        var change = NetworkChange.Plan(Map.Model, state, Map.Model.WithSupply(Map.Model.Supply!.WithSwitches([.. Net.Switches.Select(s => s.Id == "L3/S" ? s with { Id = "L3/X" } : s)])));
        Assert.Contains(change.Blockers, b => b.Contains("L3/S"));

        Assert.True(restored.SetTag(Sw("L3/S"), null, "ana").Ok);
        Assert.Null(restored.Snapshot.Tag(Sw("L3/S")));
    }

    [Fact]
    public void State_saved_before_the_supply_network_was_connected_is_taken_over()
    {
        var (engine, _) = Start();
        engine.Receive([Position("L3/S", false)]);
        var state = engine.PrepareSave().State;
        var old = state with { TripHandled = state.TripHandled![..Model.Switches.Count], SupplyTags = null };
        var restored = GridEngine.Restore(Map.Model, old, [], [], live: Map.Setup);
        Assert.False(restored.Snapshot.IsClosed(Sw("L3/S")));
        Assert.Equal(PositionQuality.Unknown, restored.Snapshot.Live!.Positions[Sw("L3/S")]);
        Assert.Null(restored.Snapshot.Tag(Sw("L3/S")));
    }

    [Fact]
    public void Switch_that_is_not_commissioned_is_operated_by_the_staff_until_it_has_been_tested()
    {
        var setup = Map.Setup with { Gated = true };
        var engine = new GridEngine(Map.Model, Evening, live: setup);
        var sent = new List<PendingCommand>();
        engine.CommandIssued += sent.Add;
        engine.Receive([.. Enumerable.Range(0, Model.SwitchCount).Where(sw => setup.Telemetered[sw]).Select(sw => new FieldValue(SignalKind.Position, sw, Normal[sw] ? 1 : 0, true))]);
        engine.SetRollout(new Rollout(null, new bool[Model.SwitchCount], "nije primljena"));
        Assert.True(engine.SetControl(true, "ana").Ok);
        Assert.True(engine.Operate(Sw("L4/N"), false, "ana").Ok);
        Assert.Empty(sent);
        Assert.Equal(Sw("L4/N"), Assert.Single(engine.Snapshot.CrewJobs).Switch);

        Assert.True(engine.TestCommand(Sw("L3/S"), false, "ana", "Posada").Ok);
        Assert.Equal(Sw("L3/S"), Assert.Single(sent).Switch);
        engine.Receive([Position("L3/S", false)]);
        Assert.Equal(CommissioningOutcome.Confirmed, engine.Snapshot.Live!.Tests[Sw("L3/S")].Outcome);
    }

    [Fact]
    public void Commissioning_and_the_change_of_shift_include_the_supply_network()
    {
        var wiring = Map.Wiring(Sw("L3/S"));
        List<CommissioningRow> rows = [new() { Id = 1, Switch = "L3/S", Passed = true, Wiring = wiring }, new() { Id = 2, Switch = "L3/S", Close = true, Passed = true, Wiring = wiring }];
        var list = RolloutRules.Switches(Map, rows);
        Assert.Equal(Enumerable.Range(0, Model.SwitchCount).Count(Map.Model.IsRemote), list.Count);
        var line = list.Single(s => s.Switch == Sw("L3/S"));
        Assert.Equal(("L3/S", "TS 110/35 Grad", true), (line.Id, line.Station, line.Commissioned));
        Assert.Single(list, s => s.Commissioned);

        var (engine, _) = Start();
        engine.SetTag(Sw("L4/N"), "Radovi", "ana");
        engine.Receive([Position("L3/S", false)]);
        var lines = HandoverSection.Describe(Map.Model, engine.Snapshot, []).SelectMany(s => s.Lines).ToList();
        Assert.Contains("L4/N: Radovi", lines);
        Assert.Contains("L3/S isključen", lines);
    }

    [Fact]
    public void Comparison_with_the_existing_system_covers_the_supply_network()
    {
        var (engine, _) = Start();
        engine.Receive([Position("T1", false)]);
        var s = engine.Snapshot;
        var theirs = Enumerable.Range(0, Model.SwitchCount).Where(Model.IsOperable).Select(sw => new ExternalPosition(Model.SwitchId(sw), Normal[sw])).ToList();
        var result = ShadowCheck.Compare(Model, s.AllClosed, s.Live!.Positions, theirs);
        Assert.Equal(Sw("T1"), Assert.Single(result.Mismatches).Switch);
        Assert.Equal((0, theirs.Count), (result.Missing, result.Compared));

        Assert.Contains(ShadowCheck.Measurements(Model, s.Topology, s.Live, s.Supply), c => c.Text.Contains("nema napajanje"));
        engine.Receive([Position("T1", true), Position("L3/S", false), Position("L3/N", false),
            new(SignalKind.Current, Model.SupplyCurrentNumber(Net.ElementById("L3").Index), 80, true), new(SignalKind.Voltage, Model.SupplyBusNumber(Net.Buses.First(b => b.Id == "C1").Index), 0.1, true)]);
        s = engine.Snapshot;
        Assert.Equal(["U:C1", "I:L3"], ShadowCheck.Measurements(Model, s.Topology, s.Live!, s.Supply).Select(c => c.Key));
    }
}

/// <summary>The same with simulated equipment, over real TCP connections.</summary>
[Collection(RealTime.Name)]
public class SupplyScadaTests
{
    private static readonly GridModel Model = SupplyGrid.Centar();

    [Fact]
    public async Task Fault_on_a_line_trips_both_ends_and_supply_returns_by_command()
    {
        var map = FieldMap.Create(ScadaConfig.Propose(Model) with { ReclosingSeconds = 0, CommandTimeoutSeconds = 5 }, Model, trial: true).Map!;
        var engine = new GridEngine(map.Model, DateTime.Now, live: map.Setup);
        var field = new FieldSimulator(map, engine.Snapshot.AllClosed) { MoveTime = TimeSpan.FromMilliseconds(100) };
        await using var session = new ScadaSession(engine, map, field);
        using var stop = new CancellationTokenSource();
        var clock = Task.Run(async () => { while (!stop.IsCancellationRequested) { engine.Tick(TimeSpan.Zero, DateTime.Now); await Task.Delay(100); } });
        try
        {
            var net = Model.Supply!;
            await Until(s => s.Live!.Links.All(l => l.Connected) && s.Live.Positions.Index().All(p => p.Item != PositionQuality.Unknown), "all positions");
            var s = await Until(s => s.Supply!.CurrentMeasured.All(m => m) && s.Supply.VoltageMeasured.All(m => m) && s.Supply.FlowMeasured.All(m => m), "all measurements");
            // Both sides calculate the same network, so the measured and the calculated values have to meet.
            foreach (var b in net.Buses) Assert.Equal(s.Supply!.Flow.VoltagePu[b.Index] * b.Kv, s.Supply.VoltageKv[b.Index], 0.02 * b.Kv);
            Assert.Empty(session.Problems);
            Assert.Empty(ShadowCheck.Measurements(Model, s.Topology, s.Live!, s.Supply));
            Assert.True(engine.SetControl(true, "admin").Ok);

            Assert.True(field.InjectSupplyFault(net.ElementById("L1").Index));
            s = await Until(s => s.CustomersOut == 600 && s.Supply!.Trips.Count > 0, "outage");
            var first = Assert.Single(s.Outages);
            Assert.Equal(OutageOrigin.Trip, first.Origin);
            Assert.StartsWith("L1/", first.Device);
            Assert.False(field.InjectSupplyFault(net.ElementById("L1").Index)); // no longer live

            // Closing onto the fault trips it again.
            Assert.True(engine.Operate(Model.FindSwitch("L1/S"), true, "ana").Ok);
            await Until(s => s.Live!.Pending.Count == 0, "command finished");
            await Until(s => !s.IsClosed(Model.FindSwitch("L1/S")) && s.CustomersOut == 600, "tripped again");

            field.RepairFaults();
            foreach (var id in new[] { "L1/S", "L1/C1" })
            {
                var sw = Model.FindSwitch(id);
                if (engine.Snapshot.IsClosed(sw)) continue;
                Assert.True(engine.Operate(sw, true, "ana") is var r && r.Ok, r.Message);
                await Until(s => s.IsClosed(sw) && s.Live!.Pending.Count == 0, id);
            }
            s = await Until(s => s.CustomersOut == 0 && s.Supply!.Trips.Count == 0, "supply is back");
            Assert.All(s.Outages, o => Assert.NotNull(o.EndedAt));
        }
        finally
        {
            await stop.CancelAsync();
            await clock;
        }

        async Task<GridSnapshot> Until(Func<GridSnapshot, bool> condition, string what)
        {
            for (var end = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < end; await Task.Delay(30))
                if (engine.Snapshot is var s && condition(s)) return s;
            Assert.Fail($"Not reached: {what}. {string.Join(" | ", engine.Snapshot.Events.Take(12).Select(e => e.Text))}");
            return null!;
        }
    }
}

/// <summary>The automatic one-line diagram of the 110 and 35 kV network.</summary>
public class SupplyLayoutTests
{
    public static TheoryData<string> Networks() => ["sample", "centar", "large"];

    [Theory]
    [MemberData(nameof(Networks))]
    public void Diagram_is_readable(string name)
    {
        var net = (name switch
        {
            "sample" => SampleGrid.CreateWithSupply(),
            "centar" => SupplyGrid.Centar(),
            _ => NetworkBuilder.Build(LargeGrid.WithSupply(LargeGrid.File()), []).Model!,
        }).Supply!;
        var d = net.Layout;

        var all = d.Elements.SelectMany(e => e).Concat(d.Switches.Where((_, i) => net.Switches[i].IsOperable)).Concat(d.Infeeds);
        Assert.All(all, p => Assert.True(d.Bounds.Contains(p), $"{p}"));

        // Higher voltages are above the lower ones, and busbars of one row do not touch.
        foreach (var a in net.Buses)
            foreach (var b in net.Buses.Where(b => b.Index != a.Index))
            {
                if (a.Kv > b.Kv) Assert.True(d.Buses[a.Index].Y < d.Buses[b.Index].Y);
                if (a.Kv == b.Kv) Assert.True(d.Buses[a.Index].X + d.Buses[a.Index].Width + 30 < d.Buses[b.Index].X || d.Buses[b.Index].X + d.Buses[b.Index].Width + 30 < d.Buses[a.Index].X);
            }
        // Every end is on its own busbar.
        foreach (var e in net.Elements)
        {
            On(d.Elements[e.Index][0], e.From);
            if (e.Kind != SupplyKind.Substation) On(d.Elements[e.Index][^1], e.To);
        }
        // Switches can be clicked one by one, and no two elements lie on each other.
        var places = net.Switches.Where(s => s.IsOperable).Select(s => d.Switches[s.Index]).ToList();
        for (var i = 0; i < places.Count; i++)
            for (var j = 0; j < i; j++) Assert.True(Math.Max(Math.Abs(places[i].X - places[j].X), Math.Abs(places[i].Y - places[j].Y)) >= 22);
        var pieces = net.Elements.SelectMany(e => d.Elements[e.Index].Zip(d.Elements[e.Index].Skip(1)).Select(p => (e.Id, A: p.First, B: p.Second))).ToList();
        foreach (var p in pieces)
            foreach (var q in pieces.Where(q => string.CompareOrdinal(q.Id, p.Id) > 0))
                Assert.False(Overlap(p.A.X, p.B.X, q.A.X, q.B.X, p.A.Y, p.B.Y, q.A.Y, q.B.Y) || Overlap(p.A.Y, p.B.Y, q.A.Y, q.B.Y, p.A.X, p.B.X, q.A.X, q.B.X), $"{p} {q}");

        void On(DiagramPoint p, int bus)
        {
            Assert.Equal(d.Buses[bus].Y, p.Y, 6);
            Assert.InRange(p.X, d.Buses[bus].X - 0.01, d.Buses[bus].X + d.Buses[bus].Width + 0.01);
        }

        // Both lie along the first axis, at the same place of the second, and share a part longer than a point.
        static bool Overlap(double a1, double a2, double b1, double b2, double c1, double c2, double d1, double d2) =>
            Math.Abs(c1 - c2) < 0.01 && Math.Abs(d1 - d2) < 0.01 && Math.Abs(c1 - d1) < 3
            && Math.Min(Math.Max(a1, a2), Math.Max(b1, b2)) - Math.Max(Math.Min(a1, a2), Math.Min(b1, b2)) > 1;
    }
}
