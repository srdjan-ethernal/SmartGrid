using SmartGrid.Core;

namespace SmartGrid.Tests;

/// <summary>How much of the load a plan brings back when the reserves are almost full, and what it costs the others.</summary>
public class RestorationTests
{
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);

    private static GridModel Sample(double load, SupplyNetwork? supply = null)
    {
        var m = SampleGrid.Create();
        return new GridModel
        {
            Name = m.Name, Diagram = m.Diagram, NominalKv = m.NominalKv, Buses = [.. m.Buses.Select(b => b with { PeakKw = b.PeakKw * load })],
            Branches = m.Branches, Switches = m.Switches, Substations = m.Substations, Feeders = m.Feeders, Supply = supply,
        };
    }

    private static GridEngine Fault(GridModel model, string branch, DateTime? at = null, Action<GridEngine>? before = null)
    {
        var engine = new GridEngine(model, at ?? Evening, warmUp: false);
        before?.Invoke(engine);
        Assert.True(engine.InjectFault(model.BranchById(branch).Index, "test").Ok);
        return engine;
    }

    private static string Steps(GridModel model, SwitchingPlan plan) =>
        string.Join(" ", plan.Steps.Select(s => (s.Close ? "+" : "-") + model.Switches[s.Switch].Id));

    /// <summary>Feeder F1 is lost and its only reserve F2 is full, the neighbour of F2 as well, and only F4 has room.</summary>
    private static GridModel Chain(bool lastTie = true)
    {
        var cable = new CableType("cable", 0.1, 0.1, 150);
        var model = new GridBuilder(10).Source("S", "S", 0, 0, 40, 5);
        // About 60 A for every 1000 kW.
        foreach (var (feeder, first, second) in new[] { (1, 100, 1000), (2, 900, 900), (3, 900, 900), (4, 100, 100) })
        {
            model.Station($"A{feeder}", $"A{feeder}", 1, feeder, first, 100, LoadProfile.Residential)
                .Station($"B{feeder}", $"B{feeder}", 2, feeder, second, 10 * feeder, LoadProfile.Residential);
        }
        for (var f = 1; f <= 4; f++)
            model.Feeder($"F{f}", "S", $"A{f}", 1, cable, remoteTo: true).Section($"A{f}", $"B{f}", 1, cable, remoteFrom: true, remoteTo: true);
        model.Section("B1", "A2", 1, cable, remoteFrom: true, openFrom: true).Section("B2", "A3", 1, cable, remoteFrom: true, openFrom: true);
        if (lastTie) model.Section("B3", "A4", 1, cable, remoteFrom: true, openFrom: true);
        return model.Build();
    }

    [Fact]
    public void A_full_reserve_is_relieved_through_another_full_feeder()
    {
        var model = Chain();
        var engine = Fault(model, "A1-B1");
        var plan = engine.Snapshot.Plan!;
        // F3 gives a part to F4, then F2 gives a part to F3, and only then is there room for the lost station.
        Assert.Equal("-A1/B1 -B1/A1 -A3/B3 +B3/A4 -A2/B2 +B2/A3 +B1/A2", Steps(model, plan).Replace(" +S/A1", ""));
        Assert.Equal(20 + 30, plan.CustomersInterrupted);
        for (var i = 0; i < 60; i++)
        {
            engine.Advance(TimeSpan.FromSeconds(5));
            Assert.True(engine.Snapshot.Flow.MaxLineLoading <= 100);
        }
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.False(plan.Limited);
    }

    [Fact]
    public void Nobody_is_moved_when_that_would_not_help()
    {
        var model = Chain(lastTie: false);
        var plan = Fault(model, "A1-B1").Snapshot.Plan!;
        Assert.Equal("-A1/B1 -B1/A1 +S/A1", Steps(model, plan));
        Assert.Equal(0, plan.CustomersInterrupted);
        Assert.True(plan.Limited);
        Assert.Contains("preopterećen", plan.Note);
    }

    [Fact]
    public void Load_is_not_moved_over_a_switch_with_a_ban()
    {
        var model = Chain();
        var plan = Fault(model, "A1-B1", before: e => e.SetTag(model.SwitchById("B3/A4").Index, "Radovi", "test")).Snapshot.Plan!;
        Assert.Equal("-A1/B1 -B1/A1 +S/A1", Steps(model, plan));
        Assert.True(plan.Limited);
    }

    [Theory]
    [InlineData(1.2, "TSI-I21"), InlineData(1.3, "TSI-I11"), InlineData(1.4, "TSI-I21"), InlineData(1.4, "TSZ-Z11")]
    public void Plan_leaves_out_no_more_customers_than_the_best_of_all_positions(double load, string branch)
    {
        var model = Sample(load);
        var engine = Fault(model, branch);
        var fault = engine.Snapshot.Faults.Single();
        engine.Advance(TimeSpan.FromMinutes(6));

        var start = model.NormalState();
        var kept = (bool[])start.Clone();
        kept[fault.TrippedBreaker] = false;
        foreach (var sw in fault.Nodes.SelectMany(model.SwitchesAt)) if (model.Switches[sw].Remote) start[sw] = kept[sw] = false;
        var supplied = Topology.Trace(model, kept);
        var loads = Demand.ForecastPeak(model, Evening, TimeSpan.FromHours(4));
        int[] free = [.. model.Switches.Where(s => s.Remote && !fault.Nodes.Contains(s.Bus) && !fault.Nodes.Contains(model.BranchNode(s.Branch))).Select(s => s.Index)];
        Assert.InRange(free.Length, 10, 20);
        var best = int.MaxValue;
        var gate = new object();
        Parallel.For(0, 1 << free.Length, mask =>
        {
            var closed = (bool[])start.Clone();
            for (var i = 0; i < free.Length; i++) closed[free[i]] = (mask >> i & 1) != 0;
            var topology = Topology.Trace(model, closed);
            // Whoever has supply now must not lose it for the sake of others.
            if (!topology.IsRadial || topology.CustomersOut(model) is var dark && dark >= Volatile.Read(ref best)
                || model.Buses.Any(b => supplied.IsLive(b.Index) && !topology.IsLive(b.Index))) return;
            var flow = VoltageRegulator.SolveSettled(model, topology, loads, new int[model.Substations.Count]);
            if (!flow.Converged || flow.MaxLineLoading > 100 || flow.MaxSubstationLoading > 100 || flow.MinVoltagePu < SwitchingPlanner.MinVoltagePu) return;
            lock (gate) best = Math.Min(best, dark);
        });
        Assert.Equal(best, engine.Snapshot.CustomersOut);
    }

    [Fact]
    public void A_piece_left_behind_a_supplied_one_is_not_forgotten()
    {
        // Part of the feeder stays dark behind a station that already has supply again, so it does not touch the faulty section.
        var model = Sample(1.3);
        var engine = Fault(model, "I22-I23");
        engine.Advance(GridEngine.FaultLocatingTime + TimeSpan.FromMinutes(1));
        var dark = engine.Snapshot.CustomersOut;
        Assert.True(dark > 0);
        Assert.Equal(dark, engine.Snapshot.Plan!.CustomersOutBefore);
    }

    [Theory, InlineData("TSI-I21"), InlineData("TSZ-Z21"), InlineData("TSI-I11")]
    public void Nothing_is_overloaded_on_the_way_back_to_normal(string branch)
    {
        var model = Sample(1.3);
        var engine = Fault(model, branch, new(2026, 1, 15, 9, 0, 0));
        Run(TimeSpan.FromMinutes(46));
        Approve();
        Run(TimeSpan.FromMinutes(150) + GridEngine.RepairTime);
        Assert.Empty(engine.Snapshot.Faults);
        Assert.Equal(PlanKind.ReturnToNormal, engine.Snapshot.Plan!.Kind);
        var sustained = engine.Snapshot.Reliability.SustainedInterruptions;
        Approve();
        Run(TimeSpan.FromMinutes(150));
        Assert.Equal(sustained, engine.Snapshot.Reliability.SustainedInterruptions);
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.Equal(0, engine.Snapshot.CustomersOut);

        void Approve()
        {
            // The first answer may be that a better plan has become possible in the meantime.
            if (!engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok) Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        }

        void Run(TimeSpan time)
        {
            for (var t = TimeSpan.Zero; t < time; t += TimeSpan.FromSeconds(30))
            {
                engine.Advance(TimeSpan.FromSeconds(30));
                var flow = engine.Snapshot.Flow;
                Assert.True(Math.Max(flow.MaxLineLoading, flow.MaxSubstationLoading) <= 100, $"{flow.MaxLineLoading:0}% at {engine.Snapshot.Time:HH:mm}, {Steps(model, engine.Snapshot.Plan!)}");
            }
        }
    }

    // ---- the 110 and 35 kV network ------------------------------------------------------------------

    private static GridModel WithSupply(Func<SupplyElement, SupplyElement> change)
    {
        var net = SampleGrid.CreateWithSupply().Supply!;
        return Sample(1, new SupplyNetwork { Buses = net.Buses, Infeeds = net.Infeeds, Switches = net.Switches, Elements = [.. net.Elements.Select(change)] });
    }

    private static double Loading(GridEngine engine, string line) => engine.Snapshot.Supply!.Flow.LoadingPercent[engine.Model.Supply!.ElementById(line).Index];

    /// <summary>The ring is open, so each substation hangs on its own 35 kV line.</summary>
    private static void OpenRing(GridEngine engine)
    {
        Assert.True(engine.OperateSupply(engine.Model.Supply!.SwitchById("Zapad-Istok/Z35").Index, false, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void Load_does_not_move_to_a_substation_whose_line_has_no_room()
    {
        // Two open points lead from this feeder to the other substation.
        var strong = WithSupply(e => e);
        var plan = Fault(strong, "I11-I12", before: OpenRing).Snapshot.Plan!;
        Assert.Contains(plan.Steps, s => s.Close && strong.Switches[s.Switch].Id is "Z15/I15");

        var weak = WithSupply(e => e.Id == "Grad-Zapad" ? e with { RatedA = 120 } : e);
        var engine = Fault(weak, "I11-I12", before: OpenRing);
        var other = engine.Snapshot.Plan!;
        for (var i = 0; i < 180; i++)
        {
            engine.Advance(TimeSpan.FromMinutes(1));
            Assert.True(Loading(engine, "Grad-Zapad") <= 100, $"{Loading(engine, "Grad-Zapad"):0}% {Steps(weak, other)}");
        }
        Assert.NotEqual(Steps(strong, plan), Steps(weak, other));
        Assert.True(other.CustomersOutAfter >= plan.CustomersOutAfter);
    }

    [Fact]
    public void Plan_counts_with_the_voltage_that_the_substation_really_gets()
    {
        // Behind a very long line the regulator of the substation has nothing left to raise.
        static SupplyElement Long(SupplyElement e) => e.Id == "Grad-Zapad" ? e with { ROhm = e.ROhm * 16, XOhm = e.XOhm * 16 } : e;
        var usual = Fault(WithSupply(e => e), "I11-I12", before: OpenRing).Snapshot.Plan!;
        var low = Fault(WithSupply(Long), "I11-I12", before: OpenRing).Snapshot.Plan!;
        Assert.True(usual.MinVoltageAfter > 0.99);
        Assert.True(low.MinVoltageAfter >= SwitchingPlanner.MinVoltagePu);
        Assert.True(low.CustomersOutAfter > usual.CustomersOutAfter || low.MinVoltageAfter < usual.MinVoltageAfter - 0.005);
        Assert.DoesNotContain(low.Steps, s => s.Close && SampleGrid.Create().Switches[s.Switch].Id is "Z15/I15");
    }

    [Fact]
    public void Tap_changer_on_manual_is_not_expected_to_help()
    {
        var model = Sample(1);
        var automatic = Fault(model, "Z11-Z12").Snapshot.Plan!;
        var manual = Fault(model, "Z11-Z12", before: e =>
        {
            e.SetTapManual(0, true, "test");
            for (var i = 0; i < 2; i++) Assert.True(e.MoveTap(0, -1, "test").Ok);
        }).Snapshot.Plan!;
        // The substation whose voltage is low takes no more load, although its own feeder is nearer.
        Assert.Equal("-Z13/Z12 +Z24/Z14", Steps(model, automatic));
        Assert.Equal("-Z13/Z12 +Z15/I15", Steps(model, manual));
    }
}
