using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SmartGrid.Core;

public enum TaskKind { CrewJob, LocateFault, FinishRepair, PlanStep, CommandTimeout, DetectFault }

/// <summary>Something that will happen at a known time. Plain data, so it survives a restart.</summary>
/// <param name="Id">Identifier of the crew job, fault or plan.</param>
/// <param name="Step">Step index, used only by plans.</param>
public sealed record ScheduledTask(DateTime Due, long Sequence, TaskKind Kind, int Id, int Step = 0);

/// <summary>Everything the engine needs to continue after a restart. Trends and events are stored separately.</summary>
public sealed record EngineState
{
    public required string ModelFingerprint { get; init; }
    public required DateTime Time { get; init; }
    public required bool Running { get; init; }
    public required int Speed { get; init; }
    public required bool AutoFlisr { get; init; }
    public required double Cloudiness { get; init; }
    public required bool[] Closed { get; init; }
    public required string?[] Tags { get; init; }
    public required int[] Taps { get; init; }
    public required bool[] TapManual { get; init; }
    public required DateTime?[] OutSince { get; init; }
    public required List<Fault> Faults { get; init; }
    public required List<CrewJob> CrewJobs { get; init; }
    public required List<Alarm> Alarms { get; init; }
    public required List<ScheduledTask> Schedule { get; init; }
    /// <summary>Only in a state saved while there was a single plan for the whole network.</summary>
    public SwitchingPlan? Plan { get; init; }
    public List<SwitchingPlan>? Plans { get; init; }
    public List<PlanRequest>? PlanRequests { get; init; }
    public int[]? MovedBy { get; init; }
    [JsonIgnore] public IReadOnlyList<SwitchingPlan> AllPlans => Plans ?? (Plan is null ? [] : [Plan]);
    public required long NextSequence { get; init; }
    public required int NextId { get; init; }
    public required double CustomerMinutes { get; init; }
    public required double EnergyNotSuppliedKwh { get; init; }
    public required long SustainedInterruptions { get; init; }
    public required long MomentaryInterruptions { get; init; }

    // Only while working with equipment.
    public bool Live { get; init; }
    public bool Trial { get; init; }
    public bool ControlEnabled { get; init; }
    public bool[]? TripHandled { get; init; }
    public double[]? LoadScale { get; init; }
    public List<PendingCommand> Pending { get; init; } = [];

    public string Network { get; init; } = "";
    public int[]? TagOrders { get; init; }
    /// <summary>Null in a state saved before outages were recorded.</summary>
    public List<Outage>? Outages { get; init; }
    /// <summary>Positions in the 110 and 35 kV network, null when the model has none.</summary>
    public bool[]? SupplyClosed { get; init; }
    public int[]? SupplyTaps { get; init; }
    /// <summary>Bans on operating in the 110 and 35 kV network.</summary>
    public string?[]? SupplyTags { get; init; }
    /// <summary>Limitations that last. By plant, so a change of the plants does not make the state unreadable.</summary>
    public List<Curtailment>? Curtailments { get; init; }
    public Dictionary<string, PlantRequest>? PlantRequests { get; init; }
    /// <summary>By station, when its inverters deliver again.</summary>
    public Dictionary<string, DateTime>? PvReturns { get; init; }
    /// <summary>Null when it is off.</summary>
    public CongestionMode? Congestion { get; init; }
    /// <summary>Null when the Volt/VAR optimization only advises.</summary>
    public VoltVarGoal? VoltVarAuto { get; init; }
    public VoltVarGoal? VoltVarGoal { get; init; }
    public DateTime? VoltVarAt { get; init; }
    /// <summary>Busbar voltage the Volt/VAR optimization set, by substation name.</summary>
    public Dictionary<string, double>? VoltVarTargets { get; init; }
    /// <summary>Earth faults being searched for, and those closed in the last week.</summary>
    public List<EarthFaultCase>? EarthFaults { get; init; }
    /// <summary>Breakers whose relay works with its second settings group.</summary>
    public List<string>? ProtectionGroup2 { get; init; }
    public bool ProtectionGroupsAuto { get; init; }
    /// <summary>Capacitor banks the dispatcher switched off, by identifier, so that a change of the network keeps them.</summary>
    public List<string>? CapacitorsOff { get; init; }

    public OpenLoadHour? OpenLoadHour { get; init; }

    /// <summary>
    /// What outages, calls and work orders belong to. Corrected versions of a simulated network share them, while
    /// records of a simulation, a trial and real work never meet.
    /// </summary>
    public string Scope => ScopeOf(Live, Trial, Network);
    public static string ScopeOf(bool live, bool trial, string network) => !live ? $"sim:{network}" : trial ? "trial" : "live";

    /// <summary>
    /// The real network has one state, whatever its model looks like, and so does the trial with simulated
    /// equipment. A pure simulation has its own state for every network.
    /// </summary>
    public string Key => KeyOf(Live, Trial, ModelFingerprint);
    public static string KeyOf(bool live, bool trial, string fingerprint) => !live ? fingerprint : trial ? "trial" : "live";

    /// <summary>Trends depend on the number of feeders, so they belong to one model in every mode.</summary>
    public string HistoryKey => Live ? $"{Key}:{ModelFingerprint}" : ModelFingerprint;

    /// <summary>
    /// Identifies the network layout. Saved positions are stored by index, so they are valid only for
    /// exactly the same set of busbars, cables and switches.
    /// </summary>
    public static string Fingerprint(GridModel model)
    {
        var text = new StringBuilder();
        foreach (var b in model.Buses) text.Append(b.Id).Append('|').Append(b.IsSource).Append('\n');
        foreach (var b in model.Branches) text.Append(b.Id).Append('\n');
        foreach (var s in model.Switches) text.Append(s.Id).Append('|').Append(s.Kind).Append('|').Append(s.Remote).Append('|').Append(s.NormallyClosed).Append('\n');
        foreach (var f in model.Feeders) text.Append(f.Id).Append('|').Append(f.HeadSwitch).Append('\n');
        // Added only when there is a supply network, so that saved states of older models stay valid.
        if (model.Supply is { } supply)
            foreach (var s in supply.Switches) text.Append("supply|").Append(s.Id).Append('|').Append(s.Kind).Append('|').Append(s.NormallyClosed).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }
}

/// <summary>One consistent batch for the store: current state plus everything not saved yet.</summary>
public sealed record SaveBatch(EngineState State, IReadOnlyList<GridEvent> Events, IReadOnlyList<HistoryPoint> History,
    IReadOnlyList<Outage> Outages)
{
    public IReadOnlyList<Curtailment> Curtailments { get; init; } = [];
    public IReadOnlyList<LoadHour> LoadHours { get; init; } = [];
    /// <summary>Identifiers of the feeders in <see cref="LoadHours"/>.</summary>
    public IReadOnlyList<string> Feeders { get; init; } = [];
}
