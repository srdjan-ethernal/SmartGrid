namespace SmartGrid.Import;

/// <summary>The result of the data check for people: a Word document to read, and an Excel list to work through.</summary>
public static class DataReportFiles
{
    /// <summary>In Word. The workbook has all of them.</summary>
    private const int MostRows = 100;

    public static string Name(Readiness state) => state switch { Readiness.Ready => "Može", Readiness.Partial => "Delimično", _ => "Ne može" };
    public static string Name(MessageLevel level) => level == MessageLevel.Error ? "Greška" : "Upozorenje";
    public static string Name(DataKind? kind) => kind is { } k ? DataCheck.Name(k) : "Datoteka";

    /// <summary>One sentence for the top of the page and of the document.</summary>
    public static string Summary(DataReport report) => !report.CanStart ? "Sa ovim podacima proba još ne može da počne."
        : report.Errors > 0 ? "Proba može da počne, ali neki podaci još ne mogu da se uvezu."
        : report.Warnings > 0 ? "Svi dostavljeni podaci mogu da se uvezu. Upozorenja treba pogledati pre probe."
        : "Svi dostavljeni podaci mogu da se uvezu.";

    public static byte[] Word(DataReport report)
    {
        var document = new WordDocument()
            .Title("Provera podataka za probu", $"{(report.Network == "" ? "Mreža nije pročitana" : report.Network)}, {report.At:dd.MM.yyyy. HH:mm}")
            .Paragraph($"{Summary(report)} Grešaka: {report.Errors:N0}, upozorenja: {report.Warnings:N0}.")
            .Paragraph("Provera ne menja podatke i ne zna da li su tačni. Pokazuje šta nedostaje, šta se među datotekama ne slaže i šta izgleda neobično.")
            .Heading("Šta može da se isproba")
            .Table(["Mogućnost", "Ocena", "Zašto", "Šta nedostaje"], report.Capabilities.Select(c => new[] { c.Title, Name(c.State), c.Reason, c.Missing }), 24, 11, 37, 28)
            .Heading("Dostavljene datoteke");
        if (report.Files.Count == 0) document.Paragraph("Nijedna datoteka nije prepoznata.");
        else document.Table(["Podaci", "Datoteka", "Uvoz", "Sadržaj"], report.Files.Select(f => new[] { DataCheck.Name(f.Kind), f.Name, f.Valid ? "Može" : "Ne može", string.Join("; ", f.Facts) }), 18, 24, 10, 48);

        foreach (var (level, title) in new[] { (MessageLevel.Error, "Greške"), (MessageLevel.Warning, "Upozorenja") })
        {
            var found = report.Findings.Where(f => f.Level == level).ToList();
            document.Heading($"{title} ({found.Count:N0})");
            if (found.Count == 0) document.Paragraph(level == MessageLevel.Error ? "Nema grešaka." : "Nema upozorenja.");
            else document.Table(["Podaci", "Mesto", "Opis"], found.Take(MostRows).Select(f => new[] { Name(f.Kind), f.Place, f.Text }), 18, 20, 62);
            if (found.Count > MostRows) document.Paragraph($"Prikazano je prvih {MostRows}. Sve su u Excel izveštaju.");
        }
        return document.Heading("Granice za upozorenja").Paragraph("Ove granice su naša pretpostavka, a ne propis:").List(DataCheck.Limits).Save();
    }

    public static byte[] Excel(DataReport report) => ExcelTables.Export(
        new("Mogućnosti", ["Mogućnost", "Ocena", "Zašto", "Šta nedostaje"], report.Capabilities.Select(c => new object?[] { c.Title, Name(c.State), c.Reason, c.Missing })),
        new("Nalazi", ["Broj", "Vrsta", "Podaci", "Mesto", "Opis"], report.Findings.Select((f, i) => new object?[] { i + 1, Name(f.Level), Name(f.Kind), f.Place, f.Text })),
        new("Pojedinačno", ["Nalaz broj", "Podaci", "Element"], report.Findings.SelectMany((f, i) => (f.Items ?? []).Select(item => new object?[] { i + 1, Name(f.Kind), item }))),
        new("Datoteke", ["Podaci", "Datoteka", "Uvoz", "Sadržaj"], report.Files.Select(f => new object?[] { DataCheck.Name(f.Kind), f.Name, f.Valid ? "Može" : "Ne može", string.Join("; ", f.Facts) })));
}
