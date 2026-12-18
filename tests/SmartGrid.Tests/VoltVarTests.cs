using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public class VoltVarTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    private static GridModel WithBanks()
    {
        var plain = SampleGrid.Create();
        return plain.WithVoltageControl(
            [new Capacitor(0, "K1", plain.BusById("Z17").Index, 600, Switched: true), new Capacitor(1, "K2", plain.BusById("I14").Index, 600, Switched: true)], []);
    }

    [Fact]
    public void Every_station_stays_in_the_band_and_nothing_gets_worse()
    {
        var engine = new GridEngine(WithBanks(), Evening);
        foreach (var goal in new[] { VoltVarGoal.Losses, VoltVarGoal.Demand })
        {
            var plan = engine.OptimizeVoltVar(goal);
            Assert.NotEmpty(plan.Substations);
            foreach (var s in plan.Substations.Where(s => s.Feasible))
            {
                Assert.InRange(s.After.Min, VoltVarOptimization.Low - 1e-9, VoltVarOptimization.High + 1e-9);
                Assert.InRange(s.After.Max, VoltVarOptimization.Low - 1e-9, VoltVarOptimization.High + 1e-9);
            }
            foreach (var s in plan.Changes.Where(s => s.Now.Min >= VoltVarOptimization.Low && s.Now.Max <= VoltVarOptimization.High))
                Assert.True(s.SavingKw + (goal == VoltVarGoal.Losses ? -s.DemandSavingKw : 0) >= VoltVarOptimization.MinSavingKw - 1e-6, $"{s.Name}: {s.SavingKw}");
        }
    }

    [Fact]
    public void Lower_voltage_saves_demand_and_losses_goal_does_not_raise_losses()
    {
        var engine = new GridEngine(WithBanks(), Evening);
        var demand = engine.OptimizeVoltVar(VoltVarGoal.Demand);
        Assert.NotEmpty(demand.Changes);
        Assert.True(demand.DemandSavingKw > 0, $"{demand.DemandSavingKw}");
        Assert.All(demand.Changes, s => Assert.True(s.Target <= s.BusbarNow + 0.005, $"{s.Name} {s.BusbarNow} → {s.Target}"));

        var losses = engine.OptimizeVoltVar(VoltVarGoal.Losses);
        Assert.All(losses.Changes, s => Assert.True(s.LossesKw <= s.LossesNowKw, $"{s.Name} {s.LossesNowKw} → {s.LossesKw}"));
    }

    [Fact]
    public void Applied_plan_holds_and_is_kept_in_the_saved_state()
    {
        var model = WithBanks();
        var engine = new GridEngine(model, Evening);
        var plan = engine.OptimizeVoltVar(VoltVarGoal.Demand);
        var changed = plan.Changes.First();
        Assert.True(engine.ApplyVoltVar(plan, "test").Ok);
        Assert.Equal(changed.Target, engine.VoltVarTarget(changed.Substation));
        engine.Advance(TimeSpan.FromMinutes(10));
        var bus = model.Substations[changed.Substation].Bus;
        Assert.InRange(engine.Snapshot.Flow.VoltagePu[bus], changed.Target - VoltageRegulator.DeadbandPu - 0.002, changed.Target + VoltageRegulator.DeadbandPu + 0.002);

        var state = engine.PrepareSave().State;
        Assert.Equal(changed.Target, state.VoltVarTargets![changed.Name]);

        Assert.True(engine.ResetVoltVar("test").Ok);
        Assert.Null(engine.VoltVarTarget(changed.Substation));
    }

    [Fact]
    public void Automatic_mode_runs_once_a_quarter_of_an_hour()
    {
        var engine = new GridEngine(WithBanks(), Evening);
        Assert.Null(VoltVarWatch.Run(engine, DateTime.MinValue));
        Assert.True(engine.SetVoltVarAuto(VoltVarGoal.Demand, "test").Ok);
        var at = VoltVarWatch.Run(engine, DateTime.MinValue);
        Assert.NotNull(at);
        Assert.NotNull(engine.VoltVarAppliedAt);
        Assert.Contains(engine.Snapshot.Events, e => e.Source == VoltVarWatch.User);
        Assert.Null(VoltVarWatch.Run(engine, at!.Value));
        engine.Advance(TimeSpan.FromMinutes(16));
        Assert.NotNull(VoltVarWatch.Run(engine, at.Value));
    }
}
