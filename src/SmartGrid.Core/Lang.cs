using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace SmartGrid.Core;

/// <summary>A language the whole installation can speak.</summary>
/// <param name="Code">As in the file of its texts, Languages/{Code}.json.</param>
/// <param name="Culture">For numbers and dates.</param>
/// <param name="RightToLeft">Written from right to left, as Arabic.</param>
public sealed record Language(string Code, string Name, string Culture, bool RightToLeft = false);

/// <summary>
/// The texts of the system in the language chosen for the whole installation. The texts are written in Serbian in the code and
/// the Serbian text is the key of its translation: <c>L("Mreža")</c>, or <c>L($"Prekid {id} je završen.")</c>, whose key is
/// <c>Prekid {0} je završen.</c>. A text without a translation is shown in English, and without that as it is written.
/// </summary>
public static class Lang
{
    public const string Source = "sr", Default = "en";

    public static readonly IReadOnlyList<Language> All =
    [
        new("en", "English", "en-US"),
        new("sr", "Srpski", "sr-Latn-RS"),
        new("es", "Español", "es-ES"),
        new("fr", "Français", "fr-FR"),
        new("de", "Deutsch", "de-DE"),
        new("pt", "Português", "pt-BR"),
        new("ru", "Русский", "ru-RU"),
        new("zh", "中文（简体）", "zh-CN"),
        new("ar", "العربية", "ar-EG", RightToLeft: true),
    ];

    private static volatile Language _current = All[0];
    [ThreadStatic] private static string? _speaking;
    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Catalogs = new();

    /// <summary>The language of the installation.</summary>
    public static Language Current => _current;

    /// <summary>The language that is being written now: another one inside <see cref="In{T}"/>, otherwise that of the installation.</summary>
    public static Language Speaking => Find(_speaking) ?? _current;

    private static readonly ConcurrentDictionary<string, CultureInfo> Cultures = new();

    private static volatile CultureInfo _culture = CultureOf(All[0]);

    /// <summary>For numbers and dates in the language of the installation.</summary>
    public static CultureInfo Culture => _culture;

    /// <summary>
    /// The culture of a language, with Latin separators and a plain minus where the culture would write others: numbers go also
    /// into drawings, maps and files, and an Arabic minus or decimal separator there would break them.
    /// </summary>
    public static CultureInfo CultureOf(Language language) => Cultures.GetOrAdd(language.Culture, name =>
    {
        var culture = CultureInfo.GetCultureInfo(name);
        var numbers = culture.NumberFormat;
        if (numbers.NegativeSign == "-" && numbers.NumberDecimalSeparator is "." or "," && numbers.PercentSymbol == "%") return culture;
        var plain = (CultureInfo)culture.Clone();
        var english = CultureInfo.GetCultureInfo("en-US").NumberFormat;
        var n = plain.NumberFormat;
        (n.NegativeSign, n.PositiveSign, n.PercentSymbol, n.PerMilleSymbol) = ("-", "+", "%", "‰");
        (n.NumberDecimalSeparator, n.NumberGroupSeparator) = (english.NumberDecimalSeparator, english.NumberGroupSeparator);
        (n.PercentDecimalSeparator, n.PercentGroupSeparator) = (english.PercentDecimalSeparator, english.PercentGroupSeparator);
        (n.CurrencyDecimalSeparator, n.CurrencyGroupSeparator) = (english.CurrencyDecimalSeparator, english.CurrencyGroupSeparator);
        (n.NumberNegativePattern, n.PercentNegativePattern, n.PercentPositivePattern) = (english.NumberNegativePattern, english.PercentNegativePattern, english.PercentPositivePattern);
        n.DigitSubstitution = DigitShapes.None;
        return CultureInfo.ReadOnly(plain);
    });

    /// <summary>Changed from here on for everything; an unknown code means the default language.</summary>
    public static Language Use(string? code)
    {
        var language = Find(code) ?? All[0];
        var culture = CultureOf(language);
        (_current, _culture) = (language, culture);
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        return language;
    }

