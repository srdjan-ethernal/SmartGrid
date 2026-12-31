using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Source">Where it stands: an order, a note for the next shift, or the closing of a call.</param>
/// <param name="Place">Identifier of the place, empty when it is not known.</param>
/// <param name="Follows">The order it was written in, or null.</param>
public sealed record OpenPromise(string Key, string Source, string Link, string Sentence, DateTime Written, DateOnly Due, string Place, int? Follows);

/// <summary>
/// What crews and dispatchers have written that will be done on a day, and nobody has opened an order for it. It is shown from the day
/// before, and forgotten a month after it.
/// </summary>
public static class PromiseBook
{
    public const int Days = 60, Overdue = 30;

    public static async Task<IReadOnlyList<OpenPromise>> OpenAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-Days);
        var orders = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.Result != "" && o.FinishedAt >= since)
            .Select(o => new { o.Id, o.Element, o.Result, At = o.FinishedAt!.Value }).ToListAsync();
        var calls = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ClosedAt >= since && c.Resolution != "").Select(c => new { c.Id, c.Station, c.Resolution, At = c.ClosedAt!.Value }).ToListAsync();
        // Notes are written by the clock on the wall; a simulation may have its own time.
        var shift = now - GridStore.Now;
        var from = since - shift;
        var notes = await db.Handovers.AsNoTracking().Where(h => h.Scope == scope && h.Note != "" && h.WithdrawnAt == null && h.WrittenAt >= from).Select(h => new { h.Id, h.Note, h.WrittenAt }).ToListAsync();

        List<OpenPromise> found = [];
        void Add(string key, string source, string link, string text, DateTime at, string place, int? order) =>
            found.AddRange(Promises.Find(text, at).Select((p, i) => new OpenPromise($"promise:{key}{(i == 0 ? "" : "." + i)}", source, link, p.Sentence, at, p.Due, place, order)));
        foreach (var o in orders) Add($"o{o.Id}", L($"nalog {o.Id}"), $"/nalozi/{o.Id}", o.Result, o.At, o.Element, o.Id);
        foreach (var c in calls) Add($"c{c.Id}", L($"prijava {c.Id}"), "/prijave", c.Resolution, c.At, c.Station, null);
        foreach (var h in notes) Add($"h{h.Id}", L("napomena za smenu"), "/smena", h.Note, h.WrittenAt + shift, "", null);

        var today = DateOnly.FromDateTime(now);
        var due = found.Where(p => p.Due <= today.AddDays(1) && p.Due >= today.AddDays(-Overdue))
            .Select(p => p.Place != "" ? p : p with { Place = OrderDraftReader.Read(p.Sentence, p.Written, engine.Model).Place }).ToList();
        if (due.Count == 0) return due;
        // Anything opened there since then, or still open, is taken as kept.
        var places = due.Select(p => p.Place).Where(p => p != "").Distinct().ToList();
        var later = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && places.Contains(o.Element) && o.Status != OrderStatus.Cancelled).Select(o => new { o.Id, o.Element, o.CreatedAt, o.Status }).ToListAsync()).ToLookup(o => o.Element);
        return [.. due.Where(p => p.Place == "" || !later[p.Place].Any(o => o.Id != p.Follows && (o.CreatedAt >= p.Written || o.Status != OrderStatus.Done)))
            // The next shift often copies the same sentence.
            .GroupBy(p => (LanguageTasks.Plain(p.Sentence), p.Place)).Select(g => g.OrderBy(p => p.Written).First()).OrderBy(p => p.Due)];
    }
}
