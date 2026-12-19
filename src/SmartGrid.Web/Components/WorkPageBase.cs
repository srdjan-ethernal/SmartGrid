using Microsoft.AspNetCore.Components;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components;

/// <summary>A page about outages, calls, orders or equipment. It loads again whenever somebody changes any of them.</summary>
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
        try
        {
            await LoadAsync();
            Loaded = true;
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            // The page stays at "loading" and the bar on top says why. Watching the network goes on meanwhile.
            if (RendererInfo.IsInteractive) _ = RetryAsync();
        }
        if (!_disposed) Feed.Changed += OnFeed;
    }

    private async Task RetryAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (!_disposed && !Loaded && await timer.WaitForNextTickAsync())
            await InvokeAsync(async () =>
            {
                if (_disposed || Loaded) return;
                try
                {
                    await LoadAsync();
                    Loaded = true;
                    StateHasChanged();
                }
                catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex)) { }
            });
    }

    protected async Task<bool> RunAsync(Func<Task<Core.CommandResult>> action)
    {
        try
        {
            var result = await action();
            (Message, Failed) = (result.Message, !result.Ok);
            await LoadAsync();
            return result.Ok;
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            (Message, Failed) = (L("Baza ne odgovara. Izmena možda nije sačuvana, proveri kada se vrati."), true);
            return false;
        }
    }

    protected Task<bool> RunAsync(Func<Task<AssetResult>> action) => RunAsync(async () =>
    {
        var result = await action();
        return new Core.CommandResult(result.Ok, result.Message);
    });

    private void OnFeed() => _ = InvokeAsync(async () =>
    {
        if (_disposed) return;
        try
        {
            await LoadAsync();
            Loaded = true;
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            return; // what is on the screen stays until the next change
        }
        StateHasChanged();
    });

    public override void Dispose()
    {
        _disposed = true;
        Feed.Changed -= OnFeed;
        base.Dispose();
    }
}
