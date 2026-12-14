using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

/// <summary>
/// A network of the size of a real distribution area: 8 substations, 64 feeders and about 1200 stations,
/// with laterals, tee joints without apparatus and ties between neighbouring feeders.
/// </summary>
internal static class LargeGrid
{
    private static readonly SectionEnd None = new(null, SwitchKind.Fixed, false, true);
    private static SectionEnd Manual(bool closed = true) => new(null, SwitchKind.LoadBreak, false, closed);
    private static SectionEnd Remote(bool closed = true) => new(null, SwitchKind.LoadBreak, true, closed);

    public static NetworkFile File(int substations = 8, int feeders = 8, int trunk = 14)
    {
        var random = new Random(7);
        var sources = new List<SourceRow>();
        var stations = new List<StationRow>();
        var sections = new List<SectionRow>();
        for (var s = 0; s < substations; s++)
        {
            sources.Add(new(s + 2, $"TS{s + 1}", $"TS 35/10 Broj {s + 1}", 20, 8, null, null));
            for (var f = 0; f < feeders; f++)
            {
                var feeder = $"{s + 1}{(char)('A' + f)}";
                string? previous = null;
                for (var i = 1; i <= trunk; i++)
                {
                    var id = $"{feeder}{i:00}";
                    var tee = i is 5 or 9;
                    Station(id, tee);
                    if (previous is null) Section($"TS{s + 1}", id, "Kabl", new(null, SwitchKind.CircuitBreaker, true, true), Manual(), feeder);
                    else Section(previous, id, i > 8 ? "Uže" : "Kabl", Plain(i - 1) ? None : Manual(), tee ? None : i % 4 == 0 ? Remote() : Manual());
                    previous = id;
                    // A lateral behind every tee and one more ordinary lateral.
                    if (i is 5 or 9 or 11)
                    {
                        var from = id;
                        for (var k = 1; k <= 1 + random.Next(3); k++)
                        {
                            var lateral = $"{id}.{k}";
                            Station(lateral, false);
                            Section(from, lateral, "Uže", tee && k == 1 ? None : Manual(), Manual());
                            from = lateral;
                        }
                    }
                }
            }
        }
        // Ends of neighbouring feeders, then middles of feeders that belong to neighbouring substations.
        for (var s = 0; s < substations; s++)
        {
            for (var f = 0; f < feeders; f++)
            {
                var feeder = $"{s + 1}{(char)('A' + f)}";
                if (f + 1 < feeders) Section($"{feeder}{trunk:00}", $"{s + 1}{(char)('B' + f)}{trunk:00}", "Kabl", Remote(false), Manual());
                if (s + 1 < substations) Section($"{feeder}08", $"{s + 2}{(char)('A' + f)}08", "Kabl", Remote(false), Remote());
            }
        }
        return new NetworkFile("Velika mreža", 10, DiagramKind.Automatic, sources, stations,
            [new(2, "Kabl", 0.206, 0.112, 300), new(3, "Uže", 0.413, 0.36, 235)], sections);

        static bool Plain(int i) => i is 5 or 9;

        void Station(string id, bool tee) => stations.Add(new(stations.Count + 2, id, tee ? "Račva" : $"Stanica {id}",
            tee ? 0 : random.Next(40, 220), 0.95, tee ? 0 : random.Next(5, 250), (LoadProfile)random.Next(3),
            !tee && random.Next(6) == 0 ? 50 : 0, null, null));

        void Section(string from, string to, string cable, SectionEnd start, SectionEnd end, string? feeder = null) =>
            sections.Add(new(sections.Count + 2, null, from, to, Math.Round(0.2 + random.NextDouble() * 0.5, 3), cable, feeder, start, end));
    }

    public static GridModel Create()
    {
        var result = NetworkBuilder.Build(File(), []);
        Assert.Empty(result.Errors);
        return result.Model!;
    }
}
