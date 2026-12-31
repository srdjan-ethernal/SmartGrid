using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartGrid.Core.Learning;

/// <summary>What one sentence of the dispatcher says about a new work order.</summary>
/// <param name="Title">The sentence without what went into the other fields.</param>
/// <param name="Kind">repair, maintenance, inspection, connection, or empty when it was not said.</param>
/// <param name="Priority">low, normal, high or urgent.</param>
/// <param name="Place">Identifier of the station, section or switch; empty when none was named.</param>
/// <param name="Isolate">Null when the sentence says nothing about it.</param>
/// <param name="Unclear">What could mean two things, or is missing. Said to the person instead of guessed.</param>
public sealed record OrderDraft(string Title, string Kind, string Priority, string Place, DateTime? From, DateTime? To, bool? Isolate, IReadOnlyList<string> Unclear);

/// <summary>
/// Reads a new order from a sentence such as "replace the joint at Z14 tomorrow from 9 to 11, urgent, switch it off". Works by lists of
/// words, in Serbian and English. Only what is written is filled in, and a time that has passed is asked about.
/// </summary>
public static partial class OrderDraftReader
{
    private static readonly (string Kind, string[] Words)[] Kinds =
    [
        ("connection", ["prikljuc", "connect"]),
        ("inspection", ["pregled", "provera", "proveri", "obilaz", "obidji", "obici", "izmeri", "merenj", "ispit", "inspect", "check", "patrol", "measure"]),
        ("repair", ["poprav", "otklon", "kvar", "sanacij", "sanira", "repair", "fix", "fault"]),
        ("maintenance", ["zamen", "odrzav", "servis", "ciscenj", "ocisti", "seca", "seci", "remont", "podmaz", "replac", "maint", "servic", "clean", "trim", "overhaul"]),
    ];
    private static readonly string[] Urgent = ["hitno", "hitan", "hitna", "odmah", "urgent", "urgently", "immediately", "asap"], High = ["vazno", "prioritet", "prioritetno", "important", "priority"];
    private static readonly string[][] Days =
        [["ponedeljak", "ponedeljka", "monday"], ["utorak", "utorka", "tuesday"], ["sreda", "sredu", "wednesday"], ["cetvrtak", "cetvrtka", "thursday"], ["petak", "petka", "friday"], ["subota", "subotu", "saturday"], ["nedelja", "nedelju", "sunday"]];
    private static readonly string[] Between = ["od", "do", "u", "na", "sa", "za", "kod", "iz", "i", "oko", "from", "to", "at", "on", "in", "the", "and", "until", "till", "by", "-", "–"];
    private static readonly string[] DayParts = ["ujutru", "ujutro", "jutro", "popodne", "prepodne", "uvece", "vece", "morning", "afternoon", "evening"];

    private sealed class Token(string text)
    {
        public string Text { get; } = text;
        public string Plain { get; } = LanguageTasks.Plain(text).Trim('.', ',', ';', '!', '?', '"', '(', ')', '„', '“', ':');
        public bool Used { get; set; }
        /// <summary>A comma or a full stop after it ends what belongs together.</summary>
        public bool Ends { get; } = text.EndsWith(',') || text.EndsWith(';') || text.EndsWith('.') && !char.IsDigit(text[0]);
    }

    public static OrderDraft Read(string text, DateTime now, GridModel model)
    {
        var tokens = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(w => new Token(w)).ToList();
        List<string> unclear = [];
        var (from, to) = Time(tokens, now, unclear);
        var priority = Priority(tokens);
        var isolate = Isolation(tokens);
        var place = Place(tokens, model, unclear);
        var plain = " " + string.Join(' ', tokens.Select(t => t.Plain)) + " ";
        // The first verb decides: "check the repaired joint" is an inspection.
        var kind = Kinds.Select(k => (k.Kind, At: k.Words.Select(w => plain.IndexOf(" " + w, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(int.MaxValue).Min())).Where(k => k.At < int.MaxValue).OrderBy(k => k.At).FirstOrDefault().Kind ?? "";
        return new(Title(tokens, text), kind, priority, place, from, to, isolate, unclear);
    }

    private static string Priority(List<Token> tokens)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var not = i > 0 && tokens[i - 1].Plain is "nije" or "not" or "ne";
            var (urgent, high) = (Urgent.Contains(tokens[i].Plain), High.Contains(tokens[i].Plain));
            if (!urgent && !high) continue;
            tokens[i].Used = true;
            if (not) tokens[i - 1].Used = true;
            return not ? "low" : urgent ? "urgent" : "high";
        }
        return "normal";
    }

