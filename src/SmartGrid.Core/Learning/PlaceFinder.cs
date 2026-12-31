namespace SmartGrid.Core.Learning;

/// <summary>Something in the network that a person has named. Exactly one of them is set.</summary>
public sealed record NamedPlace(Bus? Bus = null, Feeder? Feeder = null, Branch? Branch = null, Switch? Switch = null)
{
    public string Id => Bus?.Id ?? Feeder?.Id ?? Branch?.Id ?? Switch?.Id ?? "";
    public string Text => Bus is { } b ? b.Id == b.Name || b.Name == "" ? b.Id : $"{b.Id} {b.Name}" : Id;
}

/// <summary>Finds what somebody has named the way people do: by the identifier, by the name, in another case of the word, with a letter wrong.</summary>
public static class PlaceFinder
{
    /// <returns>Null when nothing is close enough, or when several things are equally close.</returns>
    public static NamedPlace? Find(GridModel model, string text)
    {
        var wanted = LanguageTasks.Plain(text).Trim();
        foreach (var word in new[] { "stanica ", "stanici ", "izvod ", "izvodu ", "trafostanica ", "station ", "substation ", "feeder ", "deonica ", "section ", "ts " })
            if (wanted.StartsWith(word, StringComparison.Ordinal) && wanted.Length > word.Length + 1) wanted = wanted[word.Length..].Trim();
        if (wanted.Length == 0) return null;
        bool Is(string id) => LanguageTasks.Plain(id) == wanted;
        if (model.Buses.FirstOrDefault(b => Is(b.Id)) is { } byId) return new(byId);
        if (model.Feeders.FirstOrDefault(f => Is(f.Id)) is { } feeder) return new(Feeder: feeder);
        if (model.Switches.FirstOrDefault(s => Is(s.Id)) is { } sw) return new(Switch: sw);
        if (model.Branches.FirstOrDefault(b => Is(b.Id) || Is($"{model.Buses[Math.Max(0, Math.Min(b.To, model.Buses.Count - 1))].Id}-{model.Buses[Math.Min(b.From, model.Buses.Count - 1)].Id}")) is { } branch) return new(Branch: branch);
        if (model.Buses.Where(b => Is(b.Name)).ToList() is { Count: 1 } same) return new(same[0]);
        // Identifiers must be exact. A name may be bent or mistyped: "Livnici" for "Livnica".
        if (wanted.Length < 4 || wanted.Any(char.IsDigit) && !wanted.Any(char.IsWhiteSpace)) return null;
        var near = model.Buses.Where(b => b.Name.Length > 2).Select(b => (Bus: b, Far: Distance(wanted, LanguageTasks.Plain(b.Name)))).Where(x => x.Far <= Math.Max(1, wanted.Length / 4)).OrderBy(x => x.Far).Take(2).ToList();
        return near.Count == 1 || near.Count == 2 && near[0].Far < near[1].Far ? new(near[0].Bus) : null;
    }

    /// <summary>Names that begin alike, to offer when nothing was found.</summary>
    public static IReadOnlyList<Bus> Similar(GridModel model, string text)
    {
        var start = LanguageTasks.Plain(text).Trim();
        if (start.Length < 2) return [];
        start = start[..Math.Min(start.Length, 4)];
        return [.. model.Buses.Where(b => LanguageTasks.Plain(b.Name).Contains(start, StringComparison.Ordinal) || LanguageTasks.Plain(b.Id).StartsWith(start, StringComparison.Ordinal)).Take(5)];
    }

    /// <summary>How many letters have to be added, removed or changed. Digits must agree, so that Breza 1 never becomes Breza 2.</summary>
    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 3 || !a.Where(char.IsDigit).SequenceEqual(b.Where(char.IsDigit))) return int.MaxValue;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var (before, first) = (row[0], i);
            row[0] = first;
            for (var j = 1; j <= b.Length; j++)
            {
                var change = before + (a[i - 1] == b[j - 1] ? 0 : 1);
                (before, row[j]) = (row[j], Math.Min(change, Math.Min(row[j], row[j - 1]) + 1));
            }
        }
        return row[b.Length];
    }
}
