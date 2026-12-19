using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web;

/// <summary>Replaces the running engine. Either everything changes, also in the database, or nothing does.</summary>
public sealed class GridHandover(GridHost host, GridStore store, ILogger<GridHandover> logger)
{
    /// <param name="build">Makes the next world from the present one, whose engine is already stopped, or says why it is not possible.</param>
    /// <param name="record">Writes the choice that has to be repeated at the next start.</param>
    public async Task<CommandResult> RunAsync(Func<GridWorld, (GridWorld? Next, string? Refusal)> build, Func<DmsDb, Task> record, string success)
    {
        await host.SaveGate.WaitAsync();
        var current = host.World;
        try
        {
            current.Engine.Retire();
            var (next, refusal) = await Task.Run(() => build(current));
            if (next is null)
            {
                current.Engine.Resume();
                return new(false, refusal!);
            }
            await store.SaveHandoverAsync(current.Engine, next.Engine, record);
            store.ApplyRollout(next);
            host.Replace(next);
            return new(true, success);
        }
        catch (Exception ex)
        {
            current.Engine.Resume();
            logger.LogError(ex, "Replacing the running engine failed");
            return new(false, L("Promena nije uspela. Sistem i dalje radi kao pre."));
        }
        finally
        {
            host.SaveGate.Release();
        }
    }
}
