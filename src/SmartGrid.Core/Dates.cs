using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SmartGrid.Core;

/// <summary>
/// How dates are written in the language of the installation, or of the customer who is being answered: Serbian keeps "25.12.2026.", English writes "12/25/2026",
/// and so on. Times stay on the 24-hour clock, as is usual in a control room.
/// </summary>
public static partial class Dates
{
    private sealed record Patterns(string Day, string Short);

    private static readonly ConcurrentDictionary<string, Patterns> Known = new();

    private static Patterns Current => Known.GetOrAdd(Lang.Speaking.Code, code =>
    {
        if (code == Lang.Source) return new("dd.MM.yyyy.", "dd.MM.");
        var day = CultureInfo.GetCultureInfo(Lang.Find(code)!.Culture).DateTimeFormat.ShortDatePattern;
        var shortDay = Year().Replace(day, "");
        return new(day, shortDay == "" ? day : shortDay);
    });

    /// <summary>The year with the separator next to it, at the start or at the end of a date pattern.</summary>
    [GeneratedRegex(@"^y+[^dMy]*|[^dMy]*y+$")]
    private static partial Regex Year();

    public static string DayFormat => Current.Day;
    public static string DayTimeFormat => Current.Day + " HH:mm";
    public static string DayTimeSecFormat => Current.Day + " HH:mm:ss";
    public static string ShortFormat => Current.Short;
    public static string ShortTimeFormat => Current.Short + " HH:mm";

    public static string ShowDay(object? value) => Show(value, DayFormat);
    public static string ShowDayTime(object? value) => Show(value, DayTimeFormat);
    public static string ShowDayTimeSec(object? value) => Show(value, DayTimeSecFormat);
    public static string ShowShort(object? value) => Show(value, ShortFormat);
    public static string ShowShortTime(object? value) => Show(value, ShortTimeFormat);

    private static string Show(object? value, string format) =>
        value is IFormattable f ? f.ToString(format, Lang.Speaking == Lang.Current ? CultureInfo.CurrentCulture : Lang.CultureOf(Lang.Speaking)) : value?.ToString() ?? "";
}
