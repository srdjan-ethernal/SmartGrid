using System.Diagnostics;
using SmartGrid.Core;
using SmartGrid.Import;
using Xunit.Abstractions;

namespace SmartGrid.Tests;

[Collection(RealTime.Name)]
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

    /// <summary>
    /// One area of the size of a region, about 7,500 stations, with the 110 and 35 kV network above it. With SMARTGRID_BENCH
    /// set it is the whole distribution, about 37,000 stations.
    /// </summary>
    [Fact]
    public void Region_with_its_supply_network_keeps_cycles_and_commands_short()
    {
        var whole = Environment.GetEnvironmentVariable("SMARTGRID_BENCH") is not null;
        var started = Stopwatch.GetTimestamp();
        var result = NetworkBuilder.Build(LargeGrid.WithSupply(LargeGrid.File(substations: whole ? 236 : 48)), []);
        var import = Stopwatch.GetElapsedTime(started);
        Assert.Empty(result.Errors);
        var model = result.Model!;

        started = Stopwatch.GetTimestamp();
        var engine = new GridEngine(model, Evening, warmUp: false);
        var create = Stopwatch.GetElapsedTime(started);
        Assert.True(engine.Snapshot.Supply!.Flow.Converged);
        Assert.Equal(0, engine.Snapshot.CustomersOut);

        var cycles = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            started = Stopwatch.GetTimestamp();
            engine.Advance(TimeSpan.FromSeconds(10));
            cycles.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        var supply = model.Supply!;
        var commands = new List<double>();
        CommandResult Timed(Func<CommandResult> command)
        {
            var start = Stopwatch.GetTimestamp();
            var result = command();
            commands.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return result;
        }
        // A meshed 35 kV line goes out without an interruption, a substation's transformer with one.
        Assert.True(Timed(() => engine.OperateSupply(supply.SwitchById("S1/S1-C1").Index, false, "test")).Ok);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.True(Timed(() => engine.OperateSupply(supply.SwitchById("C3/TS3").Index, false, "test")).Ok);
        Assert.True(engine.Snapshot.CustomersOut > 0);
        Assert.True(Timed(() => engine.OperateSupply(supply.SwitchById("C3/TS3").Index, true, "test")).Ok);
        Assert.True(Timed(() => engine.Operate(model.Feeders[5].HeadSwitch, false, "test")).Ok);
        Assert.Equal(0, engine.Snapshot.CustomersOut - model.Buses.Where(b => !engine.Snapshot.Topology.IsLive(b.Index)).Sum(b => b.Customers));

        output.WriteLine($"{model.Buses.Count - model.Substations.Count} stations, {supply.Buses.Count} supply busbars, {supply.Elements.Count} supply elements");
        output.WriteLine($"import {import.TotalMilliseconds:0} ms, start {create.TotalMilliseconds:0} ms, cycle median {cycles.Order().ElementAt(cycles.Count / 2):0} ms, max {cycles.Max():0} ms");
        output.WriteLine($"commands: {string.Join(", ", commands.Select(c => $"{c:0} ms"))}");
        Assert.True(cycles.Order().ElementAt(cycles.Count / 2) < 1000);
        Assert.True(commands.Max() < 1000);
    }
}
