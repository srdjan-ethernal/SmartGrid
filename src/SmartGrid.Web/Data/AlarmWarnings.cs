using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Alarm">The one that lasts now.</param>
public sealed record AlarmWarning(Alarm Alarm, string Pattern, string Element, string Feeder, AlarmSequel Before);

/// <summary>What usually came after the alarms that last now.</summary>
public static class AlarmWarnings
{
    public const int Days = 365;

    public static async Task<IReadOnlyList<AlarmWarning>> FindAsync(DmsDb db, GridEngine engine, OperatingMode mode, IEnumerable<Alarm> alarms)
    {
        var (model, now) = (engine.Model, engine.Snapshot.Time);
        var normal = Topology.Trace(model, model.NormalState());
        List<(Alarm Alarm, string Pattern, string Element, string Feeder)> active = [];
        foreach (var a in alarms.Where(a => a.ClearedAt is null))
            if (AlarmHabitReader.ElementOf(model, a.Text) is { } element && FeederOf(model, normal, element) is { } feeder) active.Add((a, AlarmHabits.Pattern(a.Text), element.Id, feeder));
        if (active.Count == 0) return [];
        var (entries, since) = await AlarmHabitReader.ReadAsync(db, engine, mode, Days);
        var wanted = active.Select(a => a.Pattern).ToHashSet(StringComparer.Ordinal);
        var times = entries.Where(e => !e.Cleared).Select(e => (e.Time, Pattern: AlarmHabits.Pattern(e.Text))).Where(e => wanted.Contains(e.Pattern)).ToLookup(e => e.Pattern, e => e.Time, StringComparer.Ordinal);
        var (scope, feeders) = (engine.Scope, active.Select(a => a.Feeder).Distinct().ToList());
        var outages = (await db.Outages.AsNoTracking().Where(o => o.Scope == scope && feeders.Contains(o.Feeder) && (o.EndedAt == null || o.EndedAt >= since) && o.Origin == OutageOrigin.Trip)
            .Select(o => new { o.Feeder, o.StartedAt, o.EndedAt }).ToListAsync()).Where(o => (o.EndedAt ?? now) - o.StartedAt > GridEngine.SustainedInterruption || o.EndedAt is null)
            .ToLookup(o => o.Feeder, o => (o.StartedAt, o.EndedAt));
        List<AlarmWarning> found = [];
        foreach (var a in active.DistinctBy(a => a.Pattern))
            if (AlarmSequels.Of(times[a.Pattern], [.. outages[a.Feeder]], since, now) is { } before) found.Add(new(a.Alarm, a.Pattern, a.Element, a.Feeder, before));
        return [.. found.OrderByDescending(w => w.Before.Warns).ThenByDescending(w => (double)w.Before.Followed / w.Before.Cases)];
    }

    private static string? FeederOf(GridModel model, Topology normal, GridElement element)
    {
        var node = element.Kind switch { ElementKind.Station => element.Index, ElementKind.Section => model.BranchNode(element.Index), _ => model.BranchNode(model.Switches[element.Index].Branch) };
        return normal.NodeFeeder[node] is >= 0 and var f ? model.Feeders[f].Id : null;
    }

    public static string Text(AlarmWarning w) => w.Before.Warns ? L("Posle njega često dođe prekid. Pošalji ekipu ili rastereti izvod pre nego što se to desi.")
        : w.Before.Passes ? L("Do sada je uvek prošao bez prekida.") : L("Ne vidi se veza sa prekidima.");

    public static IReadOnlyList<string> Why(AlarmWarning w)
    {
        List<string> why = [L($"Raniji slučajevi istog alarma dok je izvod {w.Feeder} imao napon, za najviše {Days} dana: {w.Before.Cases}. Od toga sa dugim prekidom u narednih {AlarmSequels.Within.TotalHours:0} sati: {w.Before.Followed}.")];
        if (w.Before.Followed > 0) why.Add(L($"Da je slučajno, bilo bi ih oko {w.Before.Expected:0.0}."));
        if (w.Before.Usual is { } usual) why.Add(L($"Od alarma do prekida obično prođe {usual.Text()}."));
        return why;
    }
}
