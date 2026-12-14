using SmartGrid.Core;

namespace SmartGrid.Tests;

public class PowerFlowTests
{
    private static readonly CableType Cable = new("test", 0.2, 0.1, 300);

    // A practically ideal source, so the two-bus result can be compared with the closed-form solution.
    private static GridModel TwoBus() => new GridBuilder(10)
        .Source("S", "S", 0, 0, 1e6, 0.001)
        .Station("A", "A", 1, 0, 3000, 100, LoadProfile.Residential)
        .Feeder("F", "S", "A", 5, Cable)
        .Build();

    [Fact]
    public void Two_bus_voltage_matches_closed_form()
    {
        const double p = 3e6, q = 1e6, r = 1.0, x = 0.5, vs = 10e3;
        // V⁴ + (2(PR+QX) − Vs²)V² + (P²+Q²)(R²+X²) = 0, upper root
        var b = 2 * (p * r + q * x) - vs * vs;
        var c = (p * p + q * q) * (r * r + x * x);
        var expected = Math.Sqrt((-b + Math.Sqrt(b * b - 4 * c)) / 2) / vs;

        var model = TwoBus();
        var flow = PowerFlow.Solve(model, Topology.Trace(model, model.NormalState()),
            new BusLoads([0, 3000], [0, 1000]), [0]);

        Assert.True(flow.Converged);
        Assert.Equal(expected, flow.VoltagePu[1], 5);
    }

    [Fact]
    public void Supply_equals_demand_plus_losses()
    {
        var model = SampleGrid.Create();
        var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15, 18, 0, 0), TimeSpan.Zero);
        var flow = PowerFlow.Solve(model, Topology.Trace(model, model.NormalState()), loads, [2, 2]);

        Assert.True(flow.Converged);
        Assert.Equal(loads.Kw.Sum() + flow.LossesKw, flow.SubstationKw.Sum(), 0.5);
        Assert.Equal(flow.SubstationKw.Sum(), flow.FeederKw.Sum(), 0.5);
    }

    [Fact]
    public void Generation_surplus_reverses_flow_and_raises_voltage()
    {
        var model = TwoBus();
        var flow = PowerFlow.Solve(model, Topology.Trace(model, model.NormalState()), new BusLoads([0, -2000], [0, 0]), [0]);

        Assert.True(flow.FlowKw[0] < 0);
        Assert.True(flow.VoltagePu[1] > flow.VoltagePu[0]);
    }

    [Fact]
    public void Normal_state_is_radial_live_and_within_limits_all_day()
    {
        var model = SampleGrid.Create();
        var topology = Topology.Trace(model, model.NormalState());
        Assert.True(topology.IsRadial);
        Assert.Equal(0, topology.CustomersOut(model));

        for (var h = 0; h < 24; h++)
        {
            var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15, h, 0, 0), TimeSpan.Zero);
            var flow = VoltageRegulator.SolveSettled(model, topology, loads, [0, 0]);
            Assert.True(flow.Converged);
            Assert.True(flow.MaxLineLoading < 80, $"{h}h line {flow.MaxLineLoading:0}%");
            Assert.True(flow.MaxSubstationLoading < 80, $"{h}h transformer {flow.MaxSubstationLoading:0}%");
            Assert.InRange(flow.MinVoltagePu, 0.95, 1.05);
            Assert.InRange(flow.MaxVoltagePu, 0.95, 1.05);
        }
    }

    [Fact]
    public void Regulator_settles_instead_of_hunting()
    {
        var model = SampleGrid.Create();
        var topology = Topology.Trace(model, model.NormalState());
        var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15, 19, 0, 0), TimeSpan.Zero);
        int[] taps = [-8, 8];
        for (var i = 0; i < 20; i++)
            VoltageRegulator.Step(model, PowerFlow.Solve(model, topology, loads, taps), taps);

        Assert.False(VoltageRegulator.Step(model, PowerFlow.Solve(model, topology, loads, taps), taps));
    }
}
