using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>What is worked out again only for a part of the network must equal what the whole calculation gives.</summary>
public class PartialCalculationTests
{
    private static readonly GridModel Model = LargeGrid.Create();

    [Fact]
    public void Tracing_and_flows_after_one_switch_agree_with_the_whole_calculation()
    {
        var random = new Random(11);
        var loads = Demand.ForecastPeak(Model, new(2026, 1, 15, 17, 0, 0), TimeSpan.FromHours(1));
        var taps = new int[Model.Substations.Count];
        var closed = Model.NormalState();
        var topology = Topology.Trace(Model, closed);
        var flow = PowerFlow.Solve(Model, topology, loads, taps);
        var (moves, loops) = (0, 0);
        for (var i = 0; i < 600; i++)
        {
            // Ties are chosen often enough to join feeders, also into a loop.
            var sw = random.Next(3) == 0 ? Model.Switches.Where(s => !closed[s.Index]).OrderBy(_ => random.Next()).First().Index : random.Next(Model.Switches.Count);
            if (!Model.Switches[sw].IsOperable) continue;
            var after = (bool[])closed.Clone();
            after[sw] = !after[sw];
            var partial = topology.After(Model, after, sw);
            var whole = Topology.Trace(Model, after);
            Assert.Equal(whole.IsRadial, partial.IsRadial);
            Assert.Equal(whole.NodeFeeder, partial.NodeFeeder);
            Assert.Equal(whole.NodeSubstation, partial.NodeSubstation);
            Assert.Equal(whole.ParentSwitch, partial.ParentSwitch);
            Assert.Equal(whole.Order.Order(), partial.Order.Order());
            if (!whole.IsRadial)
            {
                // Whatever moves next, also the way out of the loop has to be traced correctly.
                loops++;
                Assert.Equal(topology.NodeFeeder, partial.After(Model, closed, sw).NodeFeeder);
                continue;
            }
            var changed = new[] { topology, partial }.SelectMany(t => new[] { t.NodeSubstation[Model.Switches[sw].Bus], t.NodeSubstation[Model.BranchNode(Model.Switches[sw].Branch)] })
                .Where(s => s >= 0).ToHashSet();
            var old = (int[])taps.Clone();
            if (random.Next(4) == 0)
            {
                var s = random.Next(taps.Length);
                taps[s] = random.Next(-3, 4);
                changed.Add(s);
            }
            var update = PowerFlow.Update(Model, partial, loads, taps, flow, changed);
            var solve = PowerFlow.Solve(Model, partial, loads, taps);
            Assert.Equal(solve.Converged, update.Converged);
            Assert.Equal(solve.VoltagePu, update.VoltagePu);
            Assert.Equal(solve.CurrentA, update.CurrentA);
            Assert.Equal(solve.FlowKw, update.FlowKw);
            Assert.Equal(solve.LoadingPercent, update.LoadingPercent);
            Assert.Equal(solve.FeederKw, update.FeederKw);
            Assert.Equal(solve.SubstationKw, update.SubstationKw);
            Assert.Equal(solve.LossesKw, update.LossesKw, 1e-6);
            // The next comparison starts from the last state that was taken over.
            if (!solve.Converged) { taps = old; continue; }
            (closed, topology, flow, moves) = (after, partial, update, moves + 1);
        }
        Assert.True(moves > 200 && loops > 20, $"{moves} {loops}");
    }
}
