using SmartGrid.Core;
using SmartGrid.Scada;

namespace SmartGrid.Web;

public enum OperatingMode
{
    Simulation,
    /// <summary>Everything as with real equipment, but the equipment is a simulator.</summary>
    Trial,
    Live,
}

/// <param name="Network">The network as imported. The engine may work with a version where fewer switches are remote.</param>
/// <param name="Map">Connection with the equipment, null in the simulation.</param>
public sealed record GridWorld(GridEngine Engine, GridModel Network, FieldMap? Map)
{
    /// <summary>Nobody may wait for a command because a plan is being calculated.</summary>
    public GridEngine Engine { get; } = InBackground(Engine);

    private static GridEngine InBackground(GridEngine engine)
    {
        engine.PlansInBackground = engine.WatchLoad = true;
        return engine;
    }

    public OperatingMode Mode => Map is null ? OperatingMode.Simulation : Map.Setup.Trial ? OperatingMode.Trial : OperatingMode.Live;
}

/// <summary>
/// Holds the running engine, which is replaced when another network or another mode is activated. Screens get the engine
/// once per session: a page opened for the old network can then never send its commands to the new one.
/// </summary>
public sealed class GridHost(GridWorld world) : Regions.IAuditLog
{
    private readonly Lock _gate = new();
    private volatile GridWorld _world = world;

    public GridWorld World => _world;
    public GridEngine Current => _world.Engine;

    /// <summary>Held while the state is being written or handed over.</summary>
    public SemaphoreSlim SaveGate { get; } = new(1, 1);

    /// <summary>Raised after another engine became active. Open pages then load again.</summary>
    public event Action? Replaced;

    /// <summary>Records an action that does not change the grid, such as signing in.</summary>
    public void Audit(string user, string text)
    {
        lock (_gate) Current.Audit(user, text);
    }

    /// <summary>Call under <see cref="SaveGate"/> after everything from the old engine has been saved.</summary>
    public void Replace(GridWorld next)
    {
        lock (_gate)
        {
            next.Engine.Adopt(Current.PrepareSave().Events);
            _world = next;
        }
        Replaced?.Invoke();
    }
}
