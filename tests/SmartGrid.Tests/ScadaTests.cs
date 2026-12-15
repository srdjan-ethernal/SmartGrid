using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>The engine, the protocol and the simulated equipment together, over real TCP connections.</summary>
[Collection(RealTime.Name)]
public class ScadaTests
{
    private static readonly GridModel Sample = SampleGrid.Create();

    private static ScadaConfig Config(int reclosing = 0, int timeout = 5) =>
        ScadaConfig.Propose(Sample) with { ReclosingSeconds = reclosing, CommandTimeoutSeconds = timeout };

    private sealed class Plant : IAsyncDisposable
    {
        public required GridEngine Engine;
        public required FieldMap Map;
        public required ScadaSession Session;
        public FieldSimulator Field => Session.Simulator!;
        private readonly CancellationTokenSource _stop = new();
        private Task _clock = Task.CompletedTask;

        public static async Task<Plant> StartAsync(ScadaConfig? config = null, bool[]? positions = null, bool control = true)
        {
            var (map, problems) = FieldMap.Create(config ?? Config(), Sample, trial: true);
            Assert.DoesNotContain(problems, p => p.Error);
            var engine = new GridEngine(map!.Model, DateTime.Now, live: map.Setup);
            var field = new FieldSimulator(map, positions ?? Sample.NormalState()) { MoveTime = TimeSpan.FromMilliseconds(100) };
            var plant = new Plant { Engine = engine, Map = map, Session = new ScadaSession(engine, map, field) };
            plant._clock = Task.Run(async () =>
            {
                while (!plant._stop.IsCancellationRequested) { engine.Tick(TimeSpan.Zero, DateTime.Now); await Task.Delay(100); }
            });
            await plant.UntilAsync(s => s.Live!.Links.All(l => l.Connected) && s.Live.Positions.All(p => p != PositionQuality.Unknown), "all positions");
            if (control) Assert.True(engine.SetControl(true, "admin").Ok);
            return plant;
        }

