using System.Numerics;
using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>The 110 and 35 kV network above the substations, and networks with more than one medium voltage.</summary>
public class SupplyTests
{
    private static readonly CableType Cable = new("test", 0.2, 0.1, 300);

    /// <summary>One medium-voltage substation per supply busbar, each with one small feeder.</summary>
    private static GridModel Model(SupplyNetwork supply, params string[] substations)
    {
        var builder = new GridBuilder(10);
        for (var i = 0; i < substations.Length; i++)
        {
            builder.Source(substations[i], substations[i], 0, i * 100, 20, 8)
                .Station($"{substations[i]}-1", "Stanica", 100, i * 100, 3000, 100, LoadProfile.Residential)
                .Feeder($"{substations[i]}-F", substations[i], $"{substations[i]}-1", 1, Cable);
        }
        return builder.Supply(supply).Build();
    }

    private static SupplyFlowResult Solve(GridModel model, double[] kw, double[] kvar, bool[]? closed = null, int[]? taps = null) =>
        new SupplySolver(model).Solve(closed ?? model.Supply!.NormalState(), taps ?? new int[model.Supply!.Elements.Count], kw, kvar);

    private static Complex Voltage(SupplyFlowResult flow, int bus) => Complex.FromPolarCoordinates(flow.VoltagePu[bus], flow.AngleDeg[bus] * Math.PI / 180);

    [Fact]
    public void Line_voltage_drop_obeys_ohms_law()
    {
        var supply = new SupplyBuilder().Bus("A", "Izvor", 35).Bus("B", "TS", 35)
            .Infeed("Mreža", "A").Line("L", "A", "B", 1.2, 2.4, 400).Substation("T", 0, "B").Build();
        var model = Model(supply, "TS");
        var flow = Solve(model, [10_000], [3_000]);

        Assert.True(flow.Converged);
        var (a, b) = (Voltage(flow, 0), Voltage(flow, 1));
        var z = new Complex(1.2, 2.4) / (35 * 35 / SupplySolver.BaseMva);
        var current = Complex.Conjugate(new Complex(10, 3) / SupplySolver.BaseMva / b);
        Assert.Equal(0, (a - z * current - b).Magnitude, 8);
        Assert.Equal(current.Magnitude * SupplySolver.BaseMva * 1000 / (Math.Sqrt(3) * 35), flow.CurrentA[0], 3);
        Assert.Equal(10_000 + current.Magnitude * current.Magnitude * 1.2 / (35 * 35 / SupplySolver.BaseMva) * SupplySolver.BaseMva * 1000, flow.InfeedKw[0], 1);
        Assert.Equal(flow.VoltagePu[1], flow.SupplyPu[0]);
    }

    [Fact]
    public void Parallel_lines_share_the_load_and_a_ring_balances_at_every_busbar()
    {
        var supply = new SupplyBuilder().Bus("A", "Izvor", 35).Bus("B", "TS B", 35).Bus("C", "TS C", 35)
            .Infeed("Mreža", "A")
            .Line("AB1", "A", "B", 1, 2, 400).Line("AB2", "A", "B", 1, 2, 400)
            .Line("AC", "A", "C", 2, 4, 400).Line("BC", "B", "C", 0.5, 1, 400, bMicroS: 20)
            .Substation("TB", 0, "B").Substation("TC", 1, "C").Build();
        var model = Model(supply, "B", "C");
        var flow = Solve(model, [8_000, 6_000], [2_000, 1_500]);

        Assert.True(flow.Converged);
        Assert.Equal(flow.FlowKw[0], flow.FlowKw[1], 6);
        Assert.True(flow.FlowKw[2] > 0 && flow.FlowKw[0] > flow.FlowKw[2]);
        // What leaves the source arrives at the substations, less the losses of the lines.
        var lines = Enumerable.Range(0, 4).ToList();
        Assert.Equal(flow.InfeedKw[0], flow.FlowKw[0] + flow.FlowKw[1] + flow.FlowKw[2], 3);
        Assert.Equal(14_000 + flow.LossesKw, flow.InfeedKw[0], 3);
        Assert.InRange(flow.LossesKw, 1, 500);
        Assert.All(lines, l => Assert.True(flow.CurrentA[l] > 0));
    }

