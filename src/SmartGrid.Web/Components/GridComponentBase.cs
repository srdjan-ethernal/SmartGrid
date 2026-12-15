using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Components;

/// <summary>Re-renders a component whenever the engine publishes a new snapshot.</summary>
public abstract class GridComponentBase : ComponentBase, IDisposable
{
    // Screens read from the engine and change it only through the console, which checks the role.
    [Inject] private GridEngine Engine { get; set; } = default!;
    [Inject] private OperatorConsole Console { get; set; } = default!;
    [CascadingParameter] private Task<AuthenticationState> Authentication { get; set; } = default!;

    protected GridModel Model => Engine.Model;
    protected string Scope => Engine.Scope;
    protected GridSnapshot S { get; private set; } = default!;
    protected ClaimsPrincipal CurrentUser { get; private set; } = new();

    /// <summary>Only decides what is shown. The console makes the real decision.</summary>
    protected bool CanOperate => Roles.Operators.Any(CurrentUser.IsInRole);
    protected bool CanSimulate => CurrentUser.IsInRole(Roles.Administrator);

    protected Task<CommandResult> OperateAsync(Func<GridEngine, string, CommandResult> command, bool offDuty = false) => Console.OperateAsync(command, offDuty);
    protected Task<CommandResult> SimulateAsync(Func<GridEngine, string, CommandResult> command) => Console.SimulateAsync(command);
    protected SwitchPreview Preview(int sw, bool close) => Engine.Preview(sw, close);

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

    protected string Kv(double pu) => double.IsNaN(pu) ? "bez napona" : $"{pu * Model.NominalKv:0.00} kV";
    protected static string Power(double kw) => Math.Abs(kw) >= 1000 ? $"{kw / 1000:0.00} MW" : $"{kw:0} kW";
}
