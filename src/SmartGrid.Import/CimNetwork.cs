using System.Text.RegularExpressions;
using SmartGrid.Core;

namespace SmartGrid.Import;

/// <param name="File">The rows, also when the network cannot be used as it is, so that what is missing can be added in Excel.</param>
/// <param name="Facts">What was recognised in the files, for the person who has to judge whether it is right.</param>
public sealed record CimResult(ImportResult Result, NetworkFile? File, IReadOnlyList<string> Facts);

/// <summary>Imports a network from CIM: CGMES (IEC 61970-600) or a distribution model (IEC 61968-13), as one or more RDF/XML files or a zip archive.</summary>
public static partial class CimNetwork
{
    public static CimResult Import(IReadOnlyList<(string Name, Stream Content)> files, string fallbackName)
    {
        var messages = new List<ImportMessage>();
        if (CimDocument.Read(files, messages) is not { } document) return new(new(null, messages), null, []);
        var mapper = new CimMapper(document, messages);
        if (mapper.Map(fallbackName) is not { } file) return new(new(null, Ordered(messages)), null, mapper.Facts);
        var own = messages.Count;
        var result = NetworkBuilder.Build(file, messages);
        return new(new(result.Model, Ordered([.. messages.Take(own), .. Readable(messages.Skip(own), file)])), file, mapper.Facts);
    }

    private static List<ImportMessage> Ordered(IEnumerable<ImportMessage> messages) => [.. messages.OrderBy(m => m.Level)];

    /// <summary>The checks speak of rows in a workbook. Here an element has a name, and the same remark usually applies to many of them.</summary>
    private static IEnumerable<ImportMessage> Readable(IEnumerable<ImportMessage> messages, NetworkFile file)
    {
        var names = new Dictionary<string, Func<int, string?>>
        {
            ["Napojne TS"] = r => file.Sources[r].Id, ["Stanice"] = r => file.Stations[r].Id, ["Vodovi"] = r => file.Cables[r].Name,
            ["Deonice"] = r => file.Sections[r].Id, [NetworkBuilder.CouplerSheet] = r => file.Couplers![r].Id, [NetworkBuilder.PlantSheet] = r => file.Plants![r].Id,
            [NetworkBuilder.BusSheet] = r => file.Supply!.Buses[r].Id, [NetworkBuilder.LineSheet] = r => file.Supply!.Lines[r].Id,
            [NetworkBuilder.TransformerSheet] = r => file.Supply!.Transformers[r].Id, [NetworkBuilder.InfeedSheet] = r => file.Supply!.Infeeds[r].Id,
        };
        string? Name(string sheet, string row) => names.TryGetValue(sheet, out var get) ? get(int.Parse(row) - FirstRow) : null;

        foreach (var group in messages.Select(m => (Message: m, Place: RowPlace().Match(m.Place)))
            .GroupBy(x => (x.Message.Level, Sheet: x.Place.Success ? x.Place.Groups[1].Value : x.Message.Place, x.Message.Text)))
        {
            var places = group.Where(x => x.Place.Success).Select(x => Name(x.Place.Groups[1].Value, x.Place.Groups[2].Value) ?? "?").ToList();
            var text = RowText().Replace(group.Key.Text, m => Name(group.Key.Sheet, m.Groups[1].Value) is { } id ? L($"kod elementa {id}") : m.Value);
            yield return places.Count switch
            {
                0 => group.First().Message with { Text = text },
                1 => new(group.Key.Level, $"{group.Key.Sheet}, {places[0]}", text),
                _ => new(group.Key.Level, group.Key.Sheet, $"{text} {L($"Ukupno {places.Count}: {NetworkBuilder.List(places)}.")}"),
            };
        }
    }

    /// <summary>Rows are numbered as in a workbook, where the first one is the header.</summary>
    internal const int FirstRow = 2;

    [GeneratedRegex(@"^(.+), red (\d+)$")] private static partial Regex RowPlace();
    [GeneratedRegex(@"u redu (\d+)")] private static partial Regex RowText();
}
