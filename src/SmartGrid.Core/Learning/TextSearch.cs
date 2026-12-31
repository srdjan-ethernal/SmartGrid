using System.Text.RegularExpressions;

namespace SmartGrid.Core.Learning;

/// <param name="Doc">Its place in the list the index was made from.</param>
/// <param name="Share">How much of what was asked was found, from 0 to 1. Rare words count more.</param>
public readonly record struct TextHit(int Doc, double Score, double Share);

/// <summary>A piece of a text, and whether it is what was looked for.</summary>
public sealed record TextPiece(string Text, bool Hit);

/// <summary>
/// Finds texts by meaning as far as plain rules go: endings are cut off, and the words of the trade are the same thing in Serbian and
/// English (spojnica, joint). Which text is the best is counted from how rare the words are (BM25), so nothing had to be learned.
/// </summary>
public sealed partial class TextSearch
{
    private const double Saturation = 1.2, Length = 0.4;

    private static readonly HashSet<string> Empty =
    [
        "a", "i", "u", "o", "na", "je", "su", "sa", "za", "od", "do", "iz", "po", "se", "smo", "da", "li", "ili", "ali", "to", "ta", "taj", "te", "tu", "kad", "kada", "gde", "ko", "sta", "koji", "koja", "koje", "kod", "bio", "bila", "bilo",
        "imali", "imao", "ima", "zadnji", "zadnja", "poslednji", "poslednja", "put", "puta", "ikad", "ikada", "nam", "nas", "mi", "neki", "neku", "nadji", "pronadji", "trazi", "pokazi", "sve", "svi", "nesto", "slican", "slicno", "nalog", "naloge", "nalozi",
        "the", "an", "of", "on", "in", "at", "is", "was", "were", "and", "or", "to", "for", "with", "when", "where", "who", "what", "which", "did", "do", "does", "we", "us", "have", "had", "has", "last", "time", "ever", "find", "search", "show", "any", "all", "that", "there", "it",
    ];

    /// <summary>What people in the field call the same thing. Compared with the beginning of a word.</summary>
    private static readonly string[][] Same =
    [
        ["spojnic", "joint"], ["zavrsnic", "termination"], ["osigurac", "fuse"], ["kabl", "cable"], ["trafo", "transformator", "transformer"], ["izolator", "insulator"], ["odvodnik", "arrester"], ["stub", "pole"],
        ["provodnik", "conductor"], ["rastavljac", "disconnector"], ["prekidac", "breaker"], ["relej", "relay"], ["brojil", "meter"], ["bager", "excavator", "digger"], ["grom", "munj", "lightning"], ["oluj", "nevrem", "storm"],
        ["drv", "gran", "tree", "branch"], ["vetar", "vetr", "wind"], ["ptic", "bird"], ["mis", "mouse", "mice"], ["vlag", "moisture"], ["prekid", "outage"], ["kvar", "fault"], ["napon", "voltage"], ["preopterec", "overload"],
        ["zamen", "zamjen", "promenj", "menj", "replac"], ["poprav", "repair"], ["pregled", "inspect"], ["privremen", "temporar"], ["varnic", "spark"], ["vatr", "pozar", "fire"], ["ekip", "crew"], ["stanic", "station", "substation"], ["izvod", "feeder"],
    ];

    /// <summary>Longest first.</summary>
    private static readonly string[] Endings =
        ["ovima", "jenih", "jenim", "jenog", "enih", "enim", "enog", "ama", "ima", "ovi", "ove", "ova", "jen", "eni", "ene", "ena", "eno", "ili", "ila", "ilo", "ing", "en", "ed", "es", "om", "em", "og", "eg", "oj", "im", "ih", "iti", "ti", "e", "a", "i", "u", "o", "s"];

    private readonly Dictionary<string, List<(int Doc, int Count)>> _where = new(StringComparer.Ordinal);
    private readonly int[] _length;
    private readonly double _usual;

    public TextSearch(IReadOnlyList<string> texts)
    {
        _length = new int[texts.Count];
        for (var doc = 0; doc < texts.Count; doc++)
        {
            var words = Words(texts[doc]).Select(w => w.Key).ToList();
            _length[doc] = words.Count;
            foreach (var g in words.GroupBy(w => w))
            {
                if (!_where.TryGetValue(g.Key, out var list)) _where[g.Key] = list = [];
                list.Add((doc, g.Count()));
            }
        }
        _usual = Math.Max(1, _length.DefaultIfEmpty(0).Average());
    }

    public int Count => _length.Length;

