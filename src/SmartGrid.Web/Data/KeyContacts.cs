using Microsoft.EntityFrameworkCore;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

public enum ContactKind { Outage, Restored }

/// <summary>
/// The dispatcher told an important customer about an outage, or that the supply is back. The name is kept as it was,
/// because the list of important customers is imported again from time to time.
/// </summary>
public sealed class KeyContactRow
{
    public int Id { get; set; }
    public int OutageId { get; set; }
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public ContactKind Kind { get; set; }
    public DateTime At { get; set; }
    public string By { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <param name="Dark">Its station is still without supply in this outage.</param>
/// <param name="Back">When the supply came back to its station, if it has.</param>
public sealed record KeyCustomerInOutage(KeyCustomerRow Customer, string StationName, bool Dark, DateTime From, DateTime? Back, KeyContactRow? Told, KeyContactRow? ToldBack)
{
    /// <summary>Has to be called: told neither of the outage while it lasts, nor of the return once it is over.</summary>
    public bool Waiting => Dark ? Told is null : Told is not null && ToldBack is null;
}

/// <summary>Important customers caught in an outage, and whom the dispatcher has told.</summary>
public static class KeyContacts
{
    public const int MaxNote = 300;

    public static async Task<IReadOnlyList<KeyCustomerInOutage>> OfAsync(DmsDb db, OutageRow outage, CancellationToken cancel = default)
    {
        var stations = outage.Stations.Select(s => s.Station).Distinct().ToList();
        if (stations.Count == 0) return [];
        var customers = await db.KeyCustomers.AsNoTracking().Where(k => stations.Contains(k.Station)).ToListAsync(cancel);
        if (customers.Count == 0) return [];
        var contacts = await db.KeyContacts.AsNoTracking().Where(c => c.OutageId == outage.Id).OrderBy(c => c.At).ToListAsync(cancel);
        return [.. customers.Select(k =>
        {
            var rows = outage.Stations.Where(s => s.Station == k.Station).ToList();
            var dark = rows.Any(s => s.To is null);
            KeyContactRow? Last(ContactKind kind) => contacts.LastOrDefault(c => c.Kind == kind && c.Station == k.Station && c.Name == k.Name);
            return new KeyCustomerInOutage(k, rows[0].Name, dark, rows.Min(s => s.From), dark ? null : rows.Max(s => s.To), Last(ContactKind.Outage), Last(ContactKind.Restored));
        }).OrderByDescending(c => c.Dark).ThenBy(c => c.Customer.Kind).ThenBy(c => c.Customer.Name)];
    }

    /// <summary>Unplanned outages that go on with important customers in the dark whom nobody has told yet.</summary>
    /// <remarks>Planned outages have their notice before the work.</remarks>
    public static async Task<IReadOnlyList<UntoldOutage>> UntoldAsync(DmsDb db, IEnumerable<OutageRow> running, CancellationToken cancel = default)
    {
        var outages = running.Where(o => o.EndedAt is null && !StuckWork.IsPlanned(o)).ToList();
        if (outages.Count == 0) return [];
        var dark = outages.SelectMany(o => o.Stations.Where(s => s.To is null).Select(s => s.Station)).Distinct().ToList();
        var customers = await db.KeyCustomers.AsNoTracking().Where(k => dark.Contains(k.Station)).ToListAsync(cancel);
        if (customers.Count == 0) return [];
        var ids = outages.Select(o => o.Id).ToList();
        var told = (await db.KeyContacts.AsNoTracking().Where(c => ids.Contains(c.OutageId) && c.Kind == ContactKind.Outage)
            .Select(c => new { c.OutageId, c.Station, c.Name }).ToListAsync(cancel)).Select(c => (c.OutageId, c.Station, c.Name)).ToHashSet();
        var untold = new List<UntoldOutage>();
        foreach (var o in outages)
        {
            var rows = o.Stations.Where(s => s.To is null).ToList();
            var waiting = customers.Where(k => rows.Any(s => s.Station == k.Station) && !told.Contains((o.Id, k.Station, k.Name))).ToList();
            if (waiting.Count > 0) untold.Add(new(o.Id, waiting.Count, rows.Where(s => waiting.Any(k => k.Station == s.Station)).Min(s => s.From)));
        }
        return untold;
    }

    public static string Text(ContactKind kind) => kind == ContactKind.Outage ? L("obavešten o prekidu") : L("obavešten da je napajanje vraćeno");
}
