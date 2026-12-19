using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using SmartGrid.Core;
using SmartGrid.Web.Security;
using SmartGrid.Web.Training;

namespace SmartGrid.Web.Components;

/// <summary>Re-renders a component whenever the engine publishes a new snapshot.</summary>
public abstract class GridComponentBase : ComponentBase, IDisposable
{
    // Screens read from the engine and change it only through the console, which checks the role.
    [Inject] private GridEngine RealEngine { get; set; } = default!;
    [Inject] private OperatorConsole Console { get; set; } = default!;
    [CascadingParameter] private Task<AuthenticationState> Authentication { get; set; } = default!;

    /// <summary>Set on the screens of an exercise, which show and change only the engine of that exercise.</summary>
    [CascadingParameter] protected TrainingSeat? Seat { get; set; }
    private GridEngine Engine => Seat?.Engine ?? RealEngine;
    /// <summary>See <see cref="GridEngine.SkyForecast"/>.</summary>
    protected bool SkyForecast => Engine.SkyForecast;

    protected GridModel Model => Engine.Model;
    protected string Scope => Engine.Scope;
    protected GridSnapshot S { get; private set; } = default!;
    protected ClaimsPrincipal CurrentUser { get; private set; } = new();

    /// <summary>Only decides what is shown. The console makes the real decision.</summary>
    protected bool CanOperate => Seat?.IsTrainee ?? Roles.Operators.Any(CurrentUser.IsInRole);
    protected bool CanSimulate => Seat is null && CurrentUser.IsInRole(Roles.Administrator);

    protected Task<CommandResult> OperateAsync(Func<GridEngine, string, CommandResult> command, bool offDuty = false) =>
        Seat is { } seat ? seat.OperateAsync(command) : Console.OperateAsync(command, offDuty);
    protected Task<CommandResult> SimulateAsync(Func<GridEngine, string, CommandResult> command) =>
        Seat is null ? Console.SimulateAsync(command) : Task.FromResult(new CommandResult(false, L("Događaje u vežbi zadaje instruktor")));

    /// <summary>For the first click on a switch. An exercise remembers who wanted to put voltage on a fault.</summary>
    protected SwitchPreview Preview(int sw, bool close) => Seat is { } seat ? seat.Preview(sw, close) : RealEngine.Preview(sw, close);

    protected override void OnInitialized()
    {
        S = Engine.Snapshot;
        Engine.Changed += OnChanged;
    }

    protected override async Task OnInitializedAsync() => CurrentUser = (await Authentication).User;

    private void OnChanged() => _ = InvokeAsync(() =>
    {
        S = Engine.Snapshot;
        OnSnapshot();
        StateHasChanged();
    });

    protected virtual void OnSnapshot() { }

    public virtual void Dispose()
    {
        Engine.Changed -= OnChanged;
        GC.SuppressFinalize(this);
    }

    /// <summary>SVG coordinates must not use the decimal comma.</summary>
    protected static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <param name="bus">Busbar whose nominal voltage applies. Without it a network of several voltages shows percent.</param>
    protected string Kv(double pu, int bus = -1) => double.IsNaN(pu) ? L("bez napona")
        : bus >= 0 ? $"{pu * Model.Kv(bus):0.00} kV"
        : Model.IsSingleVoltage ? $"{pu * Model.NominalKv:0.00} kV" : $"{pu * 100:0.0}%";
    // Calculated beside everything else. They only read.
    protected Task<IReadOnlyList<(int Substation, ProductionCheck Check)>> StudyPlantsAsync() => Task.Run(Engine.StudyPlants);
    protected Task<IReadOnlyList<ProductionPoint>> ForecastPlantsAsync(int substation) => Task.Run(() => Engine.ForecastPlants(substation));
    protected Task<ConnectionCheck?> CheckConnectionAsync(int bus, double kw, double maxVoltage, double maxChange) =>
        Task.Run(() => Engine.CheckConnection(bus, kw, maxVoltage, maxChange));
    protected Task<IReadOnlyList<BreakerCheck>> StudyProtectionAsync(bool normal) => Task.Run(() => Engine.StudyProtection(normal));
    protected Task<FaultLocation?> LocateFaultAsync(int feeder, double amps, FaultType type) => Task.Run(() => Engine.LocateFault(feeder, amps, type));
    protected Task<PinnedFault?> PinpointFaultAsync(int feeder, double amps, FaultType type, string source, DateTime? near) =>
        Task.Run(() => Engine.PinpointFault(feeder, amps, type, source, near));
    protected double? SimulatedFaultCurrent(Fault fault, FaultType type) => Engine.SimulatedFaultCurrent(fault, type);
    protected Task<LearnedLocation> LearnLocationAsync(Microsoft.EntityFrameworkCore.IDbContextFactory<SmartGrid.Web.Data.DmsDb> factory) => SmartGrid.Web.Data.FaultFindings.LearnAsync(factory, Engine);
    protected Task<IReadOnlyList<ReserveCheck>> StudyReservesAsync() => Task.Run(Engine.StudyReserves);
    protected Task<IReadOnlyList<GroupAdvice>> ProtectionGroupsAsync() => Task.Run(Engine.ProtectionGroups);
    protected bool ProtectionGroupsAuto => Engine.ProtectionGroupsAuto;
    protected int ActiveGroup(int sw) => Engine.ActiveGroup(sw);
    protected Task<IReadOnlyList<FaultPoint>> FaultPointsAsync(int sw, bool normal) => Task.Run(() => Engine.FaultPoints(sw, normal));
    protected Task<IReadOnlyList<BreakerCheck>> TryProtectionAsync(Protection settings, bool normal) => Task.Run(() => Engine.TryProtection(settings, normal));
    protected Task<IReadOnlyList<ExpectedOverload>> StudyExpectedLoadAsync(TimeSpan horizon) => Task.Run(() => Engine.StudyExpectedLoad(horizon));
    protected Task<LossStudyResult> StudyLossesAsync(LossOptions options) => Task.Run(() => Engine.StudyLosses(options));
    protected SwitchPreview PreviewSupply(int sw, bool close) => Engine.PreviewSupply(sw, close);
    protected LoadForecast? Forecast => Engine.Forecast;
    protected double[] UsualKw(int feeder, IReadOnlyList<DateTime> times) => Engine.UsualKw(feeder, times);
    protected static string Power(double kw) => Math.Abs(kw) >= 1000 ? $"{kw / 1000:0.00} MW" : $"{kw:0} kW";
}
