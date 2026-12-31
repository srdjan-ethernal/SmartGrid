using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>What a utility hands over before the first trial.</summary>
public enum DataKind { Network, Signals, State, MeteringPoints, Demand, Assets }

/// <param name="Items">Everything the finding is about, when there is more of it than fits the text.</param>
public sealed record DataFinding(DataKind? Kind, MessageLevel Level, string Place, string Text, IReadOnlyList<string>? Items = null);

/// <param name="Valid">The file could be imported as it is.</param>
/// <param name="Facts">What is in it, for the person who has to judge whether that is right.</param>
public sealed record DataFile(DataKind Kind, string Name, bool Valid, IReadOnlyList<string> Facts);

public enum Readiness { Ready, Partial, No }

/// <summary>One thing that can be tried with the data.</summary>
/// <param name="Missing">What would make it better, empty when nothing.</param>
public sealed record Capability(string Title, Readiness State, string Reason, string Missing = "");

public sealed record DataReport(DateTime At, string Network, IReadOnlyList<DataFile> Files, IReadOnlyList<Capability> Capabilities, IReadOnlyList<DataFinding> Findings)
{
    public int Errors => Findings.Count(f => f.Level == MessageLevel.Error);
    public int Warnings => Findings.Count(f => f.Level == MessageLevel.Warning);
    /// <summary>The network can be imported, so a trial can begin.</summary>
    public bool CanStart => Capabilities.Any(c => c.State != Readiness.No);
}

/// <summary>Designations of one network.</summary>
/// <param name="Elements">Sections, and elements of the supply network.</param>
/// <param name="Above">Only elements of the supply network.</param>
internal sealed record KnownNames(HashSet<string> Stations, HashSet<string> Substations, HashSet<string> Switches, HashSet<string> Elements,
    HashSet<string> Feeders, HashSet<string> Above, HashSet<string> SupplyBuses, HashSet<string> Plants);

/// <summary>
/// Reads all the files together and says what can be done with them. Every file is checked by its own import, and then
/// whether the files speak of the same network. Nothing is stored, and no database is needed.
/// </summary>
public static partial class DataCheck
{
    // Our own limits. They only decide what people are asked to look at again.
    private const double SameShare = 0.5, EnoughPositions = 0.95, LittleLoad = 0.1;
    private const int SameFrom = 10;
    private const double MinKwPerCustomer = 0.2, MaxKwPerCustomer = 15, CustomerDifference = 0.2, MinPeakShare = 0.3, MaxPeakShare = 1.2;
    private const int ManyItems = 5000;

    /// <summary>For the report, so that nobody takes them for rules of the utility.</summary>
    public static IReadOnlyList<string> Limits =>
    [
        L($"Isti podatak kod više od {SameShare * 100:0}% stanica ili deonica (kada ih je bar {SameFrom}) javlja se kao moguća zamena za nepoznat podatak."),
        L($"Uobičajena vršna snaga je od {MinKwPerCustomer:0.#} do {MaxKwPerCustomer:0} kW po domaćinstvu."),
        L($"Broj mernih mesta i broj potrošača jedne stanice smeju da se razlikuju do {CustomerDifference * 100:0}%."),
        L($"Izmereni vrh izvoda treba da bude od {MinPeakShare * 100:0}% do {MaxPeakShare * 100:0}% zbira vršnih snaga njegovih stanica."),
        L($"Poređenje sa postojećim sistemom ima smisla kada se prepozna najmanje {EnoughPositions * 100:0}% aparata."),
    ];

    public static string Name(DataKind kind) => kind switch
    {
        DataKind.Network => L("Mreža"),
        DataKind.Signals => L("Spisak signala"),
        DataKind.State => L("Stanje iz postojećeg sistema"),
        DataKind.MeteringPoints => L("Merna mesta"),
        DataKind.Demand => L("Merenja potrošnje"),
        _ => L("Oprema"),
    };

