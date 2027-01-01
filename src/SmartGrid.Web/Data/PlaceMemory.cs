using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Source">Where it was written, and when.</param>
public sealed record KnownPlaceNote(string Key, PlaceNoteKind Kind, string Sentence, string Source, string Link, DateTime At);

/// <summary>What earlier crews have written about getting to a place and about what waits there.</summary>
public static class PlaceMemory
{
    public const int Years = 3, Shown = 6;

    /// <param name="except">The order that is being looked at; its own text is already on the page.</param>
    public static async Task<IReadOnlyList<KnownPlaceNote>> FindAsync(DmsDb db, GridEngine engine, string element, int except)
    {
        if (GridElement.Find(engine.Model, element) is not { } place) return [];
        // Whoever works on a section passes through the stations at its ends.
        var places = place.Kind switch
        {
            ElementKind.Section => [place.Id, engine.Model.Buses[engine.Model.Branches[place.Index].From].Id, engine.Model.Buses[engine.Model.Branches[place.Index].To].Id],
            _ => new List<string> { place.Id },
        };
        if (place.Kind == ElementKind.Switch && place.Id.Split('/')[0] is var station && engine.Model.Buses.Any(b => b.Id == station)) places.Add(station);
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddYears(-Years));
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Id != except && places.Contains(o.Element) && o.CreatedAt >= since && o.Status != OrderStatus.Cancelled)
            .OrderByDescending(o => o.Id).Take(200).Select(o => new { o.Id, o.Element, o.Result, o.Description, At = o.FinishedAt ?? o.CreatedAt }).ToListAsync();
        var day = DateOnly.FromDateTime(since);
        var records = await (from r in db.AssetRecords.AsNoTracking()
                             join a in db.Assets.AsNoTracking() on r.AssetId equals a.Id
                             where a.Scope == scope && places.Contains(a.Element) && r.WithdrawnBy == "" && r.Text != "" && r.Kind != AssetRecordKind.Change && r.Date >= day
                             orderby r.Id descending
                             select new { r.AssetId, a.Code, a.Element, r.Text, r.Date }).Take(200).ToListAsync();
        List<KnownPlaceNote> found = [];
        void Add(string where, string text, string source, string link, DateTime at) =>
            found.AddRange(PlaceNotes.Find(text).Select(n => new KnownPlaceNote(Key(where, n.Sentence), n.Kind, n.Sentence, where == place.Id ? source : $"{where}, {source}", link, at)));
        foreach (var o in orders)
        {
            Add(o.Element, o.Result, L($"nalog {o.Id}, {ShowDay(o.At)}"), $"/nalozi/{o.Id}", o.At);
            Add(o.Element, o.Description, L($"nalog {o.Id}, {ShowDay(o.At)}"), $"/nalozi/{o.Id}", o.At);
        }
        foreach (var r in records) Add(r.Element, r.Text, $"{r.Code}, {ShowDay(r.Date.ToDateTime(default))}", $"/oprema/{r.AssetId}", r.Date.ToDateTime(default));
        if (found.Count == 0) return [];
        var keys = found.Select(f => f.Key).Distinct().ToList();
        // A later note that says the same makes it true again.
        var gone = (await db.Proposals.AsNoTracking().Where(p => p.Scope == scope && p.Kind == "site" && keys.Contains(p.Key)).Select(p => new { p.Key, p.At }).ToListAsync()).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Max(p => p.At));
        return [.. found.Where(f => !gone.TryGetValue(f.Key, out var at) || f.At > at).GroupBy(f => f.Key).Select(g => g.MaxBy(f => f.At)!).OrderBy(f => f.Kind).ThenByDescending(f => f.At).Take(Shown)];
    }

    private static string Key(string place, string sentence) => OutageDesk.Clip($"site:{place}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PlaceNotes.Same(sentence))))[..16]}", 120);
}