    /// <summary>The best first. A text with less than half of what was asked is left out.</summary>
    /// <param name="wanted">Only these are looked at, by default all.</param>
    public IReadOnlyList<TextHit> Find(string query, int most, Func<int, bool>? wanted = null)
    {
        var words = Asked(query);
        if (words.Count == 0) return [];
        // A word that is nowhere counts as the rarest one: a text without it is not what was asked for.
        double Rarity(string word) => Math.Log(1 + (Count + 0.5) / ((_where.TryGetValue(word, out var list) ? list.Count : 0) + 0.5));
        var total = words.Sum(Rarity);
        var scores = new Dictionary<int, (double Score, double Found)>();
        foreach (var word in words)
        {
            if (!_where.TryGetValue(word, out var list)) continue;
            var rarity = Rarity(word);
            foreach (var (doc, count) in list)
            {
                if (wanted?.Invoke(doc) == false) continue;
                var (score, found) = scores.GetValueOrDefault(doc);
                scores[doc] = (score + rarity * count * (Saturation + 1) / (count + Saturation * (1 - Length + Length * _length[doc] / _usual)), found + rarity);
            }
        }
        return [.. scores.Select(s => new TextHit(s.Key, s.Value.Score, s.Value.Found / total)).Where(h => h.Share >= 0.5).OrderByDescending(h => h.Share >= 0.99).ThenByDescending(h => h.Score).ThenByDescending(h => h.Doc).Take(most)];
    }

    /// <summary>The words of a question that say something, as they are looked for.</summary>
    public static IReadOnlyList<string> Asked(string query) => [.. Words(query).Select(w => w.Key).Distinct()];

    /// <summary>The part of a text around what was found, with the words marked.</summary>
    public static IReadOnlyList<TextPiece> Snippet(string text, string query, int length = 180)
    {
        var asked = Asked(query).ToHashSet();
        var hits = Words(text).Where(w => asked.Contains(w.Key)).Select(w => (w.Start, w.End)).Distinct().OrderBy(w => w.Start).ToList();
        var from = hits.Count == 0 || text.Length <= length ? 0 : Math.Clamp(hits[0].Start - length / 4, 0, text.Length - length);
        while (from > 0 && !char.IsWhiteSpace(text[from - 1])) from--;
        var to = Math.Min(text.Length, from + length);
        while (to < text.Length && !char.IsWhiteSpace(text[to])) to++;
        List<TextPiece> pieces = [];
        var at = from;
        if (from > 0) pieces.Add(new("… ", false));
        foreach (var (start, end) in hits)
        {
            if (start < at || end > to) continue;
            if (start > at) pieces.Add(new(text[at..start], false));
            pieces.Add(new(text[start..end], true));
            at = end;
        }
        if (at < to) pieces.Add(new(text[at..to], false));
        if (to < text.Length) pieces.Add(new(" …", false));
        return pieces;
    }

    private static IEnumerable<(string Key, int Start, int End)> Words(string text)
    {
        foreach (Match m in Word().Matches(text))
        {
            var word = m.Value;
            // Chinese has no spaces, so two signs next to each other stand for a word.
            if (word[0] is >= '\u4e00' and <= '\u9fff')
            {
                for (var i = 0; i < Math.Max(1, word.Length - 1); i++) yield return (word.Substring(i, Math.Min(2, word.Length - i)), m.Index + i, m.Index + Math.Min(i + 2, word.Length));
                continue;
            }
            var plain = LanguageTasks.Plain(word);
            // An identifier is itself, and so are its parts: DV-03/TS-12 is found by TS-12 too.
            if (plain.Any(char.IsDigit))
            {
                yield return (plain, m.Index, m.Index + m.Length);
                if (plain.Contains('/')) foreach (var part in plain.Split('/', StringSplitOptions.RemoveEmptyEntries)) yield return (part, m.Index, m.Index + m.Length);
                continue;
            }
            foreach (Match p in Letters().Matches(word))
            {
                var part = LanguageTasks.Plain(p.Value);
                if (part.Length > 1 && !Empty.Contains(part)) yield return (Stem(part), m.Index + p.Index, m.Index + p.Index + p.Length);
            }
        }
    }

    private static string Stem(string word)
    {
        foreach (var same in Same) if (same.Any(s => word.StartsWith(s, StringComparison.Ordinal) && (s.Length > 3 || word.Length <= s.Length + 3))) return same[0];
        foreach (var end in Endings) if (word.Length - end.Length >= 3 && word.EndsWith(end, StringComparison.Ordinal)) return word[..^end.Length];
        return word;
    }

    [GeneratedRegex(@"[\u4e00-\u9fff]+|[^\W_\u4e00-\u9fff]+(?:[-/][^\W_\u4e00-\u9fff]+)*")]
    private static partial Regex Word();
    [GeneratedRegex(@"[^\W\d_]+")]
    private static partial Regex Letters();
}
