namespace SmartGrid.Core;

/// <summary>What is wired to the real (or trial) equipment. Arrays are indexed by switch.</summary>
/// <param name="Trial">The equipment is a simulator. Its state never mixes with the state of the real network.</param>
/// <param name="Telemetered">The position is reported by the equipment.</param>
/// <param name="Indicator">The switch reports the passage of fault current.</param>
/// <param name="Trip">The breaker reports a trip by its protection.</param>
/// <param name="Reclosing">How long to wait after a trip, so that automatic reclosing can finish.</param>
/// <param name="CommandTimeout">How long the new position may take to arrive after a command.</param>
/// <param name="ReadOnly">
/// Trial run beside the existing system: the system only watches the equipment and can never operate it.
/// Set by the configuration of the server, not from the screens.
/// </param>
public sealed record LiveSetup(bool Trial, bool[] Telemetered, bool[] Indicator, bool[] Trip, TimeSpan Reclosing, TimeSpan CommandTimeout,
    bool ReadOnly = false)
{
    /// <summary>Nothing connected. Used only to read a state saved with an older network.</summary>
    public static LiveSetup Disconnected(GridModel model, bool trial) =>
        new(trial, new bool[model.Switches.Count], new bool[model.Switches.Count], new bool[model.Switches.Count], TimeSpan.Zero, TimeSpan.Zero);
}

public enum PositionQuality
{
    /// <summary>Nothing reports this position, people keep it up to date.</summary>
    Entered,
    Good,
    /// <summary>The equipment should report it, but the last message is missing or marked as doubtful.</summary>
    Unknown,
}

public enum SignalKind { Position, Command, Trip, Indicator, Current, Power, Voltage }

/// <param name="Element">Index of a switch, of a section for current, of a feeder for power, of a busbar for voltage.</param>
/// <param name="Value">1 is closed or active. Current in A, power in kW, voltage in kV.</param>
/// <param name="Good">False when the value is missing or doubtful. The last known one is then kept, but not trusted.</param>
public readonly record struct FieldValue(SignalKind Kind, int Element, double Value, bool Good, DateTime? DeviceTime = null);

/// <summary>A command that was sent and whose result has not been reported yet.</summary>
public sealed record PendingCommand(int Id, int Switch, bool Close, DateTime SentAt, string User, int PlanId = 0, int Step = 0);

public sealed record LinkState(string Name, bool Connected, DateTime Since, string? Reason);

/// <summary>The part of a snapshot that exists only while the system works with equipment.</summary>
/// <param name="Failures">Why the last command for a switch was not carried out. Gone with the next command or a change of position.</param>
/// <param name="Undecided">Breakers that tripped a moment ago. It is not known yet whether the fault is permanent.</param>
public sealed record LiveStatus(bool Trial, bool ControlEnabled, PositionQuality[] Positions, IReadOnlyList<PendingCommand> Pending,
    IReadOnlyList<LinkState> Links, double?[] CurrentA, double?[] FeederKw, double?[] BusKv, IReadOnlyList<int> Undecided,
    IReadOnlyDictionary<int, string> Failures)
{
    /// <summary>See <see cref="LiveSetup.ReadOnly"/>.</summary>
    public bool ReadOnly { get; init; }
}