    /// <summary>What is in a file, by its sheets. Null when it is none of ours.</summary>
    public static DataKind? Recognise(string name, Stream content)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return extension is ".csv" or ".txt" ? DataKind.State : extension is ".xml" or ".rdf" or ".zip" ? DataKind.Network : Recognise(Sheets(content).Names);
    }

    /// <summary>What a sheet may be called in a file: as the code names it, or in the language of the installation.</summary>
    private static IEnumerable<string> Names(string sheet) => new[] { sheet, Workbooks.Say(sheet), Workbooks.SheetName(sheet) }.Select(Workbooks.Key).Distinct();

    private static DataKind? Recognise(HashSet<string> sheets)
    {
        bool Has(string sheet) => Names(sheet).Any(sheets.Contains);
        return Has("Deonice") || Has("Stanice") ? DataKind.Network
            : Has("Signali") ? DataKind.Signals
            : Has("Merna mesta") ? DataKind.MeteringPoints
            : Has("Potrošnja") || Has("Temperatura") ? DataKind.Demand
            : Has("Oprema") ? DataKind.Assets
            : Has(ExternalStateFile.Sheet) ? DataKind.State : null;
    }

    /// <summary>
    /// Names of the sheets, and whether anything has been entered in them. Opening a large workbook just to see that would take as long as importing it.
    /// </summary>
    private static (HashSet<string> Names, bool Empty) Sheets(Stream content)
    {
        try
        {
            using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (Load("xl/workbook.xml") is not { } book) return ([], false);
            var targets = Load("xl/_rels/workbook.xml.rels")?.Descendants().Where(e => e.Name.LocalName == "Relationship")
                .ToDictionary(e => (string?)e.Attribute("Id") ?? "", e => (string?)e.Attribute("Target") ?? "") ?? [];
            var sheets = book.Descendants().Where(e => e.Name.LocalName == "sheet").Select(e => (Name: Workbooks.Key((string?)e.Attribute("name") ?? ""),
                Target: targets.GetValueOrDefault(e.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value ?? "", ""))).ToList();
            // These are filled in from the start.
            string[] given = [.. Names("Uputstvo"), .. Names("Podešavanja"), .. Names("Mreža")];
            return ([.. sheets.Select(s => s.Name)], sheets.Count > 0 && sheets.Where(s => !given.Contains(s.Name))
                .All(s => zip.GetEntry(s.Target.StartsWith('/') ? s.Target[1..] : $"xl/{s.Target}") is { } sheet && !HasRows(sheet)));

            XDocument? Load(string path)
            {
                using var part = zip.GetEntry(path)?.Open();
                return part is null ? null : XDocument.Load(part);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException) { return ([], false); }
        finally { content.Position = 0; }
    }

    /// <summary>Any value below the header.</summary>
    private static bool HasRows(ZipArchiveEntry sheet)
    {
        using var part = sheet.Open();
        using var xml = XmlReader.Create(part);
        var row = 0;
        while (xml.Read())
            if (xml.NodeType != XmlNodeType.Element) continue;
            else if (xml.LocalName == "row") row = int.TryParse(xml.GetAttribute("r"), out var given) ? given : row + 1;
            else if (xml.LocalName is "v" or "is" && row > 1) return true;
        return false;
    }

    /// <param name="files">Streams that can be read more than once.</param>
    public static DataReport Run(IReadOnlyList<(string Name, Stream Content)> files, DateTime at)
    {
        var check = new Check();
        var known = new List<(DataKind Kind, string Name, Stream Content)>();
        foreach (var (name, content) in files)
            if (Recognise(name, content) is { } kind)
            {
                if (IsExcel(name) && Sheets(content).Empty) check.Add(kind, MessageLevel.Warning, name, L("Obrazac nije popunjen, pa se računa kao da ga nema."));
                else known.Add((kind, name, content));
            }
            else check.Add(null, MessageLevel.Error, name, L("Vrsta podataka nije prepoznata. Koristi datoteku iz kompleta obrazaca i ne menjaj nazive listova."));

        foreach (var group in known.GroupBy(k => k.Kind).OrderBy(g => g.Key))
        {
            var all = group.ToList();
            // A network in CIM usually comes in several files, everything else in one.
            var used = group.Key == DataKind.Network && !all.Any(f => IsExcel(f.Name)) ? all : [all.FirstOrDefault(f => IsExcel(f.Name), all[0])];
            foreach (var extra in all.Except(used))
                check.Add(group.Key, MessageLevel.Error, extra.Name, L($"Već postoji datoteka iste vrste ({Name(group.Key)}): {used[0].Name}. Ova nije proverena. Ostavi samo jednu."));
            check.Read(group.Key, [.. used.Select(f => (f.Name, f.Content))]);
        }
        return check.Report(at);
    }

    private static bool IsExcel(string name) => Path.GetExtension(name).Equals(".xlsx", StringComparison.OrdinalIgnoreCase);

    private static string List(IEnumerable<string> items) => NetworkBuilder.List(items);
}
