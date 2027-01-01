using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <param name="Since">When it was set according to the journal, null when that is not known.</param>
/// <param name="Closed">An order its text names, which is closed by now.</param>
public sealed record OldBan(string Switch, string Text, DateTime? Since, string By, (int Id, DateTime At)? Closed);

/// <summary>Bans that somebody set by hand and nobody has lifted, although nothing at that place needs them any more.</summary>
public static partial class OldBans
{
    public const int AfterDays = 3;

    public static async Task<IReadOnlyList<OldBan>> FindAsync(DmsDb db, GridEngine engine, OperatingMode mode)
    {
        var (s, model) = (engine.Snapshot, engine.Model);
        if (s.Training is not null) return [];
        var (scope, now) = (engine.Scope, s.Time);
        // A ban that belongs to an order is lifted with the order.
        List<(string Id, int Index, string Text)> held = [];
        foreach (var x in model.Switches) if (s.Tags[x.Index] is { } own && s.TagOrders[x.Index] == 0) held.Add((x.Id, x.Index, own));
        if (model.Supply is { } supply && s.Supply is { } high)
            for (var i = 0; i < supply.Switches.Count; i++) if (high.Tags[i] is { } own) held.Add((supply.Switches[i].Id, -1, own));
        if (held.Count == 0) return [];
        var active = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => o.Element).Distinct().ToListAsync());
        var needed = active.Select(e => GridElement.Find(model, e)).OfType<GridElement>().SelectMany(e => e.Kind == ElementKind.Switch ? [e.Index] : e.Boundary(model)).ToHashSet();
        List<OldBan> found = [];
        foreach (var (id, index, text) in held)
        {
            if (needed.Contains(index) || active.Contains(id)) continue;
            // The text of the ban stands at the end of the entry, in whatever language it was written.
            var ending = $": {text}";
            var entry = await db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Time <= now && e.Text.Contains(id) && e.Text.EndsWith(ending)).OrderByDescending(e => e.Id).Select(e => new { e.Time, e.Source }).FirstOrDefaultAsync();
            if (entry is not null && (now - entry.Time).TotalDays < AfterDays) continue;
            List<int> numbers = [];
            foreach (Match m in Number().Matches(text)) if (int.TryParse(m.Groups[1].Value, out var number)) numbers.Add(number);
            var named = numbers.Count == 0 ? [] : await db.Orders.AsNoTracking().Where(o => numbers.Contains(o.Id) && o.Scope == scope).OrderBy(o => o.Id).ToListAsync();
            // It names work that is still going on, somewhere else.
            if (named.Any(o => o.IsActive)) continue;
            var last = named.LastOrDefault(o => o.FinishedAt is not null);
            found.Add(new(id, text, entry?.Time, entry?.Source ?? "", last is null ? null : (last.Id, last.FinishedAt!.Value)));
        }
        return [.. found.OrderByDescending(b => b.Closed is not null).ThenBy(b => b.Since ?? DateTime.MinValue)];
    }

    public static IReadOnlyList<string> Why(OldBan b)
    {
        List<string> why = [L($"Na zabrani piše: „{b.Text}“.")];
        why.Add(b.Since is { } since ? L($"Postavljena je {Labels.Time(since)}, a postavio je korisnik {b.By}.") : L("U dnevniku nema zapisa kada je postavljena."));
        if (b.Closed is { } c) why.Add(L($"Nalog {c.Id}, koji se pominje, zatvoren je {ShowDay(c.At)}."));
        why.Add(L("Na tom mestu nema nijednog otvorenog naloga."));
        return why;
    }

    /// <summary>A number of an order: after the word for it in any of the languages, or after a sign for a number.</summary>
    [GeneratedRegex(@"(?:nalog\w*|order|orden|ordre|auftrag|ordem|наряд\w*|工单|الأمر|#|№)\s*[:#№]?\s*(\d{1,9})", RegexOptions.IgnoreCase)]
    private static partial Regex Number();
}
