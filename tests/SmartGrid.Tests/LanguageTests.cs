using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using SmartGrid.Core;
using static SmartGrid.Core.Lang;
using Xunit.Abstractions;

namespace SmartGrid.Tests;

/// <summary>
/// The texts of the code, as <c>L("...")</c> and <c>L($"...")</c> write them, and their translations. The keys are worked out
/// from the source the same way <see cref="LangText"/> works them out at run time.
/// </summary>
public static class SourceTexts
{
    public static string Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "SmartGrid.slnx")) || Directory.Exists(Path.Combine(dir.FullName, "src", "SmartGrid.Core")))
                return dir.FullName;
        throw new DirectoryNotFoundException("The folder of the repository was not found.");
    }

    /// <summary>Every key, with the first place it is written.</summary>
    public static SortedDictionary<string, string> Collect(string root)
    {
        var keys = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories))
        {
            if (!(file.EndsWith(".cs") || file.EndsWith(".razor")) || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") || file.Contains("Migrations")) continue;
            var text = File.ReadAllText(file);
            foreach (var (key, at) in Find(text))
                keys.TryAdd(key, $"{Path.GetRelativePath(root, file)}:{text[..at].Count(c => c == '\n') + 1}");
            var excel = file.Contains($"SmartGrid.Import{Path.DirectorySeparatorChar}");
            var lines = text.Split('\n');
            for (var n = 0; n < lines.Length; n++)
                if (excel || lines[n].Contains("ExcelSheet") || lines[n].Contains("new(\""))
                    foreach (var name in Names(lines[n]))
                        keys.TryAdd(name, $"{Path.GetRelativePath(root, file)}:{n + 1}");
        }
        return keys;
    }

    /// <summary>
    /// Names of sheets, columns and choices of the Excel files: the code gives them to Workbooks as plain strings, and Workbooks
    /// translates them. Every plain string of a line that may be one, which is more than needed.
    /// </summary>
    public static IEnumerable<string> Names(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.StartsWith("//") || trimmed.StartsWith('*') || trimmed.StartsWith("[")) yield break;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/') yield break;
            if (line[i] == '\'') { i += line[i + 1] == '\\' ? 3 : 2; continue; }
            if (line[i] != '"') continue;
            var code = i > 0 && line[i - 1] is '$' or '@';
            var j = i;
            var value = Plain(line, ref j);
            if (value is null) yield break;
            if (!code && Name(value) && !(i >= 2 && line[(i - 2)..i] == "L(")) yield return value;
            i = j - 1;
        }
    }

    private static bool Name(string value) =>
        value.Count(char.IsLetter) >= 2 && !value.Contains('{') && !value.Contains('}') && !value.Contains("=>") && value[0] is not (')' or ',') && !value.Contains("://") && !value.Contains('\\')
        && (char.IsUpper(value[0]) || value.Contains(' ') || value.Any(c => "čćšžđČĆŠŽĐ".Contains(c)))
        && !value.All(c => char.IsUpper(c) || char.IsDigit(c) || c is '_' or ' ' or '-' or '.' or '/');

    public static IEnumerable<(string Key, int At)> Find(string text)
    {
        for (var i = text.IndexOf("L(", StringComparison.Ordinal); i >= 0; i = text.IndexOf("L(", i + 2, StringComparison.Ordinal))
        {
            if (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '.')) continue;
            var j = i + 2;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            string? key = null;
            if (j < text.Length && text[j] == '"') key = Plain(text, ref j);
            else if (j + 1 < text.Length && text[j] == '$' && text[j + 1] == '"') { j++; key = Interpolated(text, ref j); }
            if (key is null) continue;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            if (j < text.Length && text[j] == ')') yield return (key, i);
        }
    }

    /// <summary>A regular literal from its opening quote; null when it is not one.</summary>
    private static string? Plain(string text, ref int j)
    {
        var result = new StringBuilder();
        for (j++; j < text.Length; j++)
        {
            var c = text[j];
            if (c == '"') { j++; return result.ToString(); }
            if (c == '\n') return null;
            if (c == '\\') result.Append(Escape(text, ref j));
            else result.Append(c);
        }
        return null;
    }

    private static string? Interpolated(string text, ref int j)
    {
        var key = new StringBuilder();
        var hole = 0;
        for (j++; j < text.Length; j++)
        {
            var c = text[j];
            if (c == '"') { j++; return key.ToString(); }
            if (c == '\n') return null;
            if (c == '\\') { var e = Escape(text, ref j); key.Append(e.Replace("{", "{{").Replace("}", "}}")); continue; }
            if (c == '{' && j + 1 < text.Length && text[j + 1] == '{') { key.Append("{{"); j++; continue; }
            if (c == '}' && j + 1 < text.Length && text[j + 1] == '}') { key.Append("}}"); j++; continue; }
            if (c != '{') { key.Append(c); continue; }
            // A hole: the expression up to a comma or a colon outside of any brackets and strings, then the alignment and the format.
            j++;
            var depth = 0;
            int? comma = null, colon = null;
            var start = j;
            for (; j < text.Length; j++)
            {
                var d = text[j];
                if (d is '"' or '\'' || (d is '$' or '@' && j + 1 < text.Length && text[j + 1] == '"'))
                {
                    if (!SkipString(text, ref j)) return null;
                    continue;
                }
                if (d is '(' or '[' or '{') depth++;
                else if (d is ')' or ']') depth--;
                else if (d == '}') { if (depth == 0) break; depth--; }
                else if (depth == 0 && d == ',' && comma is null && colon is null) comma = j;
                else if (depth == 0 && d == ':' && colon is null && !(j + 1 < text.Length && text[j + 1] == ':') && !(j > 0 && text[j - 1] == ':'))
                {
                    colon = j;
                    // The format runs to the closing brace as it is.
                    while (j < text.Length && text[j] != '}') j++;
                    break;
                }
            }
            if (j >= text.Length) return null;
            key.Append('{').Append(hole++);
            if (comma is { } a)
            {
                var alignment = text[(a + 1)..(colon ?? j)].Trim();
                if (int.TryParse(alignment, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n != 0) key.Append(',').Append(n);
            }
            if (colon is { } f) key.Append(':').Append(text[(f + 1)..j]);
            key.Append('}');
            _ = start;
        }
        return null;
    }

    /// <summary>Steps over a string or a character literal inside a hole, ending on its last character.</summary>
    private static bool SkipString(string text, ref int j)
    {
        var verbatim = false;
        var interpolated = false;
        while (text[j] is '$' or '@') { verbatim |= text[j] == '@'; interpolated |= text[j] == '$'; j++; }
        var quote = text[j];
        if (quote == '"' && interpolated && !verbatim)
        {
            var k = j;
            if (Interpolated(text, ref k) is null) return false;
            j = k - 1;
            return true;
        }
        for (j++; j < text.Length; j++)
        {
            if (text[j] == '\\' && !verbatim) { j++; continue; }
            if (text[j] == quote)
            {
                if (verbatim && j + 1 < text.Length && text[j + 1] == quote) { j++; continue; }
                return true;
            }
            if (interpolated && text[j] == '{' && !(j + 1 < text.Length && text[j + 1] == '{'))
            {
                // A verbatim interpolated string: skip its holes roughly.
                var depth = 1;
                for (j++; j < text.Length && depth > 0; j++) depth += text[j] == '{' ? 1 : text[j] == '}' ? -1 : 0;
                j--;
            }
        }
        return false;
    }

    private static string Escape(string text, ref int j)
    {
        var c = text[++j];
        switch (c)
        {
            case 'n': return "\n";
            case 'r': return "\r";
            case 't': return "\t";
            case '0': return "\0";
            case 'a': return "\a";
            case 'b': return "\b";
            case 'f': return "\f";
            case 'v': return "\v";
            case 'e': return "\u001b";
            case 'u':
            {
                var code = text.Substring(j + 1, 4);
                j += 4;
                return ((char)int.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString();
            }
            case 'x':
            {
                var k = j + 1;
                while (k < text.Length && k - j <= 4 && Uri.IsHexDigit(text[k])) k++;
                var code = text[(j + 1)..k];
                j = k - 1;
                return ((char)int.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString();
            }
            default: return c.ToString();
        }
    }

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
}

public class LanguageTests(ITestOutputHelper output)
{
    [Fact]
    public void The_key_of_an_interpolated_text_is_the_Serbian_text_with_numbered_holes()
    {
        var count = 3;
        var at = new DateTime(2026, 12, 19, 14, 5, 0);
        var text = new LangText(0, 0);
        text.AppendLiteral("Ima ");
        text.AppendFormatted(count);
        text.AppendLiteral(" kvara {u} ");
        text.AppendFormatted(at, "HH:mm");
        Assert.Equal("Ima {0} kvara {{u}} {1:HH:mm}", text.Key);
        Assert.Equal("Ima 3 kvara {u} 14:05", L($"Ima {count} kvara {{u}} {at:HH:mm}"));
        Assert.Equal([("Ima {0} kvara {{u}} {1:HH:mm}", 0)], SourceTexts.Find("L($\"Ima {count} kvara {{u}} {at:HH:mm}\")"));
        Assert.Equal("Stanje {0}, {1,-5}", SourceTexts.Find("x = L($\"Stanje {(ok ? L(\"da\") : L(\"ne\"))}, {s.Name(\"a,b\"),-5}\");").First().Key);
        Assert.Contains(SourceTexts.Find("x = L($\"Stanje {(ok ? L(\"da\") : L(\"ne\"))}\");"), k => k.Key == "da");
        Assert.Empty(SourceTexts.Find("CALL(\"x\") Model.L(\"y\")"));
    }

    [Fact]
    public void A_translation_puts_the_values_in_its_own_order_and_a_missing_one_falls_back()
    {
        Assert.Equal("Mreža", Lang.Translate(Lang.Source, "Mreža"));
        Assert.Equal("nema takvog teksta", Lang.Translate("de", "nema takvog teksta"));
        Assert.Equal("en", Lang.Find("EN")!.Code);
        Assert.Null(Lang.Find("xx"));
        Assert.True(Lang.Find("ar")!.RightToLeft);
        Assert.Equal(Lang.All.Count, Lang.All.Select(l => l.Code).Distinct().Count());
    }

    [Fact]
    public void Every_language_file_reads_and_keeps_the_holes_of_its_texts()
    {
        var problems = new List<string>();
        foreach (var language in Lang.All.Where(l => l.Code != Lang.Source))
            foreach (var (key, value) in Lang.Catalog(language.Code))
            {
                if (value.Length == 0) continue;
                var holes = Holes(key);
                if (!holes.SetEquals(Holes(value))) problems.Add($"{language.Code}: „{key}“ → „{value}“");
                else
                    try { _ = string.Format(CultureInfo.InvariantCulture, value, [.. Enumerable.Range(0, holes.Count).Select(_ => (object)1)]); }
                    catch (FormatException) { problems.Add($"{language.Code}: „{value}“ is not a valid format"); }
            }
        Assert.True(problems.Count == 0, string.Join("\n", problems.Take(50)));
    }

    /// <summary>
    /// Every text of the code has a translation into every language. SMARTGRID_TEXTS_OUT=folder writes there, by language,
    /// the texts that still lack one.
    /// </summary>
    [Fact]
    public void Every_text_of_the_code_has_a_translation()
    {
        var root = SourceTexts.Root();
        var keys = SourceTexts.Collect(root);
        output.WriteLine($"Tekstova u kodu: {keys.Count}");
        var folder = Environment.GetEnvironmentVariable("SMARTGRID_TEXTS_OUT");
        var missing = new Dictionary<string, int>();
        foreach (var language in Lang.All.Where(l => l.Code != Lang.Source))
        {
            var catalog = Lang.Catalog(language.Code);
            var lacking = keys.Where(k => !catalog.TryGetValue(k.Key, out var v) || v.Length == 0).ToDictionary(k => k.Key, k => k.Value);
            missing[language.Code] = lacking.Count;
            output.WriteLine($"{language.Code}: nedostaje {lacking.Count}, višak {catalog.Keys.Count(k => !keys.ContainsKey(k))}");
            if (folder is not null)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, $"missing.{language.Code}.json"), JsonSerializer.Serialize(lacking, SourceTexts.Json));
            }
        }
        Assert.True(missing.Values.All(m => m == 0), string.Join(", ", missing.Where(m => m.Value > 0).Select(m => $"{m.Key}: {m.Value}")));
    }

    private static HashSet<string> Holes(string text)
    {
        var result = new HashSet<string>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && i + 1 < text.Length && text[i + 1] == '{') { i++; continue; }
            if (text[i] != '{') continue;
            var end = text.IndexOf('}', i);
            if (end < 0) break;
            result.Add(text[(i + 1)..end]);
            i = end;
        }
        return result;
    }
}
