namespace SmartGrid.Import;

/// <summary>The result of the data check for people: a Word document to read, and an Excel list to work through.</summary>
public static class DataReportFiles
{
    /// <summary>In Word. The workbook has all of them.</summary>
    private const int MostRows = 100;

    public static string Name(Readiness state) => state switch { Readiness.Ready => L("Može"), Readiness.Partial => L("Delimično"), _ => L("Ne može") };
    public static string Name(MessageLevel level) => level == MessageLevel.Error ? L("Greška") : L("Upozorenje");
    public static string Name(DataKind? kind) => kind is { } k ? DataCheck.Name(k) : L("Datoteka");

    /// <summary>One sentence for the top of the page and of the document.</summary>
    public static string Summary(DataReport report) => !report.CanStart ? L("Sa ovim podacima proba još ne može da počne.")
        : report.Errors > 0 ? L("Proba može da počne, ali neki podaci još ne mogu da se uvezu.")
        : report.Warnings > 0 ? L("Svi dostavljeni podaci mogu da se uvezu. Upozorenja treba pogledati pre probe.")
        : L("Svi dostavljeni podaci mogu da se uvezu.");

    public static byte[] Word(DataReport report)
    {
        var document = new WordDocument()
            .Title(L("Provera podataka za probu"), $"{(report.Network == "" ? L("Mreža nije pročitana") : report.Network)}, {ShowDayTime(report.At)}")
            .Paragraph(L($"{Summary(report)} Grešaka: {report.Errors:N0}, upozorenja: {report.Warnings:N0}."))
            .Paragraph(L("Provera ne menja podatke i ne zna da li su tačni. Pokazuje šta nedostaje, šta se među datotekama ne slaže i šta izgleda neobično."))
            .Heading(L("Šta može da se isproba"))
            .Table([L("Mogućnost"), L("Ocena"), L("Zašto"), L("Šta nedostaje")], report.Capabilities.Select(c => new[] { c.Title, Name(c.State), c.Reason, c.Missing }), 24, 11, 37, 28)
            .Heading(L("Dostavljene datoteke"));
        if (report.Files.Count == 0) document.Paragraph(L("Nijedna datoteka nije prepoznata."));
        else document.Table([L("Podaci"), L("Datoteka"), L("Uvoz"), L("Sadržaj")], report.Files.Select(f => new[] { DataCheck.Name(f.Kind), f.Name, f.Valid ? L("Može") : L("Ne može"), string.Join("; ", f.Facts) }), 18, 24, 10, 48);

        foreach (var (level, title) in new[] { (MessageLevel.Error, L("Greške")), (MessageLevel.Warning, L("Upozorenja")) })
        {
            var found = report.Findings.Where(f => f.Level == level).ToList();
            document.Heading($"{title} ({found.Count:N0})");
            if (found.Count == 0) document.Paragraph(level == MessageLevel.Error ? L("Nema grešaka.") : L("Nema upozorenja."));
            else document.Table([L("Podaci"), L("Mesto"), L("Opis")], found.Take(MostRows).Select(f => new[] { Name(f.Kind), f.Place, f.Text }), 18, 20, 62);
            if (found.Count > MostRows) document.Paragraph(L($"Prikazano je prvih {MostRows}. Sve su u Excel izveštaju."));
        }
        return document.Heading(L("Granice za upozorenja")).Paragraph(L("Ove granice su naša pretpostavka, a ne propis:")).List(DataCheck.Limits).Save();
    }

    public static byte[] Excel(DataReport report) => ExcelTables.Export(
        new("Mogućnosti", ["Mogućnost", "Ocena", "Zašto", "Šta nedostaje"], report.Capabilities.Select(c => new object?[] { c.Title, Name(c.State), c.Reason, c.Missing })),
        new("Nalazi", ["Broj", "Vrsta", "Podaci", "Mesto", "Opis"], report.Findings.Select((f, i) => new object?[] { i + 1, Name(f.Level), Name(f.Kind), f.Place, f.Text })),
        new("Pojedinačno", ["Nalaz broj", "Podaci", "Element"], report.Findings.SelectMany((f, i) => (f.Items ?? []).Select(item => new object?[] { i + 1, Name(f.Kind), item }))),
        new("Datoteke", ["Podaci", "Datoteka", "Uvoz", "Sadržaj"], report.Files.Select(f => new object?[] { DataCheck.Name(f.Kind), f.Name, f.Valid ? L("Može") : L("Ne može"), string.Join("; ", f.Facts) })));
}