        public async Task<GridSnapshot> UntilAsync(Func<GridSnapshot, bool> condition, string what, int seconds = 15)
        {
            for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(30))
                if (Engine.Snapshot is var s && condition(s)) return s;
            Assert.Fail($"Not reached: {what}. {string.Join(" | ", Engine.Snapshot.Events.Take(12).Select(e => e.Text))}");
            return null!;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _clock;
            await Session.DisposeAsync();
        }
    }

    private static int Sw(string id) => Sample.SwitchById(id).Index;

    [Theory, InlineData(true), InlineData(false)]
    public async Task Command_is_sent_only_after_it_has_been_written_down(bool written)
    {
        var map = FieldMap.Create(Config(), Sample, trial: true).Map!;
        var engine = new GridEngine(map.Model, DateTime.Now, live: map.Setup);
        var field = new FieldSimulator(map, Sample.NormalState());
        var asked = new TaskCompletionSource<PendingCommand>();
        var answer = new TaskCompletionSource();
        await using var session = new ScadaSession(engine, map, field, record: (command, _) => { asked.SetResult(command); return answer.Task; });
        async Task Until(Func<GridSnapshot, bool> condition)
        {
            for (var i = 0; !condition(engine.Snapshot); i++, await Task.Delay(30)) Assert.True(i < 400);
        }
        await Until(s => s.Live!.Links.All(l => l.Connected) && s.Live.Positions.All(p => p != PositionQuality.Unknown));
        engine.SetControl(true, "ana");
        Assert.True(engine.Operate(Sw("Z13/Z16"), false, "ana").Ok);
        Assert.Equal(Sw("Z13/Z16"), (await asked.Task.WaitAsync(TimeSpan.FromSeconds(5))).Switch);
        await Task.Delay(300);
        Assert.Empty(field.Log);
        Assert.Single(engine.Snapshot.Live!.Pending);

        if (written)
        {
            answer.SetResult();
            await Until(s => !s.Closed[Sw("Z13/Z16")]);
            Assert.NotEmpty(field.Log);
            return;
        }
        answer.SetException(new IOException("disk full"));
        await Until(s => s.Live!.Pending.Count == 0);
        await Task.Delay(300);
        Assert.Empty(field.Log);
        Assert.Contains("baz", engine.Snapshot.Live!.Failures[Sw("Z13/Z16")]);
        Assert.True(engine.Snapshot.Closed[Sw("Z13/Z16")]);
    }

    [Fact]
    public async Task Positions_come_from_the_equipment_and_measurements_correct_the_calculation()
    {
        var real = Sample.NormalState();
        real[Sw("Z13/Z16")] = false;
        await using var plant = await Plant.StartAsync(positions: real);
        var s = await plant.UntilAsync(s => s.Live!.FeederKw.All(k => k is not null) && Sample.Feeders.All(f =>
            Math.Abs(s.Flow.FeederKw[f.Index] - s.Live.FeederKw[f.Index]!.Value) < 15), "calculation agrees with measurements");
        Assert.False(s.Closed[Sw("Z13/Z16")]);
        Assert.True(s.CustomersOut > 0);
        foreach (var sub in Sample.Substations)
            Assert.Equal(s.Live!.BusKv[sub.Bus]!.Value, s.Flow.VoltagePu[sub.Bus] * Sample.NominalKv, 0.15);
        Assert.Empty(plant.Session.Problems);
        Assert.All(plant.Session.Signals(), x => Assert.True(x.Good));
    }

    [Fact]
    public async Task Command_is_done_only_when_the_equipment_reports_the_position()
    {
        await using var plant = await Plant.StartAsync();
        plant.Field.MoveTime = TimeSpan.FromSeconds(1);
        var sw = Sw("Z13/Z16");
        Assert.True(plant.Engine.Operate(sw, false, "ana").Ok);
        Assert.True(plant.Engine.Snapshot.Closed[sw]);
        Assert.Single(plant.Engine.Snapshot.Live!.Pending);
        Assert.False(plant.Engine.Operate(Sw("Z13/Z14"), false, "ana").Ok); // one at a time
        var s = await plant.UntilAsync(s => !s.Closed[sw], "opened");
        Assert.Empty(s.Live!.Pending);
        Assert.False(plant.Field.IsClosed(sw));
        Assert.Contains(s.Events, e => e.Text.Contains("položaj potvrđen"));
    }

    [Fact]
    public async Task Nothing_is_sent_while_control_is_off()
    {
        await using var plant = await Plant.StartAsync(control: false);
        Assert.False(plant.Engine.Operate(Sw("Z13/Z16"), false, "ana").Ok);
        Assert.False(plant.Engine.SetAutoFlisr(true, "ana").Ok);
        Assert.Empty(plant.Field.Log);
    }

    [Fact]
    public async Task Refused_command_changes_nothing()
    {
        await using var plant = await Plant.StartAsync();
        plant.Field.RefuseCommands = true;
        plant.Engine.Operate(Sw("Z13/Z16"), false, "ana");
        var s = await plant.UntilAsync(s => s.Live!.Pending.Count == 0, "refusal");
        Assert.True(s.Closed[Sw("Z13/Z16")]);
        Assert.Contains(s.Events, e => e.Text.Contains("nije izvršena") && e.Severity == Severity.Critical);
    }

    [Fact]
    public async Task Jammed_switch_raises_an_alarm_that_lasts_until_it_reports()
    {
        await using var plant = await Plant.StartAsync();
        var sw = Sw("Z13/Z16");
        plant.Field.Jam(sw, true);
        plant.Engine.Operate(sw, false, "ana");
        var s = await plant.UntilAsync(s => s.Live!.Pending.Count == 0, "timeout");
        Assert.True(s.Closed[sw]);
        Assert.Contains(s.Events, e => e.Text.Contains("nije potvrđen posle komande"));
        Assert.Single(plant.Field.Log); // not repeated
    }

    [Fact]
    public async Task Lost_link_makes_positions_unreliable_and_stops_commands_until_it_returns()
    {
        await using var plant = await Plant.StartAsync();
        plant.Field.Cut(0, true);
        var s = await plant.UntilAsync(s => s.Live!.Positions.Contains(PositionQuality.Unknown), "lost link");
        var sw = Sample.Switches.First(x => x.Remote && s.Live!.Positions[x.Index] == PositionQuality.Unknown && s.Closed[x.Index]);
        Assert.Contains("nije pouzdan", plant.Engine.Operate(sw.Index, false, "ana").Message);
        Assert.True(s.Closed[sw.Index]); // the last known position is still shown
        await plant.UntilAsync(s => s.Alarms.Any(a => a.Text.StartsWith("Nema veze")), "alarm");

        // Something happens in the field while nobody is watching.
        plant.Field.MoveLocally(sw.Index, false);
        plant.Field.Cut(0, false);
        s = await plant.UntilAsync(s => s.Live!.Positions.All(p => p != PositionQuality.Unknown), "link restored");
        Assert.False(s.Closed[sw.Index]);
        Assert.Contains(s.Events, e => e.Text.StartsWith($"{sw.Id} isključen bez komande iz sistema"));
    }

    [Theory]
    [InlineData("Z12-Z13")]
    [InlineData("Z14-Z15")]
    [InlineData("Z23-Z24")]
    public async Task Fault_is_found_isolated_and_the_network_returns_to_normal(string section)
    {
        await using var plant = await Plant.StartAsync();
        Assert.True(plant.Engine.SetAutoFlisr(true, "ana").Ok);
        var branch = Sample.BranchById(section).Index;
        Assert.True(plant.Field.InjectFault(branch));
        var s = await plant.UntilAsync(s => s.Plan?.Status is PlanStatus.Completed or PlanStatus.Aborted or PlanStatus.Proposed, "automatic restoration", 40);
        Assert.True(s.Plan!.Status == PlanStatus.Completed, $"{s.Plan.Status}: {string.Join(" | ", s.Events.Take(12).Select(e => e.Text))}");
        Assert.Contains(Sample.BranchNode(branch), s.Faults.Single().Nodes);
        Assert.Equal(-1, s.Faults.Single().Branch); // nobody has told the system the place
        Assert.True(s.CustomersOut < s.Plan.CustomersOutBefore);
        // The fault was never energised again: the equipment would have tripped once more.
        Assert.Single(s.Events, e => e.Text.StartsWith("Ispad prekidača"));
        for (var i = 0; i < Sample.Switches.Count; i++) if (plant.Map.Setup.Telemetered[i]) Assert.Equal(plant.Field.IsClosed(i), s.Closed[i]);

        var fault = s.Faults.Single().Id;
        Assert.False(plant.Engine.SetFaultPlace(fault, Sample.Branches.First(b => !s.Faults[0].Nodes.Contains(Sample.BranchNode(b.Index))).Index, "ana").Ok);
        Assert.True(plant.Engine.SetFaultPlace(fault, branch, "ana").Ok);
        if (plant.Engine.Snapshot.Plan is { Status: PlanStatus.Proposed } manual) await RunAsync(plant, manual.Id);
        plant.Field.RepairFaults();
        Assert.True(plant.Engine.CloseFault(fault, "ana").Ok);
        await RunAsync(plant, plant.Engine.Snapshot.Plan!.Id);
        s = await plant.UntilAsync(s => s.IsNormalState, "normal state");
        Assert.Equal(0, s.CustomersOut);
        Assert.Empty(s.Faults);
    }

    /// <summary>Approves a plan and confirms the work of the crews.</summary>
    private static async Task RunAsync(Plant plant, int id)
    {
        Assert.True(plant.Engine.ApprovePlan(id, "ana") is { Ok: true } r, plant.Engine.Snapshot.Events[0].Text);
        for (var end = DateTime.UtcNow.AddSeconds(40); DateTime.UtcNow < end; await Task.Delay(50))
        {
            var s = plant.Engine.Snapshot;
            if (s.Plan!.Id != id || s.Plan.Status != PlanStatus.Executing) return;
            foreach (var job in s.CrewJobs)
            {
                plant.Engine.ConfirmCrew(job.Id, "ana");
            }
        }
        Assert.Fail("The plan did not finish.");
    }

    [Fact]
    public async Task Crew_moves_a_switch_that_reports_its_position_but_has_no_command()
    {
        var config = Config();
        config = config with { Signals = [.. config.Signals.Where(s => s.Kind != SignalKind.Command || s.Element != "Z13/Z16")] };
        await using var plant = await Plant.StartAsync(config);
        Assert.True(plant.Engine.Operate(Sw("Z13/Z16"), false, "ana").Ok);
        var s = await plant.UntilAsync(s => !s.Closed[Sw("Z13/Z16")], "position reported");
        Assert.Empty(s.CrewJobs);
        Assert.Empty(plant.Field.Log);
    }

    [Fact]
    public async Task Successful_reclosing_is_not_a_fault()
    {
        await using var plant = await Plant.StartAsync(Config(reclosing: 2));
        var breaker = Sample.Feeders[0].HeadSwitch;
        plant.Field.InjectFault(Sample.BranchById("Z12-Z13").Index);
        await plant.UntilAsync(s => !s.Closed[breaker], "trip");
        plant.Field.RepairFaults();
        plant.Field.MoveLocally(breaker, true);
        await Task.Delay(2500);
        var s = plant.Engine.Snapshot;
        Assert.Empty(s.Faults);
        Assert.Equal(0, s.CustomersOut);
        Assert.Contains(s.Events, e => e.Text.StartsWith("Ispad prekidača"));
    }

    [Fact]
    public async Task Unknown_and_wrong_signals_are_listed_for_commissioning()
    {
        // The device sends everything, but two rows of the list are wrong.
        var full = Config();
        var (map, _) = FieldMap.Create(full, Sample, trial: true);
        var missing = full.Signals.First(s => s.Kind == SignalKind.Indicator);
        var power = full.Signals.First(s => s.Kind == SignalKind.Power);
        var wrong = full with
        {
            Signals = [.. full.Signals.Where(s => s != missing && s != power),
                missing with { Address = power.Address, Connection = power.Connection }],
        };
        var (listed, problems) = FieldMap.Create(wrong, Sample, trial: true);
        Assert.DoesNotContain(problems, p => p.Error);
        var engine = new GridEngine(listed!.Model, DateTime.Now, live: listed.Setup);
        await using var session = new ScadaSession(engine, listed, new FieldSimulator(map!, Sample.NormalState()));
        for (var i = 0; i < 200 && session.Problems.Count < 2; i++) await Task.Delay(50);
        Assert.Contains(session.Problems, p => p.Text.Contains($"signal {missing.Address}, koga nema"));
        Assert.Contains(session.Problems, p => p.Text.Contains($"Signal {power.Address}") && p.Text.Contains("merenje"));
    }

    [Fact]
    public async Task Inverted_signals_and_factors_work_in_both_directions()
    {
        var config = Config();
        config = config with { Signals = [.. config.Signals.Select(s => s.Kind is SignalKind.Current or SignalKind.Power ? s with { Factor = 0.1 } : s with { Inverted = s.Kind != SignalKind.Voltage, Double = false, Select = false })] };
        await using var plant = await Plant.StartAsync(config);
        Assert.Equal(Sample.NormalState(), plant.Engine.Snapshot.Closed);
        plant.Engine.Operate(Sw("Z13/Z16"), false, "ana");
        await plant.UntilAsync(s => !s.Closed[Sw("Z13/Z16")], "opened");
        Assert.Equal(["Z13/Z16 isključi"], plant.Field.Log);
    }

    // ---- list of signals ---------------------------------------------------------------------

    [Fact]
    public void List_survives_excel_and_keeps_every_field()
    {
        var config = Config(30, 45);
        config = config with
        {
            Connections = [.. config.Connections.Select((c, i) => c with { Host = $"10.0.0.{i + 1}" })],
            Signals = [.. config.Signals.Select((s, i) => s.Kind switch
            {
                SignalKind.Command => s with { Double = i % 2 == 0, Select = i % 3 == 0, Inverted = i % 5 == 0 },
                SignalKind.Current or SignalKind.Power or SignalKind.Voltage => s with { Factor = 0.25 },
                _ => s with { Inverted = i % 2 == 0 },
            })],
        };
        var (back, messages) = ExcelSignals.Import(new MemoryStream(ExcelSignals.Export(config)));
        Assert.Empty(messages);
        Assert.Equal(config.Connections, back!.Connections.Select(c => c with { Row = 0 }));
        Assert.Equal(config.Signals, back.Signals.Select(s => s with { Row = 0 }));
        Assert.Equal((30, 45), (back.ReclosingSeconds, back.CommandTimeoutSeconds));
        Assert.DoesNotContain(FieldMap.Create(back, Sample, trial: false).Problems, p => p.Error);
    }

    [Fact]
    public void File_that_is_not_a_list_is_refused()
    {
        Assert.Null(ExcelSignals.Import(new MemoryStream([1, 2, 3])).Config);
        var (config, messages) = ExcelSignals.Import(new MemoryStream(ExcelNetwork.Export(Sample)));
        Assert.Null(config);
        Assert.Contains(messages, m => m.Text.Contains("Signali"));
    }

    public static TheoryData<string, Func<ScadaConfig, ScadaConfig>> Mistakes() => new()
    {
        { "nema ispravnu adresu", c => c with { Connections = [c.Connections[0] with { Host = "" }, .. c.Connections.Skip(1)] } },
        { "Port", c => c with { Connections = [c.Connections[0] with { Port = 0 }, .. c.Connections.Skip(1)] } },
        { "dva puta", c => c with { Connections = [.. c.Connections, c.Connections[0]] } },
        { "ne postoji na listu Veze", c => c with { Signals = [c.Signals[0] with { Connection = "X" }, .. c.Signals.Skip(1)] } },
        { "ne postoji u mreži", c => c with { Signals = [c.Signals[0] with { Element = "X" }, .. c.Signals.Skip(1)] } },
        { "je već u spisku", c => c with { Signals = [.. c.Signals, c.Signals[0] with { Address = 99 }] } },
        { "već upotrebljena", c => c with { Signals = [.. c.Signals, c.Signals.First(s => s.Kind == SignalKind.Position) with { Kind = SignalKind.Trip, Element = "X" }, c.Signals.First(s => s.Kind == SignalKind.Indicator) with { Kind = SignalKind.Voltage, Element = "Z12" }] } },
        { "nije prekidač", c => c with { Signals = [.. c.Signals, new("" + c.Connections[0].Name, 1, 99, SignalKind.Trip, "Z13/Z16")] } },
        { "označen kao ručni", c => c with { Signals = [.. c.Signals, new(c.Connections[0].Name, 1, 99, SignalKind.Command, "Z14/Z15")] } },
        { "nema položaj", c => c with { Signals = [.. c.Signals.Where(s => s.Kind != SignalKind.Position || s.Element != "Z13/Z16")] } },
        { "Faktor", c => c with { Signals = [.. c.Signals.Select(s => s.Kind == SignalKind.Power ? s with { Factor = 0 } : s)] } },
        { "ponovnog uključenja", c => c with { ReclosingSeconds = -1 } },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_in_the_list_are_explained(string expected, Func<ScadaConfig, ScadaConfig> spoil)
    {
        var good = Config() with { Connections = [.. Config().Connections.Select(c => c with { Host = "rtu.test" })] };
        Assert.NotNull(FieldMap.Create(good, Sample, trial: false).Map);
        var (map, problems) = FieldMap.Create(spoil(good), Sample, trial: false);
        Assert.Null(map);
        Assert.Contains(problems, p => p.Error && p.Text.Contains(expected));
    }

    [Fact]
    public void Switch_without_a_command_is_operated_by_a_crew()
    {
        var config = Config();
        config = config with { Signals = [.. config.Signals.Where(s => s.Kind != SignalKind.Command || s.Element != "Z13/Z16")] };
        var (map, problems) = FieldMap.Create(config, Sample, trial: true);
        Assert.False(map!.Model.SwitchById("Z13/Z16").Remote);
        Assert.Contains(problems, p => !p.Error && p.Text.Contains("Z13/Z16"));
    }
}
