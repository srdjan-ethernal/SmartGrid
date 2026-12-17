using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

/// <summary>Import of couplers, several medium voltages and the 110 and 35 kV network.</summary>
public class SupplyImportTests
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

    private static void Set(XLWorkbook book, string sheet, string id, string column, XLCellValue value)
    {
        var s = book.Worksheet(sheet);
        var row = s.Column(1).CellsUsed().First(c => c.GetString() == id).Address.RowNumber;
        s.Cell(row, s.Row(1).CellsUsed().First(c => c.GetString() == column).Address.ColumnNumber).Value = value;
    }

    [Fact]
    public void Supply_network_and_couplers_survive_export_and_import()
    {
        var first = Import(SupplyGrid.Centar());
        Assert.Empty(first.Errors);
        var model = first.Model!;
        var supply = model.Supply!;
        Assert.Equal(5, supply.Buses.Count);
        Assert.Equal(4, supply.Elements.Count(e => e.Kind == SupplyKind.Line));
        Assert.Single(supply.Elements, e => e.Kind == SupplyKind.Transformer && e.TargetPu == 1.04 && e.MaxTap == 10);
        Assert.Single(supply.Elements, e => e.Kind == SupplyKind.Coupler);
        Assert.Equal(3, supply.Elements.Count(e => e.Kind == SupplyKind.Substation));
        Assert.False(supply.SwitchById("SP35/C1").NormallyClosed);
        Assert.Equal(3000, supply.Infeeds[0].ShortCircuitMva);
        var coupler = Assert.Single(model.Branches, b => b.Coupler);
        Assert.Equal("A-B", coupler.Id);
        Assert.Equal(3, model.Feeders.Count);

        // The second pass must not change anything, so saved positions stay valid.
        var second = Import(model);
        Assert.Empty(second.Errors);
        Assert.Equal(EngineState.Fingerprint(model), EngineState.Fingerprint(second.Model!));
        Assert.Equal(supply.Switches, second.Model!.Supply!.Switches);
        Assert.Equal(supply.Elements, second.Model.Supply.Elements);

        var engine = new GridEngine(model, new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false);
        Assert.True(engine.Snapshot.Supply!.Flow.Converged);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
    }

    public static TheoryData<string, string, string, string, string> Mistakes() => new()
    {
        { "Napojne TS", "A", "VN sabirnica", "X9", "„X9“ ne postoji na listu VN sabirnice" },
        { "Napojne TS", "A", "Napon (kV)", "35", "mora da ima viši napon od napojne TS" },
        { "VN vodovi", "L1", "Do", "V", "različitog napona" },
        { "VN vodovi", "L1", "X (Ω)", "500", "nije moguća" },
        { "VN transformatori", "T110", "VN strana", "N", "VN strana mora da ima viši napon" },
        { "VN transformatori", "T110", "Ciljni napon (%)", "150", "nije moguća" },
        { "VN sabirnice", "S", "Šifra", "A1", "postoji i među stanicama srednjeg napona" },
        { "Spojna polja", "A-B", "Do", "C2", "mora da bude sabirnica istog postrojenja" },
        { "Spojna polja", "SP35", "Aparat: aparat", "Nema", "mora da ima prekidač ili rastavljač" },
        { "Napajanje", "Prenos", "VN sabirnica", "Q", "„Q“ ne postoji" },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public void Mistakes_in_the_supply_sheets_are_reported_with_their_place(string sheet, string id, string column, string value, string expected)
    {
        var result = Import(SupplyGrid.Centar(), b => Set(b, sheet, id, column, value));
        Assert.Null(result.Model);
        Assert.Contains(result.Errors, e => e.Text.Contains(expected) && e.Place.StartsWith(sheet));
    }

    [Fact]
    public void Supply_sheets_need_their_busbars_and_an_infeed()
    {
        var withoutBuses = Import(SupplyGrid.Centar(), b => b.Worksheet("VN sabirnice").Delete());
        Assert.Contains(withoutBuses.Errors, e => e.Text.Contains("nedostaje list „VN sabirnice“"));

        var withoutInfeed = Import(SupplyGrid.Centar(), b => b.Worksheet("Napajanje").Row(2).Delete());
        Assert.Contains(withoutInfeed.Errors, e => e.Place == "Napajanje" && e.Text.Contains("List je prazan"));
    }

    [Fact]
    public void Substation_without_supply_in_the_normal_state_is_fed_through_its_coupler()
    {
        var result = Import(SupplyGrid.Centar(), b =>
        {
            Set(b, "Napojne TS", "A", "VN: stanje", "Isključen");
            Set(b, "Spojna polja", "A-B", "Aparat: stanje", "Uključen");
        });
        Assert.Empty(result.Errors);
        Assert.Contains(result.Warnings, w => w.Text.Contains("Bez napajanja iz mreže 110 i 35 kV u osnovnom stanju: Centar T1"));
        var engine = new GridEngine(result.Model!, new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false);
        Assert.Equal(0, engine.Snapshot.CustomersOut);
        Assert.False(engine.Snapshot.Supply!.HasSupply(0));
    }

    [Fact]
    public void Closed_coupler_between_two_supplied_transformers_is_a_parallel()
    {
        var result = Import(SupplyGrid.Centar(), b => Set(b, "Spojna polja", "A-B", "Aparat: stanje", "Uključen"));
        Assert.Contains(result.Errors, e => e.Place.StartsWith("Spojna polja") && e.Text.Contains("Paralelno napajanje"));
    }

    [Fact]
    public void Stations_take_the_voltage_of_their_substation()
    {
        var model = new GridBuilder(10, "Dva napona")
            .Source("A", "TS 35/10", 0, 0, 12.5, 7).Source("B", "TS 110/20", 0, 100, 31.5, 10, kv: 20)
            .Station("A1", "A1", 100, 0, 800, 200, LoadProfile.Residential)
            .Station("B1", "B1", 100, 100, 800, 200, LoadProfile.Residential, kv: 20)
            .Station("B2", "B2", 200, 100, 800, 200, LoadProfile.Residential, kv: 20)
            .Feeder("FA", "A", "A1", 1, SampleGrid.Al150).Feeder("FB", "B", "B1", 1, SampleGrid.Al150)
            .Section("B1", "B2", 1, SampleGrid.Al150, remoteFrom: true)
            .Section("A1", "B2", 1, SampleGrid.Al150, openFrom: true)
            .Build();

        var result = Import(model, b =>
        {
            var s = b.Worksheet("Stanice");
            s.Column(s.Row(1).CellsUsed().First(c => c.GetString() == "Napon (kV)").Address.ColumnNumber).Clear(XLClearOptions.Contents);
        });
        Assert.Empty(result.Errors);
        Assert.Equal(20, result.Model!.Kv(result.Model.BusById("B2").Index));
        Assert.Equal(10, result.Model.Kv(result.Model.BusById("A1").Index));
        Assert.Contains(result.Warnings, w => w.Text.Contains("spaja mreže 10 i 20 kV"));

        var wrong = Import(model, b => Set(b, "Stanice", "B2", "Napon (kV)", 10));
        Assert.Contains(wrong.Errors, e => e.Text.Contains("napaja se iz TS 110/20, koja ima 20 kV"));
    }

    [Fact]
    public void Sample_with_supply_network_imports_cleanly_and_runs()
    {
        var result = Import(SampleGrid.CreateWithSupply());
        Assert.Empty(result.Messages);
        var engine = new GridEngine(result.Model!, new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false);
        var supply = engine.Snapshot.Supply!;
        Assert.True(supply.Flow.Converged);
        Assert.All(supply.Flow.VoltagePu, v => Assert.InRange(v, 0.95, 1.06));
        Assert.Equal(engine.Snapshot.Flow.SubstationKw.Sum() + supply.Flow.LossesKw, supply.Flow.InfeedKw.Sum(), 0);

        // TS Zapad has two feeders, so its loss belongs to neither of them.
        Assert.True(engine.OperateSupply(result.Model!.Supply!.SwitchById("TSZ-VN").Index, false, "test").Ok);
        var outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal(("TSZ-VN", ""), (outage.Device, outage.Feeder));
    }
}
