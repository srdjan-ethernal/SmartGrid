using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public class VoltVarGuardTests
{
    [Fact]
    public void Voltage_set_by_hand_at_night_is_corrected_when_the_evening_load_takes_it_out_of_the_band()
    {
        var engine = new GridEngine(SampleGrid.Create(), new DateTime(2026, 12, 18, 2, 0, 0));
        var plan = engine.OptimizeVoltVar(VoltVarGoal.Demand);
        Assert.NotEmpty(plan.Changes);
        Assert.True(engine.ApplyVoltVar(plan, "test").Ok);
        Assert.Null(engine.VoltVarAuto);
        Assert.Equal(VoltVarGoal.Demand, engine.VoltVarHeld);

        engine.Advance(TimeSpan.FromHours(16));
        bool Outside(VoltVarStep s) => s.Now.Min < VoltVarOptimization.Low - 1e-9 || s.Now.Max > VoltVarOptimization.High + 1e-9;
        var before = engine.OptimizeVoltVar(VoltVarGoal.Demand).Substations.Count(Outside);
        Assert.True(before > 0, "the evening load should take a station out of the band");

        Assert.NotNull(VoltVarWatch.Run(engine, DateTime.MinValue));
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, engine.OptimizeVoltVar(VoltVarGoal.Demand).Substations.Count(s => s.Feasible && Outside(s)));
        Assert.Null(engine.VoltVarAuto);

        Assert.True(engine.ResetVoltVar("test").Ok);
        Assert.Null(engine.VoltVarHeld);
        Assert.Null(VoltVarWatch.Run(engine, DateTime.MinValue));
    }
}
