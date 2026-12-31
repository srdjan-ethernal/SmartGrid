using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>What the equipment that fails has in common, in words and as an order to look at the rest of it.</summary>
public static class CommonFaults
{
    private const int Listed = 40;

    public static async Task<IReadOnlyList<FaultPattern>> FindAsync(AssetReports reports, GridEngine engine)
    {
        var book = await reports.ReadSharedAsync(engine);
        var assets = book.Assets.Where(v => v.Asset.Status == AssetStatus.InService).ToList();
        // The length counts only where it is known for all of a kind, otherwise the ones without it would look safe.
        var measured = assets.GroupBy(v => v.Asset.Kind).Where(g => g.Key is AssetKind.Cable or AssetKind.OverheadLine && g.All(v => v.Asset.LengthKm > 0)).Select(g => g.Key).ToHashSet();
        return FaultPatterns.Find(assets.Select(v => new PatternItem(v.Asset.Id, v.Asset.Code, v.Asset.Kind, v.Asset.Manufacturer.Trim(), v.Asset.Type.Trim(), v.Asset.InstalledOn?.Year ?? v.Asset.YearMade,
            Math.Max(0, (book.Today.DayNumber - v.CountedFrom.DayNumber) / 365.25) * (measured.Contains(v.Asset.Kind) ? v.Asset.LengthKm!.Value : 1), v.Failures, v.Assessment.Customers ?? 0)));
    }

    /// <summary>As "Kabl, Kablovi Jagodina, XHE 49-A, ugrađeno 2005–2009".</summary>
    public static string Name(FaultPattern p) => string.Join(", ", new[] { p.Kind.Text(), p.Manufacturer, p.Type, p.FirstYear is null ? "" : L($"ugrađeno {p.FirstYear}–{p.LastYear}") }.Where(t => t != ""));

    public static IReadOnlyList<string> Why(FaultPattern p) =>
    [
        L($"Otkazalo je {p.Failed} od {p.Items} komada iz te grupe, a {p.OthersFailed} od {p.Others} ostalih iste vrste, za {AssetRules.FailureYears} godina."),
        p.Times is { } times ? L($"To je {times:0.0} puta češće, kad se uračuna koliko su dugo u radu.") : L("Od ostalih iste vrste nije otkazao nijedan."),
        L("Verovatnoća da je to slučajno je manja od 5%. To pokazuje gde treba gledati, ne dokazuje uzrok."),
    ];

    public static OrderInput Draft(FaultPattern p) => new()
    {
        Kind = OrderKind.Inspection, Title = OutageDesk.Clip(L($"Pregled grupe koja otkazuje: {Name(p)}"), 200),
        Description = L($"Pregledaj i izmeri komade koji još nisu otkazali, redom po broju potrošača: {string.Join(", ", p.Waiting.Take(Listed).Select(i => i.Code))}{(p.Waiting.Count > Listed ? "…" : "")}"),
    };
}