    [Fact]
    public void Regulator_of_a_supply_transformer_holds_its_target()
    {
        var supply = new SupplyBuilder().Bus("V", "TS 110/35", 110).Bus("S", "TS 110/35", 35).Bus("B", "TS 35/10", 35)
            .Infeed("Mreža", "V").Transformer("T1", "V", "S", 31.5, 11, targetPu: 1.04)
            .Line("L", "S", "B", 3, 6, 400).Substation("T", 0, "B").Build();
        var model = Model(supply, "B");
        var flow = Solve(model, [18_000], [6_000]);

        Assert.True(flow.Converged);
        Assert.InRange(flow.VoltagePu[1], 1.04 - 0.0101, 1.04 + 0.0101);
        Assert.True(flow.Taps[0] > 0);
        // 19 MVA of demand and about 2 Mvar of line losses, on 31.5 MVA.
        Assert.InRange(flow.LoadingPercent[0], 64, 70);
        Assert.True(flow.VoltagePu[2] < flow.VoltagePu[1]);
    }

    [Fact]
    public void Open_coupler_leaves_the_second_section_and_its_substation_without_supply()
    {
        var supply = new SupplyBuilder().Bus("S1", "TS", 35).Bus("S2", "TS", 35)
            .Infeed("Mreža", "S1").Coupler("SP", "S1", "S2", closed: true).Substation("T", 0, "S2").Build();
        var model = Model(supply, "TS");

        var closed = Solve(model, [5_000], [1_000]);
        Assert.True(closed.Available[0]);
        Assert.Equal(closed.VoltagePu[0], closed.VoltagePu[1], 5);
        Assert.True(closed.CurrentA[0] > 0);

        var state = supply.NormalState();
        state[supply.SwitchById("SP/S1").Index] = false;
        var open = Solve(model, [5_000], [1_000], state);
        Assert.False(open.Available[0]);
        Assert.Equal(0, open.SupplyPu[0]);
        Assert.True(double.IsNaN(open.VoltagePu[1]));
    }

    [Fact]
    public void Sparse_factorisation_solves_like_elimination_without_reordering()
    {
        var random = new Random(3);
        const int n = 40;
        var matrix = Enumerable.Range(0, n).Select(_ => new Dictionary<int, Complex>()).ToArray();
        for (var i = 1; i < n; i++)
        {
            foreach (var j in new[] { i - 1, random.Next(i) }.Distinct())
            {
                var y = new Complex(random.NextDouble(), -1 - 5 * random.NextDouble());
                matrix[i][j] = matrix[i].GetValueOrDefault(j) - y;
                matrix[j][i] = matrix[j].GetValueOrDefault(i) - y;
                matrix[i][i] = matrix[i].GetValueOrDefault(i) + y;
                matrix[j][j] = matrix[j].GetValueOrDefault(j) + y;
            }
        }
        matrix[0][0] += new Complex(0, -50);
        var right = Enumerable.Range(0, n).Select(_ => new Complex(random.NextDouble(), random.NextDouble())).ToArray();

        var x = SparseLu.Factor(matrix).Solve(right);

        for (var i = 0; i < n; i++)
        {
            var sum = matrix[i].Aggregate(Complex.Zero, (total, e) => total + e.Value * x[e.Key]);
            Assert.Equal(0, (sum - right[i]).Magnitude, 9);
        }
    }