    private static bool? Isolation(List<Token> tokens)
    {
        bool Is(int i, params string[] words) => i >= 0 && i < tokens.Count && words.Any(w => tokens[i].Plain.StartsWith(w, StringComparison.Ordinal));
        for (var i = 0; i < tokens.Count; i++)
        {
            if (Is(i, "beznapon", "deenergi", "de-energi")) { tokens[i].Used = true; if (Is(i - 1, "u")) tokens[i - 1].Used = true; if (Is(i + 1, "stanj")) tokens[i + 1].Used = true; return true; }
            if (Is(i, "bez", "without") && Is(i + 1, "iskljuc", "prekid", "switching", "outage")) { (tokens[i].Used, tokens[i + 1].Used) = (true, true); return false; }
            if (Is(i, "pod", "under") && Is(i + 1, "napon", "voltage")) { (tokens[i].Used, tokens[i + 1].Used) = (true, true); return false; }
            if (Is(i, "bez", "without") && Is(i + 1, "napon", "voltage")) { (tokens[i].Used, tokens[i + 1].Used) = (true, true); return true; }
            if (Is(i, "iskljuc", "isolat")) { tokens[i].Used = true; if (Is(i - 1, "uz", "sa", "with")) tokens[i - 1].Used = true; return true; }
            if (Is(i, "switch") && (Is(i + 1, "off") || Is(i + 2, "off"))) { for (var k = i; k <= i + 2 && k < tokens.Count; k++) { tokens[k].Used = true; if (tokens[k].Plain == "off") break; } return true; }
        }
        return null;
    }

    // ---- when -------------------------------------------------------------------------------------------

    /// <summary>The day a sentence names, without the hour: "on Friday", "15.1.", "tomorrow". Null when it names none.</summary>
    public static DateTime? DayIn(string text, DateTime now) => Day([.. text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(w => new Token(w))], now)?.Day;

