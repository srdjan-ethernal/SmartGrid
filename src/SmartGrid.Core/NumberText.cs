using System.Globalization;
using System.Text;

namespace SmartGrid.Core;

/// <summary>
/// Reads a number that a person wrote, in any of the languages of the system: <c>1,5</c> and <c>1.5</c>, <c>1.234,5</c> and
/// <c>1,234.5</c>, <c>1 234,5</c>, Arabic digits and separators. A number that could be read two ways, as <c>1,500</c>, which is
/// one and a half in Serbian and fifteen hundred in English, is never guessed: it is refused with the reason, unless the
/// separator is the decimal one of the language of the installation.
/// </summary>
public static class NumberText
{
    /// <summary>The number, or null with the reason why it is not one.</summary>
    public static double? Read(string? text, out string? problem, CultureInfo? culture = null)
    {
        problem = null;
        culture ??= CultureInfo.CurrentCulture;
        var plain = Plain(text);
        if (plain.Length == 0)
        {
            problem = L("nedostaje vrednost");
            return null;
        }
        var commas = plain.Count(c => c == ',');
        var points = plain.Count(c => c == '.');
        string? invariant;
        if (commas > 0 && points > 0)
        {
            // The last one is the decimal separator, the other one only groups thousands.
            var (decimalMark, group) = plain.LastIndexOf(',') > plain.LastIndexOf('.') ? (',', '.') : ('.', ',');
            invariant = plain.Count(c => c == decimalMark) == 1 ? Grouped(plain[..plain.IndexOf(decimalMark)], group) is { } whole
                ? whole + "." + plain[(plain.IndexOf(decimalMark) + 1)..] : null : null;
        }
        else if (commas + points > 1)
        {
            // 1.234.567 or 1,234,567: only groups.
            invariant = Grouped(plain, commas > 0 ? ',' : '.');
        }
        else if (commas + points == 1)
        {
            var mark = commas == 1 ? ',' : '.';
            var at = plain.IndexOf(mark);
            var (before, after) = (plain[..at].TrimStart('-', '+'), plain[(at + 1)..]);
            var looksGrouped = after.Length == 3 && after.All(char.IsAsciiDigit) && before.Length is >= 1 and <= 3 && before[0] != '0';
            var decimalHere = culture.NumberFormat.NumberDecimalSeparator == mark.ToString();
            if (looksGrouped && !decimalHere)
            {
                problem = L($"„{text!.Trim()}“ može da bude {before}{after} ili {before}{culture.NumberFormat.NumberDecimalSeparator}{after}: upiši broj bez razdvajanja hiljada");
                return null;
            }
            invariant = plain.Replace(',', '.');
        }
        else invariant = plain;
        if (invariant is not null && double.TryParse(invariant, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out var value) && double.IsFinite(value))
            return value;
        problem = L($"„{text!.Trim()}“ nije broj");
        return null;
    }

    public static double? Read(string? text, CultureInfo? culture = null) => Read(text, out _, culture);

    /// <summary>Without spaces that group thousands, marks of the direction of writing and other digits than the Latin ones.</summary>
    private static string Plain(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var plain = new StringBuilder(text.Length);
        foreach (var c in text.Trim())
        {
            if (c is ' ' or '\u00A0' or '\u202F' or '\u2009' or '\'' or '’' or '\u061C' or '\u200E' or '\u200F') continue;
            if (c is >= '\u0660' and <= '\u0669') plain.Append((char)('0' + c - '\u0660'));
            else if (c is >= '\u06F0' and <= '\u06F9') plain.Append((char)('0' + c - '\u06F0'));
            else if (c == '\u066B') plain.Append(',');            // Arabic decimal separator
            else if (c == '\u066C') continue;                     // Arabic thousands separator
            else if (c is '\u2212' or '\u2013') plain.Append('-');
            else plain.Append(c);
        }
        // Arabic decimal separator counts as a comma above; a point beside it would group thousands, as in 1.234٫5.
        return plain.ToString();
    }

    /// <summary>The digits without the separator of thousands, when every group after the first has three digits.</summary>
    private static string? Grouped(string text, char group)
    {
        var parts = text.Split(group);
        var first = parts[0].TrimStart('-', '+');
        if (first.Length is 0 or > 3 || !first.All(char.IsAsciiDigit) || parts.Skip(1).Any(p => p.Length != 3 || !p.All(char.IsAsciiDigit))) return null;
        return string.Concat(parts);
    }
}
