using Microsoft.AspNetCore.Components;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components;

/// <summary>A page about outages, calls or orders. It loads again whenever somebody changes any of them.</summary>
public abstract class WorkPageBase : GridComponentBase
{
    [Inject] private WorkFeed Feed { get; set; } = default!;
    private bool _disposed;

    protected bool Loaded { get; private set; }
    /// <summary>Result of the last action.</summary>
    protected string? Message { get; set; }
    protected bool Failed { get; set; }

    protected abstract Task LoadAsync();

    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();
        await LoadAsync();
        Loaded = true;
        if (!_disposed) Feed.Changed += OnFeed;
    }

    protected async Task<bool> RunAsync(Func<Task<Core.CommandResult>> action)
    {
        var result = await action();
        (Message, Failed) = (result.Message, !result.Ok);
        await LoadAsync();
        return result.Ok;
    }

    private void OnFeed() => _ = InvokeAsync(async () =>
    {
        if (_disposed) return;
        await LoadAsync();
        StateHasChanged();
    });

    public override void Dispose()
    {
        _disposed = true;
        Feed.Changed -= OnFeed;
        base.Dispose();
    }
}
