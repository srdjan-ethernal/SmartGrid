using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartGrid.Core.Learning;

/// <param name="Name">As on the list, never as the crew wrote it.</param>
public sealed record FilledMaterial(string Name, double Quantity, string Unit);

/// <param name="PersonHours">Of all people together. Null when the text does not say both how long and how many.</param>
/// <param name="Unclear">What was mentioned, but could mean two things. Said to the crew instead of guessed.</param>
public sealed record FilledOrder(NoteReading Note, IReadOnlyList<FilledMaterial> Materials, double? PersonHours, IReadOnlyList<string> Unclear);

/// <summary>
/// Reads the form of a finished order from one sentence of the crew: "replaced 2 joints and 15 m of cable, three of us, 2 hours".
/// Works by lists of words, in Serbian and English. A material is only ever one from the list of the warehouse, and what could be
/// read two ways is asked about.
/// </summary>
public static partial class OrderFiller
{
    private static readonly string[] Not = [" nema ", " nemamo ", " fali ", " nedostaje ", " treba ", " trebace ", " ceka ", " cekamo ", " no ", " missing ", " need ", " needs ", " needed ", " waiting ", " without ", " bez "];
    /// <summary>What says that a thing was put in, and what says that it was only looked at or was the trouble itself.</summary>
    private static readonly string[] Used = [" zamen", " zamjen", " promenj", " ugradj", " ugradi", " postav", " stavlj", " stavi", " montir", " utros", " potros", " iskoris", " nov", " replac", " install", " fitted", " used ", " new "],
        Seen = [" pregled", " prover", " ocisc", " ispit", " demont", " skinut", " skinul", " presek", " pukla ", " pukao ", " puklo ", " probij", " ostecen", " izgore", " inspect", " check", " clean", " tested ", " removed ", " damaged ", " broken ", " burnt ", " failed ", " cut "];
    private static readonly (string Word, double Value)[] Numbers =
    [
        ("jedan", 1), ("jedna", 1), ("jednu", 1), ("jedno", 1), ("dva", 2), ("dve", 2), ("dvije", 2), ("tri", 3), ("cetiri", 4), ("pet", 5), ("sest", 6), ("sedam", 7), ("osam", 8), ("devet", 9), ("deset", 10),
        ("one", 1), ("two", 2), ("three", 3), ("four", 4), ("five", 5), ("six", 6), ("seven", 7), ("eight", 8), ("nine", 9), ("ten", 10),
    ];
    private static readonly (string Word, double Value)[] People =
        [("dvojica", 2), ("dvoje", 2), ("trojica", 3), ("troje", 3), ("cetvorica", 4), ("cetvoro", 4), ("petorica", 5), ("petoro", 5), ("sestorica", 6)];
    private static readonly string[] Metres = ["m", "metar", "metra", "metara", "metre", "metres", "meter", "meters"], Pieces = ["kom", "komad", "komada", "komad.", "pcs", "pc", "pieces", "x"];

