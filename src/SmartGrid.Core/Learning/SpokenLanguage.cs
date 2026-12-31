namespace SmartGrid.Core.Learning;

/// <summary>In which of the languages of the system a sentence is written, from its letters and its commonest words.</summary>
public static class SpokenLanguage
{
    private static readonly (string Code, string[] Words)[] Common =
    [
        ("en", ["the", "is", "no", "power", "we", "have", "and", "since", "there", "my", "in", "our", "are", "electricity", "it", "out"]),
        ("sr", ["nema", "struje", "je", "nestalo", "od", "kod", "nas", "ne", "radi", "ulica", "se", "na", "mi", "u", "struja", "imamo"]),
        ("es", ["no", "hay", "luz", "desde", "la", "el", "en", "tenemos", "mi", "casa", "se", "fue", "y", "calle", "corriente", "las"]),
        ("fr", ["il", "pas", "de", "courant", "depuis", "nous", "le", "la", "plus", "y", "a", "dans", "électricité", "avons", "rue", "les"]),
        ("de", ["kein", "strom", "seit", "wir", "haben", "ist", "der", "die", "das", "und", "in", "keinen", "nicht", "bei", "uns", "straße"]),
        ("pt", ["não", "há", "luz", "desde", "estamos", "sem", "a", "o", "em", "rua", "energia", "temos", "minha", "e", "faltou", "as"]),
    ];

    /// <summary>Null when the text says too little to tell.</summary>
    public static string? Guess(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int Letters(Func<char, bool> of) => text.Count(of);
        var cyrillic = Letters(c => c is >= '\u0400' and <= '\u04FF');
        var (arabic, chinese, all) = (Letters(c => c is >= '\u0600' and <= '\u06FF'), Letters(c => c is >= '\u4E00' and <= '\u9FFF'), Letters(char.IsLetter));
        if (all == 0) return null;
        if (chinese * 2 > all) return "zh";
        if (arabic * 2 > all) return "ar";
        // Letters that only Serbian has, and those that only Russian has.
        if (cyrillic * 2 > all) return text.ToLowerInvariant().Any(c => c is 'ђ' or 'ј' or 'љ' or 'њ' or 'ћ' or 'џ') ? "sr" : text.ToLowerInvariant().Any(c => c is 'ы' or 'э' or 'ь' or 'й' or 'я' or 'ю' or 'щ') ? "ru" : null;
        var words = new string([.. text.ToLowerInvariant().Select(c => char.IsLetter(c) ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var scores = Common.Select(l => (l.Code, Score: words.Count(w => l.Words.Contains(w)))).OrderByDescending(s => s.Score).ToList();
        return scores[0].Score >= 2 && scores[0].Score > scores[1].Score ? scores[0].Code : null;
    }
}
