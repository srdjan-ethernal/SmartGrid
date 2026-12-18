using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>How far a version of the network has come. The one in use is marked by <see cref="NetworkRow.Active"/>.</summary>
public enum NetworkStatus { Imported, Submitted, Returned, Approved }

public enum NetworkAction { Imported, Submitted, Returned, Approved, Activated }

/// <summary>
/// An imported network. At most one is active; without one the built-in sample runs. What was imported never
/// changes afterwards, so an approval always belongs to exactly this content.
/// </summary>
public sealed class NetworkRow
{
    /// <summary>Stands for the built-in sample wherever the id of a network is written.</summary>
    public const int Sample = 0;

    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string FileName { get; set; } = "";
    public DateTime ImportedAt { get; set; }
    public string ImportedBy { get; set; } = "";
    public int Stations { get; set; }
    public bool Active { get; set; }
    /// <summary>True once it has been active, also if it no longer is.</summary>
    public bool Used { get; set; }
    public NetworkStatus Status { get; set; }
    public string SubmittedBy { get; set; } = "";
    /// <summary>Why the network changes, in the words of whoever sent it for approval.</summary>
    public string Reason { get; set; } = "";
    /// <summary>The network that was in use when this one was sent for approval. The approval is about the difference from it.</summary>
    public int? BaseId { get; set; }
    public string ApprovedBy { get; set; } = "";
    /// <summary>Warnings found in the file, so that whoever approves sees them too.</summary>
    public string? Warnings { get; set; }
    public string Json { get; set; } = "";
}

/// <summary>What happened with the versions of the network. Rows are only ever added.</summary>
public sealed class NetworkLogRow
{
    public long Id { get; set; }
    public int NetworkId { get; set; }
    public DateTime At { get; set; }
    public string User { get; set; } = "";
    public NetworkAction Action { get; set; }
    /// <summary>For an activation: the network that was in use until then.</summary>
    public int? FromId { get; set; }
    public string Note { get; set; } = "";
}

public static class NetworkLabels
{
    public static string Text(this NetworkStatus status) => status switch
    {
        NetworkStatus.Submitted => "Čeka odobrenje",
        NetworkStatus.Returned => "Vraćena na doradu",
        NetworkStatus.Approved => "Odobrena",
        _ => "Uvezena",
    };

    public static string Text(this NetworkAction action) => action switch
    {
        NetworkAction.Submitted => "Pregledana i poslata na odobravanje",
        NetworkAction.Returned => "Vraćena na doradu",
        NetworkAction.Approved => "Odobrena",
        NetworkAction.Activated => "Puštena u rad",
        _ => "Uvezena",
    };
}

/// <summary>All differences between two versions as an Excel file, for people who check them one by one.</summary>
public static class NetworkReport
{
    public static byte[] Export(NetworkReview review)
    {
        var (a, b) = (review.Comparison.Before, review.Comparison.After);
        object?[][] totals =
        [
            ["Upoređeno sa mrežom", review.With, null],
            ["Napojnih TS", a.Substations, b.Substations], ["Izvoda", a.Feeders, b.Feeders], ["Stanica", a.Stations, b.Stations], ["Deonica", a.Sections, b.Sections],
            ["Dužina vodova (km)", Math.Round(a.LengthKm, 3), Math.Round(b.LengthKm, 3)], ["Rasklopnih aparata", a.Switches, b.Switches], ["Od toga daljinskih", a.Remote, b.Remote],
            ["Potrošača", a.Customers, b.Customers], ["Vršna snaga stanica (kW)", Math.Round(a.PeakKw, 1), Math.Round(b.PeakKw, 1)],
            [$"Najveće opterećenje deonice (%)", Round(a.MaxLoading), Round(b.MaxLoading)], ["Na deonici", a.MaxLoadingAt, b.MaxLoadingAt],
            ["Najniži napon (%)", Round(a.MinVoltage), Round(b.MinVoltage)], ["U stanici", a.MinVoltageAt, b.MinVoltageAt],
            ["Samo drugo mesto na šemi ili trasa na mapi", null, review.Comparison.Moved],
            .. review.Records.Select(r => new object?[] { "Zapisi bez elementa", null, r }),
        ];
        var changes = review.Comparison.Changes.SelectMany(c => c.Fields.DefaultIfEmpty(new("", "", "")).Select(f =>
            new object?[] { c.Group.Text(), c.Id, c.Name, c.Kind.Text(), c.Important ? "Da" : "Ne", f.Name, f.Old, f.New }));
        return ExcelTables.Export(new("Ukupno", ["Podatak", "Sada", "Nova verzija"], totals),
            new("Izmene", ["Vrsta", "Oznaka", "Naziv", "Izmena", "Važno za rad", "Podatak", "Sada", "Novo"], changes));
    }

    private static object? Round(double? value) => value is { } v ? Math.Round(v, 1) : null;
}
