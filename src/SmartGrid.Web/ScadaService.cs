using SmartGrid.Scada;
using SmartGrid.Web.Data;

namespace SmartGrid.Web;

/// <param name="ReadOnly">
/// Trial run beside the existing control system: the server only watches the equipment. Set in the configuration
/// file, so that no screen can turn the control on.
/// </param>
/// <param name="Rollout">Whether the equipment is brought under control step by step, see <see cref="RolloutPolicy"/>.</param>
public sealed record ScadaOptions(bool ReadOnly, RolloutPolicy Rollout = RolloutPolicy.Equipment)
{
    public bool Gated(bool trial) => Rollout == RolloutPolicy.Always || Rollout == RolloutPolicy.Equipment && !trial;
}

/// <summary>Keeps the connection with the equipment, real or simulated, for whichever engine is running.</summary>
public sealed class ScadaService(GridHost host, GridStore store, ILogger<ScadaService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _changed = new(1);
    private volatile ScadaSession? _session;

    /// <summary>Null in the simulation and for a moment while the mode is being changed.</summary>
    public ScadaSession? Session => _session;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        host.Replaced += OnReplaced;
        GridWorld? connected = null;
        try
        {
            while (true)
            {
                await _changed.WaitAsync(stoppingToken);
                var world = host.World;
                if (world == connected) continue;
                await CloseAsync();
                connected = world;
                if (world.Map is not { } map) continue;
                // Simulated equipment starts in the positions that the system has seen last.
                _session = new ScadaSession(world.Engine, map, map.Setup.Trial ? new FieldSimulator(map, world.Engine.Snapshot.AllClosed) : null,
                    record: (command, cancel) => store.RecordCommandAsync(world, command, cancel));
                logger.LogInformation("Connecting to the equipment, mode {Mode}, {Count} connections", world.Mode, map.Config.Connections.Count);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            host.Replaced -= OnReplaced;
            await CloseAsync();
        }
    }

    private void OnReplaced() => _changed.Release();

    private async Task CloseAsync()
    {
        var old = _session;
        _session = null;
        if (old is not null) await old.DisposeAsync();
    }
}
