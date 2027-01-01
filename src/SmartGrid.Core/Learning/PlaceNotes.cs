using System.Text.RegularExpressions;

namespace SmartGrid.Core.Learning;

public enum PlaceNoteKind { Danger, Access }

/// <summary>A sentence worth reading before going to the place.</summary>
public sealed record PlaceNote(PlaceNoteKind Kind, string Sentence);

/// <summary>
/// Finds in old notes what the next crew should know about the place itself: a dog, water in the pit, who has the key. Works by lists of
/// words, in Serbian and English. What was found at a fault is not here, only what waits for whoever comes.
/// </summary>
public static partial class PlaceNotes
{
    private static readonly string[] Danger =
    [
        "pas ", "psi ", "psa ", "pasom ", "ose ", "osa ", "osinjak", "strsljen", "pcele", "zmij", "azbest", "agregat", "povratni napon", "poplavlj", "voda u kanal", "voda u stanic", "voda u jam", "puna vode", "trul", "klizav", "bez rukohvat", "opasan prilaz", "opasna strmin", "strm", "oprez",
        "pazi", "gas u", "gasovod", "nije uzemljen", "pod naponom i kad", "nagnut", "odron", "mina ", "mine ", "minsko",
        "dog ", "dogs ", "wasp", "hornet", "bees", "snake", "asbestos", "generator feeds", "backfeed", "back feed", "flooded", "water in the", "full of water", "rotten", "slippery", "careful ", "beware", "caution", "watch out", "gas pipe", "not earthed", "not grounded", "leaning", "landslide", "steep",
    ];
    private static readonly string[] Access =
    [
        "kljuc", "katanac", "kapij", "ramp", "domar", "portir", "cuvar", "obezbedjenj", "prilaz", "pristup ", "pristupa ", "pristupn", "ulaz je", "ulaz iz", "ulazi se", "ulazi iz", "vrata zakljucana", "vrata su zakljucana", "zakljucana vrata", "kamion ne moze", "vozilo ne moze", "ne moze kamion", "ne moze vozilo", "ne moze da se pridj", "samo pesice", "blokiran prolaz", "parkiran", "merdevin", "terensko vozilo", "terenskim vozilom", "javi se", "javiti se", "najava kod", "prvo pozvati", "prvo pozovi",
        "key ", "keys ", "padlock", "gate", "caretaker", "janitor", "porter", "guard has", "security guard", "access ", "entrance", "enter from", "locked door", "door is locked", "door locked", "truck cannot", "truck can not", "vehicle cannot", "on foot", "parked", "ladder", "four-wheel", "4x4", "call first", "call ahead",
    ];
    /// <summary>The trouble was removed, so the next crew will not meet it.</summary>
    private static readonly string[] Gone = ["uklonjen", "sklonjen", "ispumpan", "zamenjen", "popravljen", "ispravljen", "sanirano", "sanirana", "saniran", "vise nema", "otvorena kapija", "removed", "pumped out", "replaced", "repaired", "no longer", "straightened"];

    public static IReadOnlyList<PlaceNote> Find(string text)
    {
        List<PlaceNote> found = [];
        foreach (var sentence in Ends().Split(text).Select(s => s.Trim(' ', '–', '-', '\t', '\r')).Where(s => s.Length > 5))
        {
            var plain = " " + Marks().Replace(LanguageTasks.Plain(sentence), " ") + " ";
            bool Has(string[] words) => words.Any(w => plain.Contains(" " + w, StringComparison.Ordinal));
            if (Has(Gone)) continue;
            if (Has(Danger)) found.Add(new(PlaceNoteKind.Danger, sentence));
            else if (Has(Access)) found.Add(new(PlaceNoteKind.Access, sentence));
        }
        return found;
    }

    /// <summary>The same sentence written by two people, without its small differences.</summary>
    public static string Same(string sentence) => string.Join(' ', Marks().Replace(LanguageTasks.Plain(sentence), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries));

    [GeneratedRegex(@"(?<=\p{L}{2}[.!?;]|\p{L}{2}\)|\d[.!?;])\s+(?=\p{Lu}|\d)|\n")]
    private static partial Regex Ends();
    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex Marks();
}
