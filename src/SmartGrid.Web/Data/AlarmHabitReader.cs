using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>Finds in the journal the alarms that keep coming back.</summary>
public static class AlarmHabitReader
{
    public const int MostEntries = 50_000;

    public static async Task<AlarmHabits.Result> FindAsync(DmsDb db, GridEngine engine, OperatingMode mode)
    {
        return AlarmHabits.Find((await ReadAsync(db, engine, mode, AlarmHabits.Days)).Entries);
    }

    /// <returns>In the order of time, and from when on they are whole.</returns>
    public static async Task<(IReadOnlyList<AlarmEntry> Entries, DateTime Since)> ReadAsync(DmsDb db, GridEngine engine, OperatingMode mode, int days)
    {
        var now = engine.Snapshot.Time;
        var since = now.AddDays(-days);
        var rows = await db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Source == "Alarm" && e.Time >= since && e.Time <= now)
            .OrderByDescending(e => e.Id).Take(MostEntries).Select(e => new { e.Time, e.Text }).ToListAsync();
        rows.Reverse();
        if (rows.Count == MostEntries) since = rows[0].Time;
        // A short journal does not make a year without alarms.
        else if (await db.Events.AsNoTracking().Where(e => e.Mode == mode).MinAsync(e => (DateTime?)e.Time) is { } first && first > since) since = first;
        // The words around the text of an alarm that has ended, in the language of the installation.
        var mark = '\u0001'; // Not a constant: only a text with a value is looked up in the language.
        var ended = L($"Prestao: {mark}").Split(mark);
        return ([.. rows.Select(r => r.Text.StartsWith(ended[0], StringComparison.Ordinal) && r.Text.EndsWith(ended[^1], StringComparison.Ordinal) && ended[0].Length + ended[^1].Length > 0
            ? new AlarmEntry(r.Time, r.Text[ended[0].Length..^ended[^1].Length], true) : new AlarmEntry(r.Time, r.Text, false))], since);
    }

    /// <summary>What in the network the alarm is about, by the first name in it.</summary>
    public static GridElement? ElementOf(GridModel model, string text) =>
        text.Split([' ', ',', ':', ';', '(', ')'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.TrimEnd('.')).Where(w => w.Any(char.IsDigit)).Select(w => GridElement.Find(model, w)).FirstOrDefault(e => e is not null);

    public static string Advice(AlarmHabit h) => h.Flickers
        ? L("Pojavi se i sam prestane. Proveri merenje i granicu alarma, verovatno je vrednost stalno na ivici.")
        : L("Vraća se, a svaki put traje. Uzrok nije otklonjen: otvori nalog ili promeni uklopno stanje.");
}
