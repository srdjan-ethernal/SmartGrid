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
public sealed record NetworkFile(string? Name, double? NominalKv, DiagramKind Diagram,
    IReadOnlyList<SourceRow> Sources, IReadOnlyList<StationRow> Stations, IReadOnlyList<CableRow> Cables, IReadOnlyList<SectionRow> Sections);

public sealed record SourceRow(int Row, string? Id, string? Name, double? RatedMva, double? ShortCircuitPercent, double? X, double? Y);

public sealed record StationRow(int Row, string? Id, string? Name, double? PeakKw, double PowerFactor, double? Customers,
    LoadProfile Profile, double PvKwp, double? X, double? Y);

public sealed record CableRow(int Row, string? Name, double? ROhmPerKm, double? XOhmPerKm, double? AmpacityA);

public sealed record SectionRow(int Row, string? Id, string? From, string? To, double? LengthKm, string? Cable, string? Feeder,
    SectionEnd Start, SectionEnd End);

public sealed record SectionEnd(string? Id, SwitchKind? Kind, bool Remote, bool Closed);
