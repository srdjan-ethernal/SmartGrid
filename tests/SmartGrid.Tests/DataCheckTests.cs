using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web.Installation;

namespace SmartGrid.Tests;

/// <summary>Data that a utility hands over before the first trial, looked at together.</summary>
public class DataCheckTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0);
    private static readonly Dictionary<string, byte[]> Filled = DataForms.Files().Where(f => f.Path.StartsWith(DataForms.Examples)).ToDictionary(f => f.Path.Split('/')[1], f => f.Content);
    private const string Network = "1 Mreža.xlsx", Signals = "2 Signali.xlsx", State = "3 Stanje aparata.xlsx", Points = "4 Merna mesta.xlsx", Demand = "5 Merenja potrošnje.xlsx", Assets = "6 Oprema.xlsx";

    private static DataReport Check(params (string Name, byte[] Content)[] files) => DataCheck.Run([.. files.Select(f => (f.Name, (Stream)new MemoryStream(f.Content)))], Now);

    /// <summary>The filled forms with some of them changed. Null removes a file.</summary>
    private static DataReport CheckWith(params (string Name, Func<byte[], byte[]?> Change)[] changes)
    {
        var files = new Dictionary<string, byte[]>(Filled);
        foreach (var (name, change) in changes)
            if (change(files[name]) is { } content) files[name] = content;
            else files.Remove(name);
        return Check([.. files.Select(f => (f.Key, f.Value))]);
    }

    private static Func<byte[], byte[]?> Edit(string sheet, Action<IXLWorksheet> edit) => content =>
    {
        using var book = new XLWorkbook(new MemoryStream(content));
        edit(book.Worksheet(sheet));
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        return stream.ToArray();
    };

    private static int Column(IXLWorksheet sheet, string name) => sheet.Row(1).CellsUsed().First(c => c.GetString() == name).Address.ColumnNumber;

    private static Func<byte[], byte[]?> Fill(string sheet, string column, XLCellValue value) => Edit(sheet, s =>
    {
        var c = Column(s, column);
        foreach (var row in s.RowsUsed().Skip(1)) row.Cell(c).Value = value;
    });

    private static Capability Capability(DataReport report, string title) => report.Capabilities.Single(c => c.Title.StartsWith(title));
    private static DataFinding Finding(DataReport report, string text) => Assert.Single(report.Findings, f => f.Text.Contains(text));

    [Fact]
    public void Filled_examples_belong_together_and_need_nothing_more()
    {
        var report = CheckWith();
        Assert.Empty(report.Findings);
        Assert.Equal(6, report.Files.Count);
        Assert.All(report.Files, f => Assert.True(f.Valid));
        Assert.All(report.Capabilities, c => Assert.Equal((c.Title, Readiness.Ready, ""), (c.Title, c.State, c.Missing)));
        Assert.True(report.CanStart);
        Assert.Contains("79 od 79", report.Files.Single(f => f.Kind == DataKind.State).Facts[^1]);
    }

    [Fact]
    public void Empty_forms_count_as_missing_and_not_as_mistakes()
    {
        var empty = DataForms.Files().Where(f => f.Path.StartsWith(DataForms.Forms)).Select(f => (f.Path.Split('/')[1], f.Content)).ToArray();
        Assert.Equal(Filled.Keys, empty.Select(f => f.Item1));
        var report = Check(empty);
        Assert.Empty(report.Files);
        Assert.Equal(6, report.Warnings);
        Assert.Contains("Nema datoteke mreže", Assert.Single(report.Findings, f => f.Level == MessageLevel.Error).Text);
        Assert.False(report.CanStart);
        Assert.Equal(10, report.Capabilities.Count);
    }

    [Fact]
    public void The_network_alone_is_enough_to_begin()
    {
        var report = Check(("bilo kako.xlsx", Filled[Network]));
        Assert.True(report.CanStart);
        Assert.Empty(report.Findings);
        Assert.Equal(Readiness.Ready, Capability(report, "Proračun").State);
        Assert.Equal(Readiness.Partial, Capability(report, "Nalaženje kvara").State);
        Assert.Equal(Readiness.Partial, Capability(report, "Prekidi").State);
        foreach (var title in (string[])["Nadzor", "Poređenje", "Prognoza", "Evidencija"])
        {
            Assert.Equal(Readiness.No, Capability(report, title).State);
            Assert.NotEqual("", Capability(report, title).Missing);
        }
    }

    [Fact]
    public void Two_files_of_the_same_kind_and_unknown_files_are_named()
    {
        var other = ExcelTables.Export(new ExcelSheet("Nešto drugo", ["A"], [["b"]]));
        var report = Check(("a.xlsx", Filled[Network]), ("b.xlsx", Filled[Network]), ("c.xlsx", other), ("d.xlsx", [1, 2, 3]));
        Assert.Equal("b.xlsx", Finding(report, "Već postoji datoteka iste vrste").Place);
        Assert.Equal(["c.xlsx", "d.xlsx"], report.Findings.Where(f => f.Text.Contains("nije prepoznata")).Select(f => f.Place));
        Assert.Equal("a.xlsx", Assert.Single(report.Files).Name);
    }

    [Fact]
    public void Network_from_cim_is_checked_with_the_rest()
    {
        var model = SampleGrid.Create();
        var positions = string.Join('\n', model.Switches.Where(s => s.IsOperable).Select(s => $"{s.Id};{(s.NormallyClosed ? "1" : "0")}"));
        var report = Check(("izvoz.zip", CimWriter.Export(model, Now)), ("stanje.csv", System.Text.Encoding.UTF8.GetBytes("Oznaka;Stanje\n" + positions)));
        Assert.True(report.CanStart);
        Assert.True(report.Files.Single(f => f.Kind == DataKind.State).Valid);
        Assert.Equal(Readiness.Ready, Capability(report, "Poređenje").State);
    }

    [Theory]
    [InlineData("Stanice", "Vršna snaga (kW)", 100, "Ista vršna snaga (100 kW) upisana je kod")]
    [InlineData("Stanice", "Potrošača", 50, "Isti broj potrošača (50) upisan je kod")]
    [InlineData("Deonice", "Dužina (km)", 1, "Ista dužina (1 km) upisana je kod")]
    public void One_value_everywhere_looks_like_a_placeholder(string sheet, string column, double value, string text)
    {
        var report = CheckWith((Network, Edit(sheet, s =>
        {
            var c = Column(s, column);
            foreach (var row in s.RowsUsed().Skip(1).Where(r => !r.Cell(c).IsEmpty() && r.Cell(c).Value.IsNumber && r.Cell(c).GetDouble() > 0)) row.Cell(c).Value = value;
        })));
        Assert.Equal(MessageLevel.Warning, Finding(report, text).Level);
        Assert.Equal(Readiness.Partial, Capability(report, "Proračun").State);
    }

    [Fact]
    public void Mistakes_in_the_network_do_not_hide_mistakes_in_other_files()
    {
        var report = CheckWith(
            (Network, Edit("Deonice", s => s.Cell(2, Column(s, "Dužina (km)")).Value = "nepoznato")),
            (Signals, Edit("Signali", s => s.Cell(2, Column(s, "Element")).Value = "NEMA-GA")),
            (Points, Edit("Merna mesta", s => s.Cell(2, Column(s, "Stanica")).Value = "TS-999")));
        Assert.False(report.CanStart);
        Assert.False(report.Files.Single(f => f.Kind == DataKind.Network).Valid);
        // Everything else in the signals belongs to the network, although it cannot be imported.
        Assert.Contains("(1): NEMA-GA", Finding(report, "Elementi koji ne postoje u datoteci mreže").Text);
        Assert.Contains("TS-999", Finding(report, "Stanice kojih nema u datoteci mreže").Text);
        Assert.Empty(report.Findings.Where(f => f.Kind is DataKind.State or DataKind.Demand or DataKind.Assets));
        Assert.All(report.Capabilities, c => Assert.Equal(Readiness.No, c.State));
    }

    [Fact]
    public void Positions_show_unknown_designations_and_a_wrong_normal_state()
    {
        var report = CheckWith((State, Edit("Stanje", s =>
        {
            s.Cell(2, 1).Value = "DRUGA-OZNAKA";
            s.Cell(3, 2).Value = s.Cell(3, 2).GetString() == "Uključen" ? "Isključen" : "Uključen";
        })));
        Assert.Contains("DRUGA-OZNAKA (red 2)", Finding(report, "Aparati kojih nema u datoteci mreže (1)").Text);
        Assert.Contains("(1)", Finding(report, "Nisu u osnovnom uklopnom stanju").Text);
        Finding(report, "Za 1 aparata mreže u datoteci nema stanja");
        Assert.Equal(Readiness.Ready, Capability(report, "Poređenje").State);

        var foreign = CheckWith((State, Edit("Stanje", s => { foreach (var row in s.RowsUsed().Skip(1)) row.Cell(1).Value = "X" + row.Cell(1).GetString(); })));
        Assert.Equal(Readiness.No, Capability(foreign, "Poređenje").State);
        Assert.Equal(79, Finding(foreign, "Aparati kojih nema").Items!.Count);
    }

    [Fact]
    public void Positions_of_the_supply_network_are_compared_too()
    {
        var model = SampleGrid.CreateWithSupply();
        bool[] all = [.. model.NormalState(), .. model.Supply!.NormalState()];
        var (state, _) = ExternalStateFile.Read(new MemoryStream(ExternalStateFile.Export(model, all, Now)), "stanje.xlsx");
        Assert.Equal((Enumerable.Range(0, all.Length).Count(model.IsOperable), 0), (ShadowCheck.Compare(model, all, null, state!.Positions).Compared, ShadowCheck.Compare(model, all, null, state.Positions).Missing));
    }

    [Fact]
    public void Missing_signals_and_addresses_leave_the_watching_partial()
    {
        var report = CheckWith((Signals, Edit("Signali", s =>
        {
            // The command of a switch is of no use without its position.
            var kind = Column(s, "Vrsta");
            var element = s.RowsUsed().Skip(1).First(r => r.Cell(kind).GetString() == "Zaštita").Cell(Column(s, "Element")).GetString();
            foreach (var row in s.RowsUsed().Skip(1).Where(r => r.Cell(Column(s, "Element")).GetString() == element).Reverse().ToList()) row.Delete();
        })));
        Assert.Equal(Readiness.Partial, Capability(report, "Nadzor").State);
        Assert.Contains("33 od 34", Capability(report, "Nadzor").Reason);
        Assert.Equal(Readiness.Partial, Capability(report, "Nalaženje kvara").State);

        var unaddressed = CheckWith((Signals, Fill("Veze", "Adresa uređaja", Blank.Value)));
        Finding(unaddressed, "Bez adrese uređaja");
        Assert.Contains("Adrese uređaja", Capability(unaddressed, "Nadzor").Missing);
    }

    [Fact]
    public void Metering_points_are_counted_against_the_customers_of_the_station()
    {
        var report = CheckWith((Points, Edit("Merna mesta", s =>
        {
            foreach (var row in s.RowsUsed().Skip(1).Where(r => r.Cell(2).GetString() == "Z11").Reverse().ToList()) row.Delete();
            var other = s.RowsUsed().Skip(1).Where(r => r.Cell(2).GetString() == "Z12").ToList();
            foreach (var row in other.Take(other.Count / 2)) row.Cell(2).Value = "Z13";
            s.RowsUsed().Skip(1).First(r => r.Cell(2).GetString() == "Z12").Cell(3).Value = "NN9";
        })));
        Assert.Contains("(1): Z11", Finding(report, "a nijedno merno mesto").Text);
        Assert.Contains("Z12 345", Finding(report, "se razlikuju (2 stanica)").Text);
        Assert.Contains("NN9 u Z12", Finding(report, "Izvodi kojih nema").Text);
        Assert.Equal(0, report.Errors);
    }

    [Fact]
    public void Demand_is_compared_with_the_stations_and_with_the_days_that_a_forecast_needs()
    {
        var report = CheckWith((Demand, Edit("Potrošnja", s =>
        {
            var feeders = s.RowsUsed().Skip(1).GroupBy(r => r.Cell(1).GetString()).Select(g => g.ToList()).ToList();
            foreach (var row in feeders[0]) foreach (var cell in row.Cells(3, 26)) cell.Value = cell.GetDouble() / 1000; // in MW
            foreach (var row in feeders[2]) row.Cell(1).Value = "Nepoznat izvod";
            foreach (var row in feeders[1].Skip(10).Reverse()) row.Delete();
        })));
        Finding(report, "Izmereni vrh izvoda se ne slaže");
        Assert.Contains("(10)", Finding(report, "Izvodi sa manje od 21 potpunih dana").Text);
        Assert.Contains("Nepoznat izvod", Finding(report, "Izvodi kojih nema").Text);
        Assert.Equal((Readiness.Partial, "Dovoljno dana ima 2 od 4 izvoda."), (Capability(report, "Prognoza").State, Capability(report, "Prognoza").Reason));
    }

    [Fact]
    public void Equipment_on_an_unknown_element_cannot_be_imported()
    {
        var report = CheckWith((Assets, Edit("Oprema", s => s.Cell(2, Column(s, "Element")).Value = "NEMA-GA")));
        Assert.Equal(MessageLevel.Error, Finding(report, "NEMA-GA (red 2)").Level);
        Assert.Equal(Readiness.Partial, Capability(report, "Evidencija").State);
        Assert.Equal("Proba može da počne, ali neki podaci još ne mogu da se uvezu.", DataReportFiles.Summary(report));
    }

    [Fact]
    public void Documents_are_valid_word_files()
    {
        var report = CheckWith((Network, Fill("Stanice", "Vršna snaga (kW)", 1)), (State, Edit("Stanje", s => s.Cell(2, 1).Value = "Loš znak \u0001 <&>")));
        foreach (var content in new[] { DataReportFiles.Word(report), DataReportFiles.Word(Check()), DataForms.Files().First(f => f.Path == DataForms.ListName).Content })
        {
            using var document = WordprocessingDocument.Open(new MemoryStream(content), false);
            Assert.Empty(new OpenXmlValidator().Validate(document).Select(e => $"{e.Path?.XPath}: {e.Description}"));
        }
        using var word = WordprocessingDocument.Open(new MemoryStream(DataReportFiles.Word(report)), false);
        var text = word.MainDocumentPart!.Document!.Body!.InnerText;
        Assert.Contains("Ista vršna snaga", text);
        Assert.Contains("Delimično", text);

        using var book = new XLWorkbook(new MemoryStream(DataReportFiles.Excel(report)));
        Assert.Equal(report.Findings.Count, book.Worksheet("Nalazi").RowsUsed().Count() - 1);
        Assert.Equal(report.Findings.Sum(f => f.Items?.Count ?? 0), book.Worksheet("Pojedinačno").RowsUsed().Count() - 1);
    }

    // ---- without the application -----------------------------------------------------------------------

    [Fact]
    public void Folder_is_checked_from_the_command_line()
    {
        var folder = Directory.CreateTempSubdirectory("dms-podaci-").FullName;
        try
        {
            int Run(string path, out string said)
            {
                var output = new StringWriter();
                var code = DataCommands.CheckFolder(path, output, TimeProvider.System);
                said = output.ToString();
                return code;
            }
            Assert.Equal(2, Run(Path.Combine(folder, "nema"), out _));
            Assert.Equal(2, Run(folder, out _));

            foreach (var (name, content) in Filled) File.WriteAllBytes(Path.Combine(folder, name), content);
            File.WriteAllText(Path.Combine(folder, "~$1 Mreža.xlsx"), "");
            File.WriteAllText(Path.Combine(folder, "beleške.docx"), "");
            using (File.Open(Path.Combine(folder, Network), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) // open in Excel
                Assert.Equal(0, Run(folder, out _));
            // The report of the previous check is not taken for data.
            Assert.Equal(0, Run(folder, out var said));
            Assert.Contains("Svi dostavljeni podaci mogu da se uvezu. Grešaka: 0, upozorenja: 0.", said);
            Assert.Equal(2, Directory.GetFiles(Path.Combine(folder, DataCommands.ReportFolder)).Length);

            File.Delete(Path.Combine(folder, Network));
            Assert.Equal(1, Run(folder, out said));
            Assert.Contains("još ne može da počne", said);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void Forms_never_replace_files_that_somebody_may_have_filled_in()
    {
        var folder = Directory.CreateTempSubdirectory("dms-obrasci-").FullName;
        try
        {
            Assert.Equal(0, DataCommands.WriteForms(folder, TextWriter.Null));
            var network = Path.Combine(folder, DataForms.Forms, Network);
            File.WriteAllText(network, "popunjeno");
            var output = new StringWriter();
            Assert.Equal(0, DataCommands.WriteForms(folder, output));
            Assert.Contains("Novih datoteka: 0, postojećih koje nisu menjane: 13", output.ToString());
            Assert.Equal("popunjeno", File.ReadAllText(network));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
