using SmartGrid.Core;

namespace SmartGrid.Import;

public enum MessageLevel { Error, Warning }

/// <param name="Place">Sheet and row, or a name in the network, so that the problem can be found in the file.</param>
public sealed record ImportMessage(MessageLevel Level, string Place, string Text);

/// <summary>Result of reading a file. The model exists only when there are no errors.</summary>
public sealed record ImportResult(GridModel? Model, IReadOnlyList<ImportMessage> Messages)
{
    public IEnumerable<ImportMessage> Errors => Messages.Where(m => m.Level == MessageLevel.Error);
    public IEnumerable<ImportMessage> Warnings => Messages.Where(m => m.Level == MessageLevel.Warning);
}

/// <summary>Rows as they are in the file. A value that is missing or unreadable is null.</summary>
/// <param name="Couplers">Bus couplers, in the medium-voltage network or in the supply network.</param>
/// <param name="Supply">The 110 and 35 kV network, null when the file has none.</param>
/// <param name="LowFeeders">The low-voltage network, null when the file has none.</param>
/// <param name="Plants">Solar plants with a name, null when the file has none.</param>
/// <param name="Protections">Settings of circuit breakers, null when the file has none.</param>
/// <param name="Routes">Points where sections turn on the map, null when the file has none.</param>
public sealed record NetworkFile(string? Name, double? NominalKv, DiagramKind Diagram,
    IReadOnlyList<SourceRow> Sources, IReadOnlyList<StationRow> Stations, IReadOnlyList<CableRow> Cables, IReadOnlyList<SectionRow> Sections,
    IReadOnlyList<CouplerRow>? Couplers = null, SupplyFile? Supply = null, IReadOnlyList<LowFeederRow>? LowFeeders = null,
    IReadOnlyList<PlantRow>? Plants = null, IReadOnlyList<ProtectionRow>? Protections = null, IReadOnlyList<RouteRow>? Routes = null)
{
    /// <summary>Capacitor banks, null when the file has none.</summary>
    public IReadOnlyList<CapacitorRow>? Capacitors { get; init; }
    /// <summary>Line voltage regulators, null when the file has none.</summary>
    public IReadOnlyList<RegulatorRow>? Regulators { get; init; }

    /// <summary>Places on the map, east and north: the coordinates of a geographic diagram, otherwise their own.</summary>
    public IEnumerable<(double? X, double? Y)> MapPlaces => Diagram == DiagramKind.Geographic
        ? Sources.Select(s => (s.X, s.Y)).Concat(Stations.Select(s => (s.X, s.Y)))
        : Sources.Select(s => (s.MapX, s.MapY)).Concat(Stations.Select(s => (s.MapX, s.MapY)));
}

/// <summary>A point where a section turns, east and north like the places of its stations.</summary>
/// <param name="Number">Order of the point from the start of the section, null to take the order of the rows.</param>
public sealed record RouteRow(int Row, string? Section, double? Number, double? X, double? Y);

public sealed record ProtectionRow(int Row, string? Breaker, double? PickupA, double? TimeS, double? HighA, double? HighTimeS, double? BreakingKa)
{
    /// <summary>The second settings group, empty when the relay has only one.</summary>
    public double? PickupA2 { get; init; }
    public double? TimeS2 { get; init; }
    public double? HighA2 { get; init; }
    public double? HighTimeS2 { get; init; }
}

/// <param name="Switched">Null when the cell is empty: a fixed bank.</param>
public sealed record CapacitorRow(int Row, string? Id, string? Station, double? Kvar, bool? Switched);

/// <param name="TargetPercent">Voltage it holds after itself, null for 100%.</param>
public sealed record RegulatorRow(int Row, string? Id, string? Section, double? TargetPercent, double? RangePercent, double? Steps);

/// <param name="Kw">The most it may deliver, null when it is the same as the installed power.</param>
public sealed record PlantRow(int Row, string? Id, string? Name, string? Station, double? Kwp, double? Kw);

/// <summary>A 0.4 kV feeder of a station.</summary>
public sealed record LowFeederRow(int Row, string? Station, string? Id, string? Name, double? FuseA);

/// <param name="Kv">Voltage of the medium-voltage busbar, null for the voltage of the network.</param>
/// <param name="SupplyBus">Busbar of the supply network that feeds the transformer, null for an ideal source.</param>
/// <param name="MapX">Place on the map when the diagram is not geographic, see <see cref="Bus.MapX"/>.</param>
public sealed record SourceRow(int Row, string? Id, string? Name, double? RatedMva, double? ShortCircuitPercent, double? X, double? Y,
    double? Kv = null, string? SupplyBus = null, SectionEnd? SupplyEnd = null, double? SupplyMva = null, double? MapX = null, double? MapY = null);

/// <param name="Kv">Null takes the voltage of the substation that supplies the station in the normal state.</param>
/// <param name="MapX">Place on the map when the diagram is not geographic, see <see cref="Bus.MapX"/>.</param>
public sealed record StationRow(int Row, string? Id, string? Name, double? PeakKw, double PowerFactor, double? Customers,
    LoadProfile Profile, double PvKwp, double? X, double? Y, double? Kv = null, double? MapX = null, double? MapY = null);

public sealed record CableRow(int Row, string? Name, double? ROhmPerKm, double? XOhmPerKm, double? AmpacityA, double? ShortTimeKa = null);

public sealed record SectionRow(int Row, string? Id, string? From, string? To, double? LengthKm, string? Cable, string? Feeder,
    SectionEnd Start, SectionEnd End);

public sealed record SectionEnd(string? Id, SwitchKind? Kind, bool Remote, bool Closed);

/// <param name="From">A substation, a station or a busbar of the supply network; the apparatus is at this end.</param>
public sealed record CouplerRow(int Row, string? Id, string? From, string? To, double? RatedA, SectionEnd End);

public sealed record SupplyFile(IReadOnlyList<SupplyBusRow> Buses, IReadOnlyList<SupplyLineRow> Lines,
    IReadOnlyList<SupplyTransformerRow> Transformers, IReadOnlyList<InfeedRow> Infeeds);

/// <param name="X">Order on the diagram of this network, see <see cref="SupplyBus.X"/>.</param>
/// <param name="MapX">Place on the map, null to take the place of the substation it feeds or of its station.</param>
public sealed record SupplyBusRow(int Row, string? Id, string? Name, string? Station, double? Kv, double? X, double? Y, double? MapX = null, double? MapY = null);

public sealed record SupplyLineRow(int Row, string? Id, string? From, string? To, double? ROhm, double? XOhm, double BMicroS, double? RatedA,
    SectionEnd Start, SectionEnd End);

/// <param name="Positions">Number of tap positions on each side of the middle one.</param>
/// <param name="TargetPercent">Voltage the automatic regulator holds on the low-voltage side, null without one.</param>
public sealed record SupplyTransformerRow(int Row, string? Id, string? High, string? Low, double? RatedMva, double? UkPercent,
    double StepPercent, double Positions, double? TargetPercent, SectionEnd HighEnd, SectionEnd LowEnd);

public sealed record InfeedRow(int Row, string? Id, string? Name, string? Bus, double VoltagePercent, double? ShortCircuitMva);
