namespace SmartGrid.Core.Learning;

/// <summary>A call, as the search for those that come back sees it.</summary>
/// <param name="Who">Metering point, telephone or address: whatever tells that it is the same customer. Empty when nothing does.</param>
/// <param name="Kind">What is reported.</param>
public sealed record KnownCall(int Id, string Who, string Kind, string Station, DateTime At, DateTime? Closed, string Resolution);

/// <summary>A customer who reports the same again after it was said to be solved.</summary>
/// <param name="Calls">The oldest first.</param>
/// <param name="Solved">How it was solved each time, without repeating the same words.</param>
public sealed record ReturningCall(string Who, string Kind, string Station, IReadOnlyList<KnownCall> Calls, IReadOnlyList<string> Solved)
{
    /// <summary>So many times it came back after it had been closed.</summary>
    public int Returns => Calls.Count(c => Calls.Any(p => p.Closed is { } closed && closed <= c.At));
}

/// <summary>
/// Finds calls that were closed and came back. Each of them alone looks solved; only together they show that the cause was not found.
/// Several calls on the same day are one, because a customer without supply calls until somebody answers.
/// </summary>
public static class ReturningCalls
{
    public const int Days = 90, Least = 3;

    public static IReadOnlyList<ReturningCall> Find(IEnumerable<KnownCall> calls, DateTime now) =>
        [.. calls.Where(c => c.Who != "" && c.At >= now.AddDays(-Days)).GroupBy(c => (c.Who, c.Kind, c.Station)).Select(g => Of([.. g.OrderBy(c => c.At)])).OfType<ReturningCall>()
            .OrderByDescending(r => r.Returns).ThenByDescending(r => r.Calls[^1].At)];

    private static ReturningCall? Of(List<KnownCall> all)
    {
        var days = all.GroupBy(c => c.At.Date).Select(g => g.Last()).ToList();
        if (days.Count < Least) return null;
        var found = new ReturningCall(days[0].Who, days[0].Kind, days[0].Station, days, [.. all.Select(c => c.Resolution.Trim()).Where(r => r != "").Distinct(StringComparer.OrdinalIgnoreCase)]);
        return found.Returns >= Least - 1 ? found : null;
    }

    /// <summary>The same customer, by the best that is known of them.</summary>
    public static string Who(string meteringPoint, string phone, string address)
    {
        if (meteringPoint.Trim() is { Length: > 0 } point) return "m:" + point.ToUpperInvariant();
        var digits = new string([.. phone.Where(char.IsAsciiDigit)]);
        // The country code is sometimes written and sometimes not.
        if (digits.Length >= 6) return "t:" + digits[^Math.Min(8, digits.Length)..];
        var place = string.Join(' ', LanguageTasks.Plain(address).Split([' ', ',', '.'], StringSplitOptions.RemoveEmptyEntries));
        // A street without a number is many customers.
        return place.Any(char.IsDigit) && place.Any(char.IsLetter) ? "a:" + place : "";
    }
}