    [Fact]
    public void Substations_of_different_voltage_are_solved_at_their_own_voltage_and_cannot_be_joined()
    {
        var model = new GridBuilder(10)
            .Source("A", "TS 35/10", 0, 0, 20, 8).Source("B", "TS 35/20", 0, 100, 20, 8, kv: 20)
            .Station("A1", "Deset", 100, 0, 2000, 100, LoadProfile.Residential)
            .Station("B1", "Dvadeset", 100, 100, 2000, 100, LoadProfile.Residential, kv: 20)
            .Feeder("FA", "A", "A1", 2, Cable).Feeder("FB", "B", "B1", 2, Cable)
            .Section("A1", "B1", 1, Cable, openFrom: true)
            .Build();
        var closed = model.NormalState();
        var flow = PowerFlow.Solve(model, Topology.Trace(model, closed), new BusLoads([0, 0, 2000, 2000], [0, 0, 600, 600]), [0, 0]);

        Assert.True(flow.Converged);
        // The same power at twice the voltage takes half the current.
        Assert.Equal(flow.CurrentA[0] / 2, flow.CurrentA[1], 0);
        Assert.False(model.IsSingleVoltage);
        var tie = model.SwitchById("A1/B1").Index;
        Assert.Contains("različitog napona", Interlock.Check(model, closed, new string?[model.Switches.Count], new HashSet<int>(), tie, true));
    }

    // ---- engine ---------------------------------------------------------------------------------

    private static readonly DateTime Evening = new(2026, 1, 15, 18, 0, 0);

    private static GridModel Centar() => SupplyGrid.Centar();

    private static int SupplySwitch(GridEngine engine, string id) => engine.Model.Supply!.SwitchById(id).Index;

    [Fact]
    public void Engine_solves_the_supply_network_and_feeds_its_voltage_down()
    {
        var engine = new GridEngine(Centar(), Evening, warmUp: false);
        var s = engine.Snapshot;

        Assert.NotNull(s.Supply);
        Assert.True(s.Supply.Flow.Converged);
        Assert.All(engine.Model.Substations, x => Assert.True(s.Supply.HasSupply(x.Index)));
        // Demand of the substations arrives at the transmission network together with the losses on the way.
        Assert.Equal(s.Flow.SubstationKw.Sum() + s.Supply.Flow.LossesKw, s.Supply.Flow.InfeedKw[0], 0);
        Assert.InRange(s.Supply.Flow.VoltagePu[1], 1.03, 1.05);
        Assert.InRange(s.Flow.VoltagePu[0], 1.02, 1.04);
        Assert.True(s.Supply.Flow.FlowKw[engine.Model.Supply!.ElementById("L4").Index] != 0);
    }

    [Fact]
    public void Lost_transformer_is_replaced_through_the_coupler_but_never_in_parallel()
    {
        var engine = new GridEngine(Centar(), Evening, warmUp: false);
        var t1 = SupplySwitch(engine, "T1");
        var coupler = engine.Model.SwitchById("A/B").Index;

        Assert.Equal(600, engine.PreviewSupply(t1, false).CustomersLost);
        Assert.True(engine.OperateSupply(t1, false, "Dispečer").Ok);
        var s = engine.Snapshot;
        Assert.False(s.Supply!.HasSupply(0));
        Assert.False(s.Topology.IsLive(engine.Model.BusById("A2").Index));
        Assert.Equal(600, s.CustomersOut);
        Assert.Contains(s.Alarms, a => a.Key == "nosupply:0");
        Assert.Contains(s.Alarms, a => a.Key == "outage" && a.Text.StartsWith("Bez napona: 2 TS, 600"));
        var outage = Assert.Single(s.Outages);
        Assert.Equal(("T1", "FA"), (outage.Device, outage.Feeder));

        Assert.True(engine.Operate(coupler, true, "Dispečer").Ok);
        s = engine.Snapshot;
        Assert.Equal(0, s.CustomersOut);
        Assert.Equal(1, s.Topology.NodeSubstation[engine.Model.BusById("A2").Index]);
        Assert.True(s.Flow.SubstationKw[1] > 1500);

        var refused = engine.OperateSupply(t1, true, "Dispečer");
        Assert.False(refused.Ok);
        Assert.Contains("paralelno", refused.Message);

        Assert.True(engine.Operate(coupler, false, "Dispečer").Ok);
        Assert.True(engine.OperateSupply(t1, true, "Dispečer").Ok);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(engine.Snapshot.Supply!.HasSupply(0));
    }

