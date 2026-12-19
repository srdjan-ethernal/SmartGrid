namespace SmartGrid.Core;

/// <summary>What is wired to the real (or trial) equipment. Arrays are indexed by switch number, see <see cref="GridModel.SupplySwitchNumber"/>.</summary>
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
/// <param name="Gated">
/// The equipment is brought under control step by step, see <see cref="Rollout"/>. Until the server says what is
/// allowed, nothing is.
/// </param>
public sealed record LiveSetup(bool Trial, bool[] Telemetered, bool[] Indicator, bool[] Trip, TimeSpan Reclosing, TimeSpan CommandTimeout,
    bool ReadOnly = false, bool Gated = false)
{
    /// <summary>Nothing connected. Used only to read a state saved with an older network.</summary>
    public static LiveSetup Disconnected(GridModel model, bool trial) =>
        new(trial, new bool[model.SwitchCount], new bool[model.SwitchCount], new bool[model.SwitchCount], TimeSpan.Zero, TimeSpan.Zero);

    /// <summary>Nothing is connected where nothing is said, for example in the whole supply network.</summary>
    internal LiveSetup For(GridModel model)
    {
        return this with { Telemetered = Full(Telemetered), Indicator = Full(Indicator), Trip = Full(Trip) };

        bool[] Full(bool[] flags)
        {
            var all = new bool[model.SwitchCount];
            flags.CopyTo(all, 0);
            return all;
        }
    }
}

/// <summary>
/// How far the equipment has been brought under control. The server keeps it from its records: a trial run whose
/// condition was met, switches whose commands were tested with a crew on site, and the acceptance of the region.
/// </summary>
/// <param name="ControlRefusal">Why the control cannot be turned on. Null when it can.</param>
/// <param name="Commissioned">
/// Switches whose command was tested in both directions. Others are operated by crews, also in plans, although the
/// equipment could take a command.
/// </param>
/// <param name="AutomaticRefusal">Why FLISR cannot run by itself. Null when it can.</param>
public sealed record Rollout(string? ControlRefusal, bool[] Commissioned, string? AutomaticRefusal)
{
    public static string Checking => L("Uslovi za upravljanje se još proveravaju.");

    public static Rollout Closed(int switches) => new(Checking, new bool[switches], Checking);
}

public enum CommissioningOutcome { Sent, Confirmed, Failed }

/// <summary>A command sent to test a switch with a crew on site, before the switch is commissioned.</summary>
public sealed record CommissioningTest(int Switch, bool Close, int Command, DateTime SentAt, string User, string Crew,
    CommissioningOutcome Outcome = CommissioningOutcome.Sent, string? Reason = null);

public enum PositionQuality
{
    /// <summary>Nothing reports this position, people keep it up to date.</summary>
    Entered,
    Good,
    /// <summary>The equipment should report it, but the last message is missing or marked as doubtful.</summary>
    Unknown,
}

public enum SignalKind { Position, Command, Trip, Indicator, Current, Power, Voltage, Plant }

public static class SignalKinds
{
    /// <summary>A number, not a state.</summary>
    public static bool IsMeasured(this SignalKind kind) => kind is SignalKind.Current or SignalKind.Power or SignalKind.Voltage or SignalKind.Plant;
}

/// <param name="Element">
/// Number of a switch, of a section for current, of a feeder for power, of a busbar for voltage, of a plant for its power.
/// The supply network is numbered after the medium-voltage one, see <see cref="GridModel.SupplySwitchNumber"/>.
/// </param>
/// <param name="Value">1 is closed or active. Current in A, power in kW, voltage in kV.</param>
/// <param name="Good">False when the value is missing or doubtful. The last known one is then kept, but not trusted.</param>
public readonly record struct FieldValue(SignalKind Kind, int Element, double Value, bool Good, DateTime? DeviceTime = null);

/// <summary>A command that was sent and whose result has not been reported yet.</summary>
/// <param name="Switch">Number of the switch in either network, see <see cref="GridModel.SupplySwitchNumber"/>.</param>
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
    /// <summary>Null when the equipment is not brought under control step by step.</summary>
    public Rollout? Rollout { get; init; }
    /// <summary>Tests of commands, by switch, until the dispatcher records their outcome.</summary>
    public IReadOnlyDictionary<int, CommissioningTest> Tests { get; init; } = new Dictionary<int, CommissioningTest>();
}
