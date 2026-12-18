namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    private readonly bool[] _capOff;

    private bool[] CapacitorsOf(EngineState state) => [.. Model.Capacitors.Select(c => c.Switched && state.CapacitorsOff?.Contains(c.Id) == true)];

    /// <summary>Switches a capacitor bank on or off. Only in a simulation: the system has no connection to real banks yet.</summary>
    public CommandResult SwitchCapacitor(int capacitor, bool on, string user) => Command(() =>
    {
        if (IsLive) return new CommandResult(false, "Kondenzatorska baterija nije povezana sa sistemom. Uključuje se na licu mesta.");
        if (capacitor < 0 || capacitor >= Model.Capacitors.Count) return new CommandResult(false, "Nema te kondenzatorske baterije.");
        var c = Model.Capacitors[capacitor];
        if (!c.Switched) return new CommandResult(false, $"Baterija {c.Id} je stalno uključena.");
        if (_capOff[capacitor] == !on) return new CommandResult(false, on ? "Baterija je već uključena." : "Baterija je već isključena.");
        _capOff[capacitor] = !on;
        if (_topology.NodeSubstation[c.Bus] is >= 0 and var s) _unsolved?.Add(s);
        Log(user, $"Kondenzatorska baterija {c.Id} ({Model.Buses[c.Bus].Id}, {c.Kvar:N0} kvar) {(on ? "uključena" : "isključena")}", Severity.Info);
        return new CommandResult(true, on ? $"Baterija {c.Id} je uključena." : $"Baterija {c.Id} je isključena.");
    });
}
