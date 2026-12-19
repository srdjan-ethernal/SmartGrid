using SmartGrid.Web.Data;

namespace SmartGrid.Web.Components.Grid;

/// <summary>Something written down while the outage lasted: from the journal of the network or from an order.</summary>
public sealed record ReplayEntry(DateTime Time, string Source, string Text, bool Alarm = false);

/// <summary>The outage at one moment.</summary>
/// <param name="Dark">Stations without supply at that moment, by identifier.</param>
/// <param name="Happened">What was written down since the moment before.</param>
public sealed record ReplayFrame(DateTime Time, IReadOnlySet<string> Dark, int Customers, IReadOnlyList<ReplayEntry> Happened);

/// <summary>An outage played back: a frame for every moment in which something changed.</summary>
/// <param name="Stations">Every station that was without supply at some moment, in the order it lost supply.</param>
public sealed record OutageReplay(int Outage, IReadOnlyList<ReplayFrame> Frames, IReadOnlyList<string> Stations)
{
    /// <summary>A long outage with a busy journal is still played in steps that one can follow.</summary>
    public const int MaxFrames = 400;

    public static OutageReplay Create(OutageRow outage, IEnumerable<ReplayEntry> entries, DateTime now)
    {
        var end = outage.EndedAt ?? now;
        var stations = outage.Stations.OrderBy(s => s.From).ThenBy(s => s.Position).ToList();
        var written = entries.OrderBy(e => e.Time).ToList();
        // Moments in which supply changed always have a frame. The journal adds its own, as long as there is room.
        var supply = stations.SelectMany(s => s.To is { } to ? [s.From, to] : new[] { s.From }).Append(outage.StartedAt).Append(end)
            .Where(t => t >= outage.StartedAt && t <= end).ToHashSet();
        var times = new SortedSet<DateTime>(supply);
        foreach (var e in written.Where(e => e.Time > outage.StartedAt && e.Time < end))
        {
            if (times.Count >= MaxFrames) break;
            times.Add(e.Time);
        }

        var frames = new List<ReplayFrame>(times.Count);
        var next = 0;
        foreach (var t in times)
        {
            var happened = new List<ReplayEntry>();
            // What came before the first moment belongs to it, and what came after the last one to the last.
            while (next < written.Count && (written[next].Time <= t || t == times.Max)) happened.Add(written[next++]);
            var dark = stations.Where(s => s.From <= t && (s.To is not { } to || t < to)).ToList();
            frames.Add(new(t, dark.Select(s => s.Station).ToHashSet(StringComparer.OrdinalIgnoreCase), dark.DistinctBy(s => s.Station).Sum(s => s.Customers), happened));
        }
        return new(outage.Id, frames, [.. stations.Select(s => s.Station).Distinct(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>The frame shown at a moment: the last one that is not after it.</summary>
    public int At(DateTime time)
    {
        var index = 0;
        while (index + 1 < Frames.Count && Frames[index + 1].Time <= time) index++;
        return index;
    }

    /// <summary>
    /// Whether a journal entry is about this outage: it names the outage, its feeder, its device, its section or one of
    /// its stations. The journal of a large network holds a lot else at the same time.
    /// </summary>
    public static bool About(OutageRow outage, string text)
    {
        if (Names(text, $"prekid {outage.Id}") || Names(text, L($"prekid {outage.Id}"))) return true;
        IEnumerable<string> names = [outage.Feeder, outage.Device, outage.Section ?? "", .. outage.Stations.Select(s => s.Station)];
        return names.Where(n => n.Length > 1).Distinct(StringComparer.OrdinalIgnoreCase).Any(n => Names(text, n));
    }

    /// <summary>The name as a whole word, so that Z1 is not found in Z15.</summary>
    private static bool Names(string text, string name)
    {
        for (var i = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(name, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = i + name.Length;
            if ((i == 0 || !char.IsLetterOrDigit(text[i - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end]))) return true;
        }
        return false;
    }
}