    /// <param name="list">Name and unit of what the warehouse has.</param>
    public static FilledOrder Read(string text, IReadOnlyList<(string Name, string Unit)> list)
    {
        List<FilledMaterial> found = [];
        List<string> unclear = [];
        var items = list.DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Select(i => (i.Name, i.Unit, Words: Words(LanguageTasks.Plain(i.Name)))).ToList();
        var putting = false;
        foreach (var phrase in Split().Split(LanguageTasks.Plain(text)).Select(p => Trafo().Replace(p.Trim(), "transformator")).Where(p => p.Length > 2))
        {
            var padded = " " + phrase + " ";
            var words = Words(phrase);
            // "Replaced a joint and a termination": the second half has no verb of its own.
            var (used, seen) = (Used.Any(padded.Contains), Seen.Any(padded.Contains));
            putting = used || (putting && !seen && words.Count <= 5);
            if (Not.Any(padded.Contains) || (seen && !used)) continue;
            // Most of the words of the name; the voltage and the cross-section only decide between two that are otherwise alike.
            // "Cable" is the cable and not the cable joint, and what is measured in metres is not a joint either.
            var inMetres = Number().Matches(phrase).Any(m => Metres.Contains(m.Groups[2].Value));
            var scored = items.Where(i => !inMetres || Metres.Contains(LanguageTasks.Plain(i.Unit))).Select(i => (Item: i, Main: i.Words.Count(w => IsName(w) && words.Any(p => Same(p, w))), Detail: i.Words.Count(w => !IsName(w) && words.Contains(w))))
                .Where(s => s.Main > 0).Select(s => (s.Item, s.Main, Whole: s.Main == s.Item.Words.Count(IsName), s.Detail))
                .OrderByDescending(s => s.Main).ThenByDescending(s => s.Whole).ThenByDescending(s => s.Detail).ToList();
            if (scored.Count == 0) continue;
            var best = scored[0];
            var alike = scored.TakeWhile(s => (s.Main, s.Whole, s.Detail) == (best.Main, best.Whole, best.Detail)).Select(s => s.Item.Name).ToList();
            if (alike.Count > 1)
            {
                unclear.Add(L($"Koji materijal: {string.Join(L(" ili "), alike.Take(4))}?"));
                continue;
            }
            var metres = Metres.Contains(LanguageTasks.Plain(best.Item.Unit));
            if (Quantity(phrase, metres, best.Item.Words, putting) is not { } quantity)
            {
                if (putting) unclear.Add(L($"Koliko: {best.Item.Name}?"));
                continue;
            }
            var at = found.FindIndex(f => f.Name == best.Item.Name);
            if (at < 0) found.Add(new(best.Item.Name, quantity, best.Item.Unit));
        }
        var (hours, people, together) = Time(LanguageTasks.Plain(text));
        double? total = together ?? (hours is { } h && people is { } n ? h * n : null);
        if (total is null && hours is not null) unclear.Add(L("Koliko vas je radilo?"));
        else if (total is null && people is not null) unclear.Add(L("Koliko sati ste radili?"));
        return new(LanguageRules.Note(text), found, total is { } t ? Math.Round(t, 2) : null, unclear);
    }

    private static List<string> Words(string plain) => [.. Word().Matches(plain).Select(m => m.Value)];

    /// <summary>A word that names a thing, not a voltage or a size.</summary>
    private static bool IsName(string word) => word.Length >= 3 && !word.Any(char.IsDigit) && word is not ("kva" or "mva" or "xhe" or "kom" or "for" or "the" or "and" or "sa" or "za" or "mm2");

    /// <summary>Whether two names say the same thing: "spojnica 10 kV" as a crew has written it, and "Kablovska spojnica 10 kV" of the warehouse.</summary>
    internal static bool Alike(string a, string b)
    {
        var (x, y) = (Words(LanguageTasks.Plain(a)).Where(IsName).ToList(), Words(LanguageTasks.Plain(b)).Where(IsName).ToList());
        if (x.Count == 0 || y.Count == 0) return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        var (fewer, more) = x.Count <= y.Count ? (x, y) : (y, x);
        return fewer.All(w => more.Any(m => Same(m, w)));
    }

    /// <summary>The same word in another case or number: spojnica, spojnice; fuse, fuses.</summary>
    private static bool Same(string a, string b)
    {
        var shorter = Math.Min(a.Length, b.Length);
        var same = 0;
        while (same < shorter && a[same] == b[same]) same++;
        return shorter < 4 ? same >= 3 && Math.Abs(a.Length - b.Length) <= 2 : same >= Math.Max(4, shorter - 2) && Math.Max(a.Length, b.Length) - same <= 3;
    }

