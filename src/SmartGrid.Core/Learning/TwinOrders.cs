namespace SmartGrid.Core.Learning;

/// <summary>An open order, as far as it matters for the question whether it is the same work as another.</summary>
/// <param name="Tie">The outage, equipment or periodic job it belongs to. Two different ones cannot be the same work.</param>
public sealed record OpenWork(int Id, string Element, string Kind, string Title, string Tie, DateTime? Planned);

/// <param name="Common">Words both titles have.</param>
public sealed record TwinOrder(int First, int Second, IReadOnlyList<string> Common);

/// <summary>Finds two open orders for the same work: the same place, the same kind and nearly the same words.</summary>
public static class TwinOrders
{
    private const double Alike = 0.6;
    /// <summary>The same inspection a month later is not the same work.</summary>
    private const int DaysApart = 14;
    private static readonly HashSet<string> Empty = ["stan", "trafo", "deon", "izvo", "nalo", "hitn", "potr", "subs", "sect", "feed", "work", "orde", "urge", "with", "from", "nako", "posl"];

    public static IReadOnlyList<TwinOrder> Find(IEnumerable<OpenWork> orders)
    {
        List<TwinOrder> found = [];
        foreach (var group in orders.Where(o => o.Element != "").GroupBy(o => (o.Element, o.Kind)))
        {
            var all = group.OrderBy(o => o.Id).Select(o => (Order: o, Words: Words(o.Title, o.Element))).ToList();
            var used = new HashSet<int>();
            for (var j = 1; j < all.Count; j++)
                for (var i = 0; i < j; i++)
                {
                    var (a, b) = (all[i], all[j]);
                    if (used.Contains(b.Order.Id) || used.Contains(a.Order.Id)) continue;
                    if (a.Order.Tie != "" && b.Order.Tie != "" && a.Order.Tie != b.Order.Tie) continue;
                    if (a.Order.Planned is { } p && b.Order.Planned is { } q && Math.Abs((p - q).TotalDays) > DaysApart) continue;
                    var common = a.Words.Where(w => b.Words.Keys.Any(k => Same(k, w.Key))).ToList();
                    var fewer = Math.Min(a.Words.Count, b.Words.Count);
                    // One common word is too little, unless it is all that either of them says.
                    if (common.Count == 0 || common.Count < Alike * Math.Max(a.Words.Count, b.Words.Count) && (common.Count < 2 || common.Count < fewer)) continue;
                    found.Add(new(a.Order.Id, b.Order.Id, [.. common.Select(c => c.Value)]));
                    (_, _) = (used.Add(a.Order.Id), used.Add(b.Order.Id));
                }
        }
        return found;
    }

    /// <summary>"Fuse" and "fuses" are one word as well.</summary>
    private static bool Same(string a, string b) => a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal);

    /// <summary>By the beginning of the word, because the endings change.</summary>
    private static Dictionary<string, string> Words(string title, string element)
    {
        var result = new Dictionary<string, string>();
        foreach (var word in title.Replace(element, " ", StringComparison.OrdinalIgnoreCase).Split([' ', ',', '.', ':', ';', '-', '/', '(', ')', '„', '“', '"'], StringSplitOptions.RemoveEmptyEntries))
        {
            var plain = LanguageTasks.Plain(word);
            if (plain.Length < 4 || plain.Any(char.IsDigit) || Empty.Contains(plain[..4]) || Empty.Contains(plain[..Math.Min(5, plain.Length)])) continue;
            result.TryAdd(plain[..Math.Min(5, plain.Length)], word.ToLowerInvariant());
        }
        return result;
    }
}
