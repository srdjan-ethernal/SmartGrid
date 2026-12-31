using System.Text.RegularExpressions;

namespace SmartGrid.Core;

/// <param name="Cleared">The alarm has ended, instead of begun.</param>
public sealed record AlarmEntry(DateTime Time, string Text, bool Cleared);

/// <summary>An alarm that keeps coming back.</summary>
/// <param name="Text">As it was last written.</param>
/// <param name="Usual">How long it usually lasts, null when it has never ended.</param>
public sealed record AlarmHabit(string Pattern, string Text, int Count, TimeSpan? Usual, DateTime First, DateTime Last)
{
    /// <summary>It comes and goes by itself, before anybody could do anything about it.</summary>
    public bool Flickers => Usual < AlarmHabits.Short;
}

/// <summary>
/// Alarms that repeat so often that nobody reads them any more, and then nobody reads the one that matters either. Found from the journal:
/// the same alarm is the same words without the measured values.
/// </summary>
public static partial class AlarmHabits
{
    public const int Days = 30, Least = 10;
    public static readonly TimeSpan Short = TimeSpan.FromMinutes(5);

    /// <param name="Total">Of all alarms of the period.</param>
    public sealed record Result(IReadOnlyList<AlarmHabit> Habits, int Total)
    {
        public double Share => Total == 0 ? 0 : (double)Habits.Sum(h => h.Count) / Total;
    }

    /// <param name="entries">In the order of time.</param>
    public static Result Find(IEnumerable<AlarmEntry> entries)
    {
        var all = new Dictionary<string, (int Count, string Text, DateTime First, DateTime Last, DateTime? Open, List<double> Lengths)>(StringComparer.Ordinal);
        var total = 0;
        foreach (var e in entries)
        {
            var pattern = Pattern(e.Text);
            var known = all.TryGetValue(pattern, out var a);
            if (e.Cleared)
            {
                if (!known || a.Open is not { } since) continue;
                a.Lengths.Add((e.Time - since).TotalSeconds);
                all[pattern] = a with { Open = null };
                continue;
            }
            total++;
            all[pattern] = known ? a with { Count = a.Count + 1, Text = e.Text, Last = e.Time, Open = e.Time } : (1, e.Text, e.Time, e.Time, e.Time, []);
        }
        return new([.. all.Where(a => a.Value.Count >= Least).OrderByDescending(a => a.Value.Count).ThenBy(a => a.Key, StringComparer.Ordinal).Select(a =>
        {
            var lengths = a.Value.Lengths.Order().ToList();
            return new AlarmHabit(a.Key, a.Value.Text, a.Value.Count, lengths.Count == 0 ? null : TimeSpan.FromSeconds(lengths[lengths.Count / 2]), a.Value.First, a.Value.Last);
        })], total);
    }

    /// <summary>The words without the values. A number inside a name, as in Z13-Z14 or 35/10, belongs to the name.</summary>
    public static string Pattern(string text) => Value().Replace(text, "#");

    [GeneratedRegex(@"(?<![\p{L}\d/\-.,])[+\-−]?\d+(?:[.,:]\d+)*(?![\p{L}\d/]|-[\p{L}\d])")]
    private static partial Regex Value();
}