    public static Language? Find(string? code) => All.FirstOrDefault(l => string.Equals(l.Code, code?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The text in the language of the installation.</summary>
    public static string L(string text) => Translate(_speaking ?? _current.Code, text);

    /// <summary>The text with its values in the language of the installation; the values are formatted after its custom.</summary>
    public static string L(ref LangText text) => text.Format(_speaking ?? _current.Code);

    /// <summary>
    /// What a function says in another language, on this thread only; for the Serbian names by which a file written in any
    /// language is read back. The function must not wait on anything.
    /// </summary>
    public static T In<T>(string code, Func<T> say)
    {
        var before = _speaking;
        _speaking = code;
        try { return say(); }
        finally { _speaking = before; }
    }

    /// <summary>When set, every text asked for is noted, to find those that the code names only through a variable.</summary>
    public static ConcurrentDictionary<string, byte>? Seen { get; set; }

    /// <summary>The text in a given language, for a test or a page of another language.</summary>
    public static string Translate(string code, string text)
    {
        if (Seen is { } seen && !string.IsNullOrEmpty(text)) seen.TryAdd(text, 0);
        if (string.IsNullOrEmpty(text)) return text;
        if (Fixes.TryGetValue(code, out var fixes) && fixes.TryGetValue(text, out var fixedText)) return fixedText;
        if (code == Source) return text;
        if (Catalog(code).TryGetValue(text, out var translated) && translated.Length > 0) return translated;
        if (code == Default) return text;
        if (Fixes.TryGetValue(Default, out var englishFixes) && englishFixes.TryGetValue(text, out var fixedEnglish)) return fixedEnglish;
        return Catalog(Default).TryGetValue(text, out var english) && english.Length > 0 ? english : text;
    }

    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> Fixes = new();

    /// <summary>
    /// Translations corrected by the people of the installation, by their Serbian text; they win over those that came with the
    /// system. Replaces the earlier corrections of the language.
    /// </summary>
    public static void Correct(string code, IReadOnlyDictionary<string, string> fixes)
    {
        if (fixes.Count == 0) Fixes.TryRemove(code, out _);
        else Fixes[code] = new Dictionary<string, string>(fixes, StringComparer.Ordinal);
    }

    /// <summary>The corrections of a language now in use.</summary>
    public static IReadOnlyDictionary<string, string> Corrections(string code) => Fixes.TryGetValue(code, out var fixes) ? fixes : new Dictionary<string, string>();

    /// <summary>The translation of a text as it came with the system, without corrections.</summary>
    public static string Original(string code, string text)
    {
        if (code == Source || string.IsNullOrEmpty(text)) return text;
        if (Catalog(code).TryGetValue(text, out var translated) && translated.Length > 0) return translated;
        return code != Default && Catalog(Default).TryGetValue(text, out var english) && english.Length > 0 ? english : text;
    }

    /// <summary>The places for values in a text, as <c>{0}</c> and <c>{1:0.0}</c>, sorted by their number; doubled braces are not places.</summary>
    public static IReadOnlyList<int> Holes(string text)
    {
        var holes = new List<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && i + 1 < text.Length && text[i + 1] == '{') { i++; continue; }
            if (text[i] != '{') continue;
            var end = i + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end])) end++;
            if (end > i + 1 && end < text.Length && text[end] is '}' or ',' or ':' && int.TryParse(text.AsSpan(i + 1, end - i - 1), out var hole))
                holes.Add(hole);
        }
        holes.Sort();
        return holes;
    }

    /// <summary>A translation that can take the values of its Serbian text: the same places, no more and no less, and braces in pairs.</summary>
    public static bool Fits(string key, string translation)
    {
        if (!Holes(key).Distinct().SequenceEqual(Holes(translation).Distinct())) return false;
        var values = Enumerable.Range(0, Holes(key).DefaultIfEmpty(-1).Max() + 1).Select(i => (object)i).ToArray();
        // A plain text, not one with values, may have single braces; then only the places are compared.
        return !Formats(key, values) || Formats(translation, values);
    }

    private static bool Formats(string text, object[] values)
    {
        try
        {
            _ = string.Format(CultureInfo.InvariantCulture, text, values);
            return true;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>The texts of a language, by their Serbian text; empty for one without a file.</summary>
    public static IReadOnlyDictionary<string, string> Catalog(string code) => Catalogs.GetOrAdd(code, Load);

    private static IReadOnlyDictionary<string, string> Load(string code)
    {
        var assembly = typeof(Lang).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith($".Languages.{code}.json", StringComparison.OrdinalIgnoreCase));
        if (name is null) return new Dictionary<string, string>();
        using var stream = assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream) ?? [];
    }
}

/// <summary>
/// Takes an interpolated text apart: the Serbian text with numbered holes is the key, the values are formatted into the
/// translation, which may put them in another order.
/// </summary>
[InterpolatedStringHandler]
public ref struct LangText
{
    [ThreadStatic] private static StringBuilder? _spare;
    private StringBuilder _key;
    private object?[] _values;
    private int _count;

    public LangText(int literalLength, int formattedCount)
    {
        _key = _spare ?? new StringBuilder(literalLength + formattedCount * 4);
        _spare = null;
        _key.Clear();
        _values = formattedCount == 0 ? [] : new object?[formattedCount];
        _count = 0;
    }

    public void AppendLiteral(string value)
    {
        foreach (var c in value)
            if (c is '{' or '}') _key.Append(c).Append(c);
            else _key.Append(c);
    }

    public void AppendFormatted<T>(T value) => Hole(value, 0, null);
    public void AppendFormatted<T>(T value, string? format) => Hole(value, 0, format);
    public void AppendFormatted<T>(T value, int alignment) => Hole(value, alignment, null);
    public void AppendFormatted<T>(T value, int alignment, string? format) => Hole(value, alignment, format);
    public void AppendFormatted(string? value) => Hole(value, 0, null);

    private void Hole(object? value, int alignment, string? format)
    {
        if (_count == _values.Length) Array.Resize(ref _values, Math.Max(4, _values.Length * 2));
        _key.Append('{').Append(_count);
        if (alignment != 0) _key.Append(',').Append(alignment);
        if (format is not null) _key.Append(':').Append(format);
        _key.Append('}');
        _values[_count++] = value;
    }

    /// <summary>The key, as the source text is written, with <c>{0}</c> for the first value and so on.</summary>
    public readonly string Key => _key.ToString();

    internal string Format(string code)
    {
        var key = _key.ToString();
        _spare = _key;
        var values = _count == _values.Length ? _values : _values[.._count];
        var culture = CultureInfo.CurrentCulture;
        var text = Lang.Translate(code, key);
        try { return string.Format(culture, text, values); }
        catch (FormatException) { return string.Format(culture, key, values); }
    }
}
