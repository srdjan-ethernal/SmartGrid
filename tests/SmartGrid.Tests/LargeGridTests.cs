using System.Diagnostics;
using SmartGrid.Core;
using Xunit.Abstractions;

namespace SmartGrid.Tests;

public class LargeGridTests(ITestOutputHelper output)
{
    private static readonly GridModel Model = LargeGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);

    [Fact]
    public void Faults_on_a_real_size_network_are_solved_quickly_and_safely()
    {
        var slowest = (Time: TimeSpan.Zero, Text: "");
        // A sample of cables: heads, trunks, tees, laterals and ties.
        for (var index = 0; index < Model.Branches.Count; index += 23)
        {
            var engine = new GridEngine(Model, Evening, warmUp: false);
            var cable = Model.Branches[index];
            if (!engine.Snapshot.Topology.IsLive(Model.BranchNode(index))) continue;

            Timed("automatic " + cable.Id, () => Assert.True(engine.InjectFault(index, "test").Ok));
            Assert.Contains(Model.BranchNode(index), engine.Snapshot.Faults.Single().Nodes);
            var outAtFault = engine.Snapshot.CustomersOut;
            engine.Advance(TimeSpan.FromMinutes(5));
            AssertSafe(engine.Snapshot);
            Assert.True(engine.Snapshot.CustomersOut <= outAtFault);

            Timed("located " + cable.Id, () => engine.Advance(GridEngine.FaultLocatingTime));
            if (engine.Snapshot.Plan is { Status: PlanStatus.Proposed } plan)
                Timed("approve " + cable.Id, () => Assert.True(engine.ApprovePlan(plan.Id, "test").Ok));
            for (var i = 0; i < 12; i++) { engine.Advance(TimeSpan.FromMinutes(10)); AssertSafe(engine.Snapshot); }
            Assert.Equal(FaultStage.UnderRepair, engine.Snapshot.Faults.Single().Stage);

            engine.Advance(GridEngine.RepairTime);
            Assert.Empty(engine.Snapshot.Faults);
            if (engine.Snapshot.Plan is { Status: PlanStatus.Proposed } back) Assert.True(engine.ApprovePlan(back.Id, "test").Ok);
            for (var i = 0; i < 12; i++) { engine.Advance(TimeSpan.FromMinutes(10)); AssertSafe(engine.Snapshot); }
            Assert.True(engine.Snapshot.IsNormalState, cable.Id);
        }
        output.WriteLine($"{Model.Buses.Count} buses, {Model.Branches.Count} cables, slowest: {slowest.Time.TotalMilliseconds:0} ms {slowest.Text}");
        Assert.True(slowest.Time < TimeSpan.FromSeconds(2), $"{slowest.Time} {slowest.Text}");

        void Timed(string text, Action action)
        {
            var start = Stopwatch.GetTimestamp();
            action();
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (elapsed > slowest.Time) slowest = (elapsed, text);
        }
    }

    [Fact]
    public void Crew_repairs_only_when_everything_around_a_tee_is_open()
    {
        // 1A05 is a tee joint without any apparatus on three of its cable ends.
        var branch = Model.BranchById("1A04-1A05");
        var section = Model.SolidSection(Model.BranchNode(branch.Index));
        Assert.Contains(Model.BranchNode(Model.BranchById("1A05-1A06").Index), section);
        Assert.Contains(Model.BranchNode(Model.BranchById("1A05-1A05.1").Index), section);

        var engine = new GridEngine(Model, Evening, warmUp: false);
        engine.SetAutoFlisr(false, "test");
        engine.InjectFault(branch.Index, "test");
        engine.Advance(GridEngine.FaultLocatingTime);
        Assert.Equal(FaultStage.Located, engine.Snapshot.Faults.Single().Stage);
        engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test");
        while (engine.Snapshot.Faults.Single().Stage == FaultStage.Located) engine.Advance(TimeSpan.FromMinutes(1));
        var around = section.SelectMany(Model.SwitchesAt).Where(sw => Model.Switches[sw].IsOperable).ToList();
        Assert.Equal(3, around.Distinct().Count());
        Assert.All(around, sw => Assert.False(engine.Snapshot.Closed[sw]));
        // Nothing may be connected to the section while the crew works on it.
        Assert.All(around, sw => Assert.False(engine.Preview(sw, true).Allowed));
    }

    [Fact]
    public void A_cable_end_without_apparatus_cannot_be_operated()
    {
        var end = Model.Switches.First(s => s.Kind == SwitchKind.Fixed);
        var engine = new GridEngine(Model, Evening, warmUp: false);
        Assert.False(engine.Operate(end.Index, false, "test").Ok);
        Assert.True(engine.Snapshot.Closed[end.Index]);
    }

    [Fact]
    public void Diagram_keeps_stations_apart_and_draws_everything()
    {
        var layout = Model.Layout;
        var stations = Model.Buses.Where(b => !b.IsSource).Select(b => layout.Buses[b.Index]).ToList();
        Assert.Equal(stations.Count, stations.Distinct().Count());
        for (var i = 0; i < stations.Count; i++)
            for (var j = i + 1; j < stations.Count; j++)
                Assert.True(Math.Abs(stations[i].X - stations[j].X) > 60 || Math.Abs(stations[i].Y - stations[j].Y) > 60);
        Assert.All(layout.Cables, c => Assert.NotEmpty(c.Lines));
        Assert.All(layout.Cables.SelectMany(c => c.Lines).SelectMany(l => l).Concat(layout.Switches), p => Assert.True(layout.Bounds.Contains(p)));
        // Apart from labels, two different switches must never share a place.
        Assert.Equal(Model.Switches.Count, layout.Switches.Distinct().Count());
        output.WriteLine($"{layout.Bounds}");

        var normal = Topology.Trace(Model, Model.NormalState());
        foreach (var s in Model.Switches)
        {
            var (a, b) = (normal.NodeFeeder[s.Bus], normal.NodeFeeder[Model.BranchNode(s.Branch)]);
            if (a >= 0 && b >= 0 && a != b) Assert.NotEqual(layout.FeederColour[a], layout.FeederColour[b]);
        }
    }

    private static void AssertSafe(GridSnapshot s)
    {
        Assert.True(s.Topology.IsRadial);
        Assert.True(s.Flow.Converged);
        foreach (var f in s.Faults) Assert.False(s.Topology.IsLive(Model.BranchNode(f.Branch)), "fault is energised");
    }

    [Fact]
    public void Limits_are_blamed_only_for_customers_outside_the_faulty_section()
    {
        var model = LargeGrid.Create();
        var onlyZone = 0;
        for (var index = 0; index < model.Branches.Count; index += 97)
        {
            var engine = new GridEngine(model, new DateTime(2026, 1, 15, 17, 0, 0), warmUp: false);
            engine.InjectFault(index, "test");
            var s = engine.Snapshot;
            if (s.Plan is null) continue;
            var fault = s.Faults.Single();
            var inZone = fault.Nodes.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers);
            if (s.Plan.CustomersOutAfter != inZone) continue;
            Assert.Null(s.Plan.Note);
            onlyZone++;
        }
        Assert.NotEqual(0, onlyZone);
    }

    [Fact]
    public void View_stays_inside_the_picture_for_any_network_size()
    {
        var random = new Random(1);
        for (var i = 0; i < 20_000; i++)
        {
            double Any(double size) => (random.NextDouble() - 0.5) * size;
            var bounds = new DiagramRect(Any(5000), Any(5000), 60 + random.NextDouble() * 9000, 60 + random.NextDouble() * 9000);
            var whole = bounds.Framed(i % 2 * 0.03);
            Assert.True(whole.Width >= bounds.Width && whole.Height >= bounds.Height - 1e-6);
            Assert.Equal(whole, DiagramRect.View(whole, whole.X, whole.Y, whole.Width, 500));
            var view = DiagramRect.View(whole, Any(30000), Any(30000), random.NextDouble() * 12000, 500);
            Assert.InRange(view.X, whole.X, whole.X + whole.Width - view.Width + 1e-6);
            Assert.InRange(view.Y, whole.Y, whole.Y + whole.Height - view.Height + 1e-6);
        }
    }
}
