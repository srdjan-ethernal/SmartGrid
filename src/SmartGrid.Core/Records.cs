namespace SmartGrid.Core;

public enum Severity { Info, Warning, Critical }

public enum FaultStage { Suspected, Located, UnderRepair }

/// <param name="Branch">Where the fault really is. Operators may see it only once <see cref="Located"/> is true.</param>
/// <remarks>With real equipment the place is unknown until a crew finds it, and <see cref="Branch"/> is then -1.</remarks>
public sealed record Fault(int Id, int Branch, DateTime OccurredAt, int TrippedBreaker,
    IReadOnlyList<int> Indicators, HashSet<int> Nodes, FaultStage Stage, DateTime? RepairDueAt = null)
{
    public bool Located => Stage != FaultStage.Suspected;
    /// <summary>False when the indicators contradict each other. Nothing is then done without an operator.</summary>
    public bool Clear { get; init; } = true;
    /// <summary>The node of the suspected section right behind the last switch that saw the fault current; -1 when not known.</summary>
    public int Entry { get; init; } = -1;
}

public sealed record Alarm(string Key, Severity Severity, string Text, DateTime RaisedAt, DateTime? ClearedAt, bool Acknowledged)
{
    public bool Active => ClearedAt is null;
}

/// <param name="Time">Time in the grid, which may be simulated.</param>
/// <param name="RecordedAt">Real time at which the entry was made.</param>
public sealed record GridEvent(DateTime Time, string Source, string Text, Severity Severity, DateTime RecordedAt);

/// <param name="PlanId">The plan that asked for it, 0 when an operator did.</param>
/// <param name="Standby">The crew only takes its place at the switch. The plan interrupts supply once it is there.</param>
/// <param name="ReportedBy">The crew member who reported from the phone that it was done. The dispatcher still confirms it.</param>
public sealed record CrewJob(int Id, int Switch, bool Close, DateTime DueAt, string RequestedBy, int PlanId = 0, int Step = 0, bool Standby = false,
    string ReportedBy = "", DateTime? ReportedAt = null);

public sealed record HistoryPoint(DateTime Time, double DemandKw, double PvKw, double SupplyKw, double LossesKw,
    double MinVoltagePu, double MaxVoltagePu, double[] FeederKw)
{
    /// <summary>Losses in the cables of each feeder, as the network stood then. Empty in points recorded before they were kept.</summary>
    public double[] FeederLossesKw { get; init; } = [];
}

/// <summary>Reliability figures since the simulation started. Interruptions up to 3 minutes count as momentary.</summary>
public sealed record Reliability(int TotalCustomers, double CustomerMinutes, long SustainedInterruptions,
    long MomentaryInterruptions, double EnergyNotSuppliedKwh)
{
    private double PerCustomer(double value) => TotalCustomers == 0 ? 0 : value / TotalCustomers;

    public double Saidi => PerCustomer(CustomerMinutes);
    public double Saifi => PerCustomer(SustainedInterruptions);
    public double Maifi => PerCustomer(MomentaryInterruptions);
    public double Caidi => SustainedInterruptions == 0 ? 0 : CustomerMinutes / SustainedInterruptions;
}

public sealed record CommandResult(bool Ok, string Message);

/// <param name="CustomersLost">Customers that lose supply because of this operation.</param>
/// <param name="Warning">Allowed, but whoever decides has to know it.</param>
public sealed record SwitchPreview(bool Allowed, string? Reason, int CustomersLost, int CustomersGained, string? Warning = null);

/// <summary>Immutable picture of the whole system after one calculation cycle.</summary>
public sealed record GridSnapshot(
    DateTime Time, bool Running, int Speed, bool AutoFlisr,
    bool[] Closed, string?[] Tags, int[] Taps, bool[] TapManual,
    Topology Topology, PowerFlowResult Flow, double[] DemandKw, double[] PvKw, double Cloudiness,
    IReadOnlyList<Fault> Faults, IReadOnlyList<SwitchingPlan> Plans, IReadOnlyList<CrewJob> CrewJobs,
    IReadOnlyList<Alarm> Alarms, IReadOnlyList<GridEvent> Events,
    IReadOnlyList<HistoryPoint> History, Reliability Reliability, int CustomersOut, bool IsNormalState)
{
    /// <summary>The plan made last, whatever became of it.</summary>
    public SwitchingPlan? Plan => Plans.Count == 0 ? null : Plans[^1];

    /// <summary>Plans that are being calculated.</summary>
    public int PlansPending { get; init; }

    /// <summary>Null in the simulation.</summary>
    public LiveStatus? Live { get; init; }

    /// <summary>Null everywhere except in an exercise.</summary>
    public TrainingStatus? Training { get; init; }

    /// <summary>Operated from the control room. Otherwise somebody has to go there.</summary>
    public bool IsRemote(Switch s) => s.Remote && Training?.NoRemote.Contains(s.Index) != true;

    /// <summary>Outages that last, and finished ones whose fault is not repaired yet.</summary>
    public IReadOnlyList<Outage> Outages { get; init; } = [];

    /// <summary>The work order that owns the ban on a switch, 0 when there is none.</summary>
    public int[] TagOrders { get; init; } = [];

    /// <summary>By plant.</summary>
    public IReadOnlyList<PlantStatus> Plants { get; init; } = [];

    /// <summary>What will be past its limits in the next 4 hours if nothing is switched. Empty while nobody watches it, see <see cref="GridEngine.WatchLoad"/>.</summary>
    public IReadOnlyList<ExpectedOverload> Expected { get; init; } = [];

    /// <summary>Null when the model has no supply network.</summary>
    public SupplyView? Supply { get; init; }

    /// <summary>Buses without supply from the network that a battery supplies as an island, with the name of the battery.</summary>
    public IReadOnlyDictionary<int, string> Islanded { get; init; } = new Dictionary<int, string>();

    /// <summary>By fault, where the current and the indicators place it, see <see cref="FaultPinpoint"/>.</summary>
    public IReadOnlyDictionary<int, PinnedFault> FaultPlaces { get; init; } = new Dictionary<int, PinnedFault>();

    /// <summary>Has voltage, from the network or from an island.</summary>
    public bool Supplied(int node) => Topology.IsLive(node) || Islanded.ContainsKey(node);

    /// <summary>Per capacitor bank of the model, true when it is switched off.</summary>
    public bool[] CapacitorsOff { get; init; } = [];

    /// <summary>Position, also in the supply network. See <see cref="GridModel.SupplySwitchNumber"/>.</summary>
    public bool IsClosed(int sw) => sw < Closed.Length ? Closed[sw] : Supply!.Closed[sw - Closed.Length];
    /// <summary>Ban on operating, also in the supply network.</summary>
    public string? Tag(int sw) => sw < Closed.Length ? Tags[sw] : Supply!.Tags[sw - Closed.Length];
    /// <summary>Positions of both networks, by switch number.</summary>
    public bool[] AllClosed => Supply is null ? Closed : [.. Closed, .. Supply.Closed];

    /// <summary>Measured current when there is one, otherwise the calculated one.</summary>
    public double CurrentA(int branch) => Live?.CurrentA[branch] ?? Flow.CurrentA[branch];
    public double LoadingPercent(GridModel model, int branch) => CurrentA(branch) / model.Branches[branch].Cable.AmpacityA * 100;
}
