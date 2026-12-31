namespace SmartGrid.Core.Learning;

public enum OrderGap { Material, Quantity, Hours }

/// <summary>Where the words of the crew and the form of the order do not agree.</summary>
/// <param name="Name">The material, empty for the hours.</param>
/// <param name="Said">What the text says.</param>
/// <param name="Entered">What the form says, zero when there is nothing.</param>
public sealed record OrderFinding(OrderGap Gap, string Name, double Said, double Entered, string Unit = "");

/// <summary>
/// Compares the text of a finished order with what was entered beside it. A joint that nobody entered is missing in the warehouse and
/// in the next forecast of spare parts. Only what the text says plainly is compared; the rest is left alone.
/// </summary>
public static class OrderCheck
{
    /// <summary>So much may the hours differ before anybody is asked.</summary>
    private const double Hours = 0.5, Share = 0.25;

    public static IReadOnlyList<OrderFinding> Find(string text, IReadOnlyList<(string Name, double Quantity)> entered, double personHours, IReadOnlyList<(string Name, string Unit)> list)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var read = OrderFiller.Read(text, list);
        List<OrderFinding> found = [];
        foreach (var m in read.Materials)
        {
            var same = entered.Where(e => OrderFiller.Alike(e.Name, m.Name)).ToList();
            if (same.Count == 0) found.Add(new(OrderGap.Material, m.Name, m.Quantity, 0, m.Unit));
            // More than the text says is usual: nobody writes down every metre in a sentence.
            else if (same.Sum(e => e.Quantity) is var sum && sum < m.Quantity - 1e-6) found.Add(new(OrderGap.Quantity, m.Name, m.Quantity, sum, m.Unit));
        }
        if (read.PersonHours is { } hours && Math.Abs(hours - personHours) > Math.Max(Hours, Share * hours)) found.Add(new(OrderGap.Hours, "", hours, personHours));
        return found;
    }

    public static string Text(OrderFinding f) => f.Gap switch
    {
        OrderGap.Material => L($"U tekstu piše {f.Name}, {f.Said:0.###} {f.Unit}, a u materijalu toga nema."),
        OrderGap.Quantity => L($"U tekstu piše {f.Name}, {f.Said:0.###} {f.Unit}, a u materijalu je upisano {f.Entered:0.###}."),
        _ when f.Entered == 0 => L($"Po tekstu je bilo {f.Said:0.#} radnih sati, a nije upisan nijedan."),
        _ => L($"Po tekstu je bilo {f.Said:0.#} radnih sati, a upisano je {f.Entered:0.#}."),
    };
}
