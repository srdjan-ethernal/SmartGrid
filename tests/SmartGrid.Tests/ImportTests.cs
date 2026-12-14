using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

public class ImportTests
{
    private static ImportResult Import(GridModel model, Action<XLWorkbook>? edit = null)
    {
        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        edit?.Invoke(book);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        return ExcelNetwork.Import(stream, "datoteka");
    }

    private static ImportResult ImportSample(Action<XLWorkbook>? edit = null) => Import(SampleGrid.Create(), edit);

    private static int RowOf(IXLWorksheet sheet, string id, int column = 1) =>
        sheet.Column(column).CellsUsed().First(c => c.GetString() == id).Address.RowNumber;

    private static void Set(XLWorkbook book, string sheet, string id, string column, XLCellValue value)
    {
        var s = book.Worksheet(sheet);
        s.Cell(RowOf(s, id), s.Row(1).CellsUsed().First(c => c.GetString() == column).Address.ColumnNumber).Value = value;
    }

    public static TheoryData<bool> Networks() => [false, true];

    [Theory]
    [MemberData(nameof(Networks))]
    public void Exported_network_comes_back_unchanged(bool large)
    {
        var model = large ? LargeGrid.Create() : SampleGrid.Create();
        var result = Import(model);
        Assert.Empty(result.Errors);
        Assert.Equal(model.Name, result.Model!.Name);
        Assert.Equal(model.Diagram, result.Model.Diagram);
        Assert.Equal(model.Buses, result.Model.Buses);
        Assert.Equal(model.Branches, result.Model.Branches);
        Assert.Equal(model.Switches, result.Model.Switches);
        Assert.Equal(model.Substations, result.Model.Substations);
        Assert.Equal(model.Feeders, result.Model.Feeders);
        Assert.Equal(EngineState.Fingerprint(model), EngineState.Fingerprint(result.Model));
    }

    [Fact]
    public void Sample_has_no_warnings() => Assert.Empty(ImportSample().Messages);

    [Fact]
    public void Numbers_written_as_text_and_relaxed_headings_are_understood()
    {
        var result = ImportSample(b =>
        {
            Set(b, "Deonice", "Z11-Z12", "Dužina (km)", "0,75");
            Set(b, "Deonice", "Z12-Z13", "Dužina (km)", "0.85");
            b.Worksheet("Stanice").Cell(1, 1).Value = " SIFRA ";
            b.Worksheet("Deonice").Cell(1, 4).Value = "duzina";
            b.Worksheet("Stanice").Column(2).InsertColumnsBefore(1);
        });
        Assert.Empty(result.Errors);
        Assert.Equal(0.75, result.Model!.BranchById("Z11-Z12").LengthKm);
        Assert.Equal(0.85, result.Model.BranchById("Z12-Z13").LengthKm);
        Assert.Equal("Lipa 1", result.Model.BusById("Z11").Name);
    }