    [Fact]
    public void Ring_keeps_supply_when_one_line_is_out_and_both_must_go_for_an_outage()
    {
        var engine = new GridEngine(Centar(), Evening, warmUp: false);

        Assert.True(engine.OperateSupply(SupplySwitch(engine, "L3/S"), false, "Dispečer").Ok);
        var s = engine.Snapshot;
        Assert.True(s.Supply!.HasSupply(2));
        Assert.Equal(0, s.CustomersOut);
        var l4 = engine.Model.Supply!.ElementById("L4").Index;
        Assert.True(s.Supply.Flow.FlowKw[l4] > 500);

        Assert.True(engine.OperateSupply(SupplySwitch(engine, "L4/C2"), false, "Dispečer").Ok);
        Assert.False(engine.Snapshot.Supply!.HasSupply(2));
        Assert.Equal(300, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void Supply_positions_survive_a_restart_and_a_new_version_of_the_network()
    {
        var model = Centar();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.OperateSupply(SupplySwitch(engine, "L3/S"), false, "Dispečer").Ok);
        var state = engine.PrepareSave().State;
        Assert.NotEqual(EngineState.Fingerprint(model), EngineState.Fingerprint(new GridModel
        {
            NominalKv = 10, Buses = model.Buses, Branches = model.Branches, Switches = model.Switches,
            Substations = model.Substations, Feeders = model.Feeders,
        }));

        var restored = GridEngine.Restore(model, state, [], []);
        Assert.False(restored.Snapshot.Supply!.Closed[SupplySwitch(restored, "L3/S")]);

        restored.Retire();
        var next = restored.ContinueWith(Centar(), "Dispečer");
        Assert.False(next.Snapshot.Supply!.Closed[SupplySwitch(next, "L3/S")]);
        Assert.True(next.Snapshot.Supply.Closed[SupplySwitch(next, "L4/C2")]);
    }

    [Fact]
    public void Supply_switches_cannot_be_operated_while_working_with_equipment_or_without_apparatus()
    {
        var engine = new GridEngine(Centar(), Evening, warmUp: false);
        var fixedEnd = engine.Model.Supply!.Switches.First(s => s.Kind == SwitchKind.Fixed).Index;

        Assert.Contains("nema rasklopnog aparata", engine.OperateSupply(fixedEnd, false, "Dispečer").Message);
        Assert.Contains("već uključen", engine.OperateSupply(SupplySwitch(engine, "T1"), true, "Dispečer").Message);
    }

    [Fact]
    public void Coupled_busbar_sections_are_drawn_apart_and_joined_end_to_end()
    {
        var model = Centar();
        var layout = DiagramLayout.Create(model);
        var (a, b) = (layout.Sources[0], layout.Sources[1]);
        Assert.True(a.Bottom < b.Top, $"{a} overlaps {b}");
        var coupler = layout.Cables[model.BranchById("A-B").Index].Lines.Single();
        Assert.Equal((new DiagramPoint(a.X, a.Bottom), new DiagramPoint(b.X, b.Top)), (coupler[0], coupler[^1]));
        Assert.All(coupler.Skip(1).SkipLast(1), p => Assert.True(p.X < a.X - 30, "the joint runs beside the busbars"));
        Assert.Equal(new DiagramPoint(a.X - 40, (a.Bottom + b.Top) / 2), layout.Switches[model.SwitchById("A/B").Index]);
    }
}
