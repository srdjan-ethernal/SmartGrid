using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartGrid.Core.Learning;

/// <summary>What somebody has written that will be done, and until when.</summary>
public sealed record Promise(string Sentence, DateOnly Due);

/// <summary>
/// Finds promises with a day in notes: "we come back on Friday to replace the joint". Works by lists of words, in Serbian and English. A
/// sentence without a day, or one that says that it is done, is not a promise.
/// </summary>
public static partial class Promises
{
    private static readonly string[] Will =
    [
        "vratic", "vracamo", "dolazi", "doci ce", "docice", "dolazak", "zamenic", "zavrsic", "nastavi", "popravic", "treba", "ostaje", "ostalo je", "ostavljeno za", "planira", "zakazan", "dogovoren", "bice ", "obecan", "stize", "uradic", "proveric", "javic", "pozvac",
        "will", "come back", "comes back", "coming back", "return on", "to be ", "needs", "need to", "must be", "continue", "finish on", "finish by", "scheduled", "agreed for", "planned for", "promised", "remains", "left for", "call back", "is due", "arrives",
    ];
    private static readonly string[] Done = ["zavrseno je", "vec je", "uradjeno je", "otkazan", "nije potrebno", "ne treba", "already", "was done", "cancelled", "canceled", "no need", "not needed"];

    public static IReadOnlyList<Promise> Find(string text, DateTime written)
    {
        List<Promise> found = [];
        foreach (var sentence in Ends().Split(text).Select(s => s.Trim(' ', '–', '-', '\t', '\r')).Where(s => s.Length > 5))
        {
            var plain = " " + LanguageTasks.Plain(sentence) + " ";
            if (!Will.Any(w => plain.Contains(" " + w, StringComparison.Ordinal)) || Done.Any(w => plain.Contains(" " + w, StringComparison.Ordinal))) continue;
            // "Works since Monday, needs nothing" and a day long past are not a promise.
            if (Due(sentence, plain, written) is { } due && due >= DateOnly.FromDateTime(written) && due <= DateOnly.FromDateTime(written.AddDays(180))) found.Add(new(sentence, due));
        }
        return found;
    }

    private static DateOnly? Due(string sentence, string plain, DateTime written)
    {
        if (In().Match(plain) is { Success: true } m)
        {
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return DateOnly.FromDateTime(written.AddDays(m.Groups[2].Value.StartsWith("ned", StringComparison.Ordinal) || m.Groups[2].Value.StartsWith("week", StringComparison.Ordinal) ? 7 * n : n));
        }
        if (NextWeek().IsMatch(plain))
        {
            // Until the end of the next working week.
            var monday = written.Date.AddDays(7 - ((int)written.DayOfWeek + 6) % 7);
            return DateOnly.FromDateTime(monday.AddDays(4));
        }
        return OrderDraftReader.DayIn(sentence, written) is { } day ? DateOnly.FromDateTime(day) : null;
    }

    [GeneratedRegex(@"(?<=\p{L}{2}[.!?;]|\p{L}{2}\))\s+|\n")]
    private static partial Regex Ends();
    [GeneratedRegex(@" (?:za|in|within) (\d{1,2}) (dan\w*|nedelj\w*|day\w*|week\w*)")]
    private static partial Regex In();
    [GeneratedRegex(@" (?:sledec\w* (?:nedelj|sedmic)\w*|next week)")]
    private static partial Regex NextWeek();
}