    private static double? Quantity(string phrase, bool metres, List<string> name, bool used)
    {
        double? plain = null;
        foreach (Match m in Number().Matches(phrase))
        {
            var unit = m.Groups[2].Value;
            if (unit.Length > 0 && !Metres.Contains(unit) && !Pieces.Contains(unit) && Voltage().IsMatch(unit)) continue;
            if (Parse(m.Groups[1].Value) is not { } value || value <= 0) continue;
            if (Metres.Contains(unit)) { if (metres) return value; continue; }
            if (Pieces.Contains(unit)) { if (!metres) return value; continue; }
            // A bare number that belongs to the name, as 150 in "cable 150", is not how many.
            if (!name.Contains(m.Groups[1].Value)) plain ??= value;
        }
        if (metres) return null;
        if (plain is { } p) return p;
        foreach (var w in Words(phrase))
            if (Numbers.FirstOrDefault(n => n.Word == w) is { Word: not null } n) return n.Value;
        return used ? 1 : null;
    }

    private static (double? Hours, double? People, double? Together) Time(string text)
    {
        var t = " " + text + " ";
        if (Together().Match(t) is { Success: true } all && Parse(all.Groups[1].Value) is { } sum) return (null, null, sum);
        double? hours = null, people = null;
        if (Hours().Match(t) is { Success: true } h && Value(h.Groups[1].Value) is { } n) hours = n + (h.Groups[2].Success ? 0.5 : 0);
        else if (t.Contains(" sat i po ") || t.Contains(" hour and a half ")) hours = 1.5;
        else if (t.Contains(" pola sata ") || t.Contains(" half an hour ")) hours = 0.5;
        else if (t.Contains(" sat vremena ") || t.Contains(" an hour ")) hours = 1;
        if (Crew().Match(t) is { Success: true } c && Value(c.Groups[1].Value) is { } k) people = k;
        else if (OfUs().Match(t) is { Success: true } u && Value(u.Groups[1].Value) is { } q) people = q;
        else if (People.FirstOrDefault(p => t.Contains(p.Word)) is { Word: not null } named) people = named.Value;
        return (hours is > 0 and <= 48 ? hours : null, people is >= 1 and <= 50 ? people : null, null);
    }

    private static double? Value(string word) => Parse(word) ?? (Numbers.FirstOrDefault(n => n.Word == word) is { Word: not null } n ? n.Value : null);

    private static double? Parse(string text) => double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;

    [GeneratedRegex(@"[;\n!?]|[,.](?!\d)|\s(?:i|and|plus|te)\s(?!po\s)")]
    private static partial Regex Split();
    [GeneratedRegex(@"\btrafo[ae]?\b")]
    private static partial Regex Trafo();
    [GeneratedRegex(@"[a-z0-9\u0400-\u04ff]+(?:[.,]\d+)?")]
    private static partial Regex Word();
    [GeneratedRegex(@"(?<![\w.,/])(\d+(?:[.,]\d+)?)\s*([a-z]+)?")]
    private static partial Regex Number();
    [GeneratedRegex(@"^(kv|v|a|kva|mva|kw|mm|mm2|h|sat|sata|sati|hour|hours|hrs|ljudi|radnika|men|people|workers|min|minuta|minutes)$")]
    private static partial Regex Voltage();
    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*(?:radnih sati|radnih sata|covek sati|covek-sati|man-hours|man hours|person-hours|person hours)")]
    private static partial Regex Together();
    [GeneratedRegex(@"(?<![\w.,])(\d+(?:[.,]\d+)?|jedan|dva|tri|cetiri|pet|sest|one|two|three|four|five|six)\s*(?:h|sat|sata|sati|hrs|hour|hours)(\s(?:i po|ipo|and a half))?(?!\w)")]
    private static partial Regex Hours();
    [GeneratedRegex(@"(?<![\w.,])(\d+|dva|tri|cetiri|pet|sest|two|three|four|five|six)\s*(?:ljudi|coveka|radnika|montera|majstora|men|people|workers)(?!\w)")]
    private static partial Regex Crew();
    [GeneratedRegex(@"(?<![\w.,])(\d+|two|three|four|five|six)\s+of us(?!\w)")]
    private static partial Regex OfUs();
}