    public static TheoryData<string, string, string, string, string> Mistakes() => new()
    {
        { "Deonice", "Z11-Z12", "Dužina (km)", "abc", "nije broj" },
        { "Deonice", "Z11-Z12", "Dužina (km)", "", "Dužina (km): nedostaje vrednost" },
        { "Deonice", "Z11-Z12", "Dužina (km)", "-1", "nije moguća" },
        { "Deonice", "Z11-Z12", "Do", "Z99", "stanica „Z99“ ne postoji" },
        { "Deonice", "Z11-Z12", "Vod", "Al 70", "ne postoji na listu Vodovi" },
        { "Deonice", "Z11-Z12", "Početak: aparat", "Sklopka", "nije dozvoljeno" },
        { "Deonice", "Z11-Z12", "Početak: aparat", "", "Početak: aparat: nedostaje vrednost" },
        { "Deonice", "Z11-Z12", "Početak: oznaka", "Z12/Z13", "već postoji" },
        { "Deonice", "TSZ-Z11", "Početak: aparat", "Rastavljač", "mora da ima prekidač" },
        { "Stanice", "Z12", "Šifra", "Z11", "već postoji u redu" },
        { "Stanice", "Z12", "Šifra", "TSZ", "i među napojnim TS" },
        { "Stanice", "Z12", "Potrošača", "", "Potrošača: nedostaje vrednost" },
        { "Stanice", "Z12", "X", "", "nedostaju koordinate" },
        { "Vodovi", SampleGrid.Al95.Name, "Dozvoljena struja (A)", "", "Dozvoljena struja (A): nedostaje vrednost" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistake_is_reported_with_its_row(string sheet, string id, string column, string value, string expected)
    {
        var row = 0;
        var result = ImportSample(b =>
        {
            row = RowOf(b.Worksheet(sheet), id);
            Set(b, sheet, id, column, value == "" ? Blank.Value : value);
        });
        Assert.Null(result.Model);
        Assert.Contains(result.Errors, m => m.Text.Contains(expected) && (m.Place == $"{sheet}, red {row}" || m.Place.StartsWith("Deonice, red")));
        // One mistake must not be reported twice for the same cell.
        Assert.Equal(result.Errors.Count(), result.Errors.Distinct().Count());
        if (expected is "nije broj" or "nije dozvoljeno") Assert.Single(result.Errors);
    }

    [Fact]
    public void Loop_is_reported_with_the_sections_that_form_it()
    {
        var result = ImportSample(b => Set(b, "Deonice", "Z14-Z24", "Kraj: stanje", "Uključen"));
        var error = Assert.Single(result.Errors);
        Assert.StartsWith("Petlja", error.Text);
        foreach (var id in new[] { "Z14-Z24", "TSZ-Z11", "Z13-Z14", "TSZ-Z21", "Z23-Z24" }) Assert.Contains(id, error.Text);
        Assert.DoesNotContain("Z14-Z15", error.Text);
    }

    [Fact]
    public void Parallel_supply_names_both_substations()
    {
        var result = ImportSample(b => Set(b, "Deonice", "Z15-I15", "Početak: stanje", "Uključen"));
        Assert.Contains("Paralelno napajanje iz TS 35/10", Assert.Single(result.Errors).Text);
    }

    [Fact]
    public void Stations_without_normal_supply_are_left_out_and_listed()
    {
        var result = ImportSample(b => Set(b, "Deonice", "Z14-Z15", "Početak: stanje", "Isključen"));
        Assert.Contains("Z15", Assert.Single(result.Warnings).Text);
        Assert.DoesNotContain(result.Model!.Buses, b => b.Id == "Z15");
        Assert.Equal(0, Topology.Trace(result.Model, result.Model.NormalState()).CustomersOut(result.Model));
    }

    [Fact]
    public void Length_in_metres_is_noticed()
    {
        var result = ImportSample(b =>
        {
            var sheet = b.Worksheet("Deonice");
            foreach (var cell in sheet.Column(4).CellsUsed().Skip(1)) cell.Value = cell.GetDouble() * 100;
        });
        Assert.Contains(result.Messages, m => m.Text.Contains("Proveri jedinicu") || m.Text.Contains("nema rešenje"));
    }

    [Fact]
    public void Parallel_sections_get_designations_that_do_not_depend_on_the_order()
    {
        static GridModel Read(bool swap)
        {
            var file = LargeGrid.File(1, 2, 4);
            var original = file.Sections.First(s => s.From == "1A01");
            SectionRow[] twins = [original with { Row = 900, Id = "kabl 1" }, original with { Row = 901, Id = "kabl 2", Start = original.Start with { Closed = false } }];
            if (swap) Array.Reverse(twins);
            var result = NetworkBuilder.Build(file with { Sections = [.. file.Sections.Where(s => s != original), .. twins] }, []);
            Assert.Empty(result.Errors);
            return result.Model!;
        }
        foreach (var model in new[] { Read(false), Read(true) })
        {
            Assert.True(model.SwitchById("1A01/kabl 1").NormallyClosed);
            Assert.False(model.SwitchById("1A01/kabl 2").NormallyClosed);
        }
    }

    [Fact]
    public void Foreign_file_is_refused_politely()
    {
        var result = ExcelNetwork.Import(new MemoryStream("ovo nije Excel"u8.ToArray()), "x");
        Assert.Contains(".xlsx", Assert.Single(result.Errors).Text);
        using var empty = new XLWorkbook();
        empty.AddWorksheet("List1");
        using var stream = new MemoryStream();
        empty.SaveAs(stream);
        stream.Position = 0;
        Assert.Equal(5, ExcelNetwork.Import(stream, "x").Errors.Count(m => m.Text.StartsWith("Nedostaje list")));
    }
}
