namespace SmartGrid.Core.Learning;

/// <summary>One finished job, for the estimate of the next one.</summary>
/// <param name="Text">What was to be done and what was done.</param>
/// <param name="Place">What kind of place it was: station, section, switch, or empty.</param>
/// <param name="Hours">From the beginning to the end of the work, zero when it is not known.</param>
public sealed record PastJob(int Id, string Kind, string Text, string Place, double Hours, double PersonHours, IReadOnlyList<(string Name, string Unit, double Quantity)> Materials);

/// <param name="Usual">The middle quantity of the jobs that needed it.</param>
/// <param name="Jobs">In so many of the similar jobs it was used.</param>
public sealed record NeededMaterial(string Name, string Unit, double Usual, int Jobs);

/// <summary>What such a job usually takes.</summary>
/// <param name="Jobs">The similar jobs it rests on, the most similar first.</param>
/// <param name="Hours">The middle length, null when too few have both ends written down.</param>
/// <param name="Long">Three quarters of the jobs were done in this time.</param>
public sealed record JobNeed(IReadOnlyList<int> Jobs, double? Hours, double? Long, double? PersonHours, IReadOnlyList<NeededMaterial> Materials);

/// <summary>
/// Says from finished work orders how long a job will take and what to bring. It looks for orders with the same words and the same kind of
/// place, and takes the middle of what they really took. With fewer than three such orders it says nothing.
/// </summary>
public static class JobNeeds
{
    public const int Least = 3;
    private const int Most = 12;
    /// <summary>So much of the best match a job must reach to count as similar.</summary>
    private const double Near = 0.45;
    /// <summary>A material that fewer of them needed is not worth carrying.</summary>
    private const double Often = 0.4;

    public static JobNeed? Find(string text, string kind, string place, IReadOnlyList<PastJob> past)
    {
        if (Similar(text, kind, place, past) is not { Count: >= Least } near) return null;
        var hours = near.Where(p => p.Hours is > 0 and <= 72).Select(p => p.Hours).Order().ToList();
        var people = near.Where(p => p.PersonHours > 0).Select(p => p.PersonHours).Order().ToList();
        var materials = near.SelectMany(p => p.Materials.GroupBy(m => m.Name.Trim(), StringComparer.OrdinalIgnoreCase).Select(g => (Name: g.Key, g.First().Unit, Quantity: g.Sum(m => m.Quantity))))
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= Math.Max(2, Often * near.Count))
            .Select(g => new NeededMaterial(g.First().Name, g.First().Unit, Middle([.. g.Select(m => m.Quantity).Order()], 0.5), g.Count())).OrderByDescending(m => m.Jobs).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
        if (hours.Count < Least && people.Count < Least && materials.Count == 0) return null;
        return new([.. near.Select(p => p.Id)], hours.Count < Least ? null : Middle(hours, 0.5), hours.Count < Least ? null : Middle(hours, 0.75), people.Count < Least ? null : Middle(people, 0.5), materials);
    }

    /// <summary>Finished jobs with the same words and the same kind of place, the most similar first.</summary>
    public static IReadOnlyList<PastJob> Similar(string text, string kind, string place, IReadOnlyList<PastJob> past)
    {
        // A cable repair says nothing about how long an inspection of a cable lasts.
        var same = past.Where(p => p.Kind == kind && (place == "" || p.Place == "" || p.Place == place)).ToList();
        if (same.Count < Least || string.IsNullOrWhiteSpace(text)) return [];
        // Where it is says nothing about what it takes.
        var what = string.Join(' ', text.Split([' ', ',', ':', '/', '-'], StringSplitOptions.RemoveEmptyEntries).Where(w => !w.Any(char.IsDigit)));
        var hits = new TextSearch([.. same.Select(p => p.Text)]).Find(what, Most);
        if (hits.Count == 0) return [];
        var best = hits.Max(h => h.Score);
        return [.. hits.Where(h => h.Score >= Near * best).Select(h => same[h.Doc])];
    }

    private static double Middle(IReadOnlyList<double> sorted, double part)
    {
        var at = part * (sorted.Count - 1);
        var low = (int)at;
        return low + 1 < sorted.Count ? sorted[low] + (at - low) * (sorted[low + 1] - sorted[low]) : sorted[low];
    }
}