    private static (DateTime Day, int At)? Day(List<Token> tokens, DateTime now)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            var p = tokens[i].Plain;
            DateTime? found = p switch { "danas" or "today" or "veceras" or "tonight" => now.Date, "sutra" or "tomorrow" => now.Date.AddDays(1), "prekosutra" => now.Date.AddDays(2), _ => null };
            // "10.5 m" is a length; a day has a full stop after the month, a year, or a word before it.
            if (found is null && (tokens[i].Text.TrimEnd(',').EndsWith('.') || p.Contains('/') || p.Length > 5 || Before(tokens, i) is "za" or "on" or "dana") && Date().Match(p) is { Success: true } d) found = DateOf(int.Parse(d.Groups[1].Value), int.Parse(d.Groups[2].Value), d.Groups[3].Success ? int.Parse(d.Groups[3].Value) : null, now);
            if (found is null)
            {
                var at = Array.FindIndex(Days, w => w.Contains(p));
                // The next such day; for today everybody says "today".
                if (at >= 0) found = now.Date.AddDays((at - ((int)now.DayOfWeek + 6) % 7 + 6) % 7 + 1);
            }
            if (found is { } day) return (day, i);
        }
        return null;
    }

    private static (DateTime? From, DateTime? To) Time(List<Token> tokens, DateTime now, List<string> unclear)
    {
        DateTime? day = null;
        if (Day(tokens, now) is { } named)
        {
            day = named.Day;
            Take(tokens, named.At);
        }
        int? from = null, to = null;
        double? length = null;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Used) continue;
            var p = tokens[i].Plain;
            if (Span().Match(p) is { Success: true } s && Minute(s.Groups[1].Value, false) is { } a && Minute(s.Groups[2].Value, false) is { } b)
            {
                // "3-5 poles" is not a time.
                if (!(Hour(tokens, i + 1) || p.Contains(':') || Before(tokens, i) is "od" or "from" or "u" or "at" || day is not null && a >= 5 * 60 && b > a)) continue;
                (from, to) = (a, b);
                Take(tokens, i);
                if (Hour(tokens, i + 1)) tokens[i + 1].Used = true;
                break;
            }
            if (Before(tokens, i) is "od" or "from" or "u" or "at" or "do" or "until" or "till" or "to" or "oko" && Minute(p, true) is { } clock)
            {
                var ends = Before(tokens, i) is "do" or "until" or "till" or "to";
                // "At 10 kV" is a voltage and "to 5 poles" a number of things.
                var sure = p.Contains(':') || Clock().IsMatch(p) || Hour(tokens, i + 1) || i + 1 == tokens.Count || tokens[i].Ends || ends && from is not null || !ends && (Follows(tokens, i) || i > 1 && tokens[i - 2].Used);
                if (!sure || i + 1 < tokens.Count && tokens[i + 1].Plain is "kv" or "kva" or "a" or "v" or "m") continue;
                if (ends) to ??= clock; else from ??= clock;
                Take(tokens, i);
                if (Hour(tokens, i + 1)) tokens[i + 1].Used = true;
                continue;
            }
            // "2 sata" without a word before it says how long.
            if (Hour(tokens, i + 1) && Parse(p) is > 0 and <= 24 and var h) { length = h; Take(tokens, i); tokens[i + 1].Used = true; }
        }
        foreach (var (t, i) in tokens.Select((t, i) => (t, i)).Where(x => DayParts.Contains(x.t.Plain)).ToList())
        {
            if (from is null) unclear.Add(L("U koliko sati?"));
            // "At 3 in the afternoon".
            else if (from < 12 * 60 && t.Plain is "popodne" or "uvece" or "vece" or "afternoon" or "evening") (from, to) = (from + 12 * 60, to is { } e && e < 12 * 60 ? e + 12 * 60 : to);
            Take(tokens, i);
        }
        if (day is null && from is null)
        {
            if (to is not null) unclear.Add(L("Od koliko sati?"));
            return (null, null);
        }
        if (from is null)
        {
            if (!unclear.Contains(L("U koliko sati?"))) unclear.Add(L("U koliko sati?"));
            return (null, null);
        }
        var start = (day ?? now.Date).AddMinutes(from.Value);
        if (start <= now)
        {
            if (day is not null) { unclear.Add(L($"Vreme {ShowShortTime(start)} je već prošlo.")); return (null, null); }
            start = start.AddDays(1);
        }
        DateTime? end = to is { } until ? start.Date.AddMinutes(until) : length is { } l ? start.AddHours(l) : null;
        if (end <= start) end = end.Value.AddDays(1);
        return (start, end);
    }

    /// <summary>A number after "at" that is followed by the beginning of a new thought or by another hour.</summary>
    private static bool Follows(List<Token> tokens, int i) => tokens[i + 1].Used || tokens[i + 1].Plain is "do" or "until" or "till" or "to" or "-" or "–";
    private static bool Hour(List<Token> tokens, int i) => i < tokens.Count && tokens[i].Plain is "h" or "sat" or "sata" or "sati" or "casova" or "hours" or "hour" or "hrs" or "o'clock";
    private static string Before(List<Token> tokens, int i) => i > 0 ? tokens[i - 1].Plain : "";

    /// <summary>The word, and the small word before it, are no longer part of the title.</summary>
    private static void Take(List<Token> tokens, int i)
    {
        tokens[i].Used = true;
        if (Before(tokens, i) is "od" or "do" or "u" or "oko" or "from" or "to" or "at" or "on" or "until" or "till" or "za" or "in" or "the") tokens[i - 1].Used = true;
        if (i > 1 && tokens[i - 1].Plain == "the" && tokens[i - 2].Plain == "in") tokens[i - 2].Used = true;
    }

    private static int? Minute(string text, bool clock)
    {
        if (Clock().Match(text) is not { Success: true } m || int.Parse(m.Groups[1].Value) is var hour && hour > 24) return null;
        var minutes = hour * 60 + (m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0);
        if (m.Groups[3].Value == "pm" && hour < 12) minutes += 12 * 60;
        return minutes <= 24 * 60 && (!m.Groups[2].Success || int.Parse(m.Groups[2].Value) < 60) ? minutes : null;
    }

    private static DateTime? DateOf(int day, int month, int? year, DateTime now)
    {
        if (month is < 1 or > 12 || day < 1) return null;
        var y = year ?? now.Year;
        if (y is < 2000 or > 2200 || day > DateTime.DaysInMonth(y, month)) return null;
        var date = new DateTime(y, month, day);
        // On the 20th of December, "15.1." is in the next year.
        return year is null && date < now.Date.AddMonths(-3) ? date.AddYears(1) : date;
    }

    private static double? Parse(string text) => double.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;

    // ---- where ------------------------------------------------------------------------------------------

    private static string Place(List<Token> tokens, GridModel model, List<string> unclear)
    {
        static string Id(GridModel model, NamedPlace p) => p.Bus?.Id ?? p.Branch?.Id ?? p.Switch?.Id ?? (p.Feeder is { } f ? model.Switches[f.HeadSwitch].Id : "");
        bool Capital(int i) => i > 0 && char.IsUpper(tokens[i].Text.FirstOrDefault(char.IsLetter));
        List<NamedPlace> found = [];
        // Identifiers first: "Z14" is nothing else, while a name may be an ordinary word.
        foreach (var t in tokens.Where(t => !t.Used && t.Plain.Any(char.IsDigit) && t.Plain.Any(char.IsLetter)))
            if (PlaceFinder.Find(model, t.Plain) is { } place) found.Add(place);
        if (found.Count == 0)
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Used) continue;
                var pair = i + 1 < tokens.Count && !tokens[i + 1].Used && !tokens[i].Ends && (Capital(i) || Capital(i + 1)) ? PlaceFinder.Find(model, tokens[i].Plain + " " + tokens[i + 1].Plain) : null;
                // One word is a name only when it is written as one, and not merely because the sentence begins with it.
                var single = pair is null && Capital(i) ? PlaceFinder.Find(model, tokens[i].Plain) : null;
                if ((pair ?? single) is not { } place) continue;
                found.Add(place);
                if (pair is not null) i++;
            }
        var places = found.DistinctBy(p => Id(model, p)).ToList();
        if (places.Count == 0) return "";
        // "Between Z22 and Z23" is the section.
        if (places is [{ Bus: { } a }, { Bus: { } b }] && model.Branches.FirstOrDefault(x => (x.From == a.Index && x.To == b.Index) || (x.From == b.Index && x.To == a.Index)) is { } section) return section.Id;
        if (places.Count == 1) return Id(model, places[0]);
        unclear.Add(L($"Koje mesto: {string.Join(L(" ili "), places.Take(4).Select(p => Id(model, p)))}?"));
        return "";
    }

    // ---- what -------------------------------------------------------------------------------------------

    private static string Title(List<Token> tokens, string text)
    {
        var left = tokens.Where(t => !t.Used).ToList();
        while (left.Count > 0 && Between.Contains(left[^1].Plain)) left.RemoveAt(left.Count - 1);
        while (left.Count > 0 && (left[0].Plain == "" || left[0].Plain is "i" or "and" or "u" or "do")) left.RemoveAt(0);
        var title = string.Join(' ', left.Select(t => t.Text)).Trim(' ', ',', ';', '.', '-', '–');
        if (title.Length < 3) title = text.Trim();
        return char.ToUpper(title[0], CultureInfo.InvariantCulture) + title[1..];
    }

    [GeneratedRegex(@"^(\d{1,2})[./](\d{1,2})(?:[./](\d{4}))?$")]
    private static partial Regex Date();
    [GeneratedRegex(@"^(\d{1,2})(?:[:.](\d{2}))?(?:h|(am|pm))?$")]
    private static partial Regex Clock();
    [GeneratedRegex(@"^(\d{1,2}(?::\d{2})?)h?[-–](\d{1,2}(?::\d{2})?)h?$")]
    private static partial Regex Span();
}
