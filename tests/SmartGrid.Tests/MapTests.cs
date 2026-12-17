using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

public class MapTests
{
    [Fact]
    public void Sample_is_on_the_map_in_degrees_with_true_distances()
    {
        var model = SampleGrid.Create();
        var map = Assert.IsType<MapLayout>(model.Map);
        Assert.True(map.Degrees);
        Assert.All(map.Buses, p => Assert.True(map.Bounds.Contains(p)));

        // Z11-Z12 is 0,6 km long; the invented places keep it near that.
        var (a, b) = (map.Buses[model.BusById("Z11").Index], map.Buses[model.BusById("Z12").Index]);
        var metres = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y)) / map.UnitsPerMetre;
        Assert.InRange(metres, 400, 900);
    }

    [Fact]
    public void Tiles_cover_the_view_at_one_zoom()
    {
        var map = SampleGrid.Create().Map!;
        var tiles = map.Tiles(map.Bounds, map.Bounds.Width);
        Assert.Single(tiles.Select(t => t.Zoom).Distinct());
        Assert.InRange(tiles[0].Zoom, 12, 16);
        Assert.InRange(tiles.Count, 2, 60);
        Assert.All(map.Buses, p => Assert.Contains(tiles, t => t.Area.Contains(p)));

        // Closer in, the tiles are smaller.
        var close = new DiagramRect(map.Buses[0].X - 250, map.Buses[0].Y - 150, 500, 300);
        Assert.True(map.Tiles(close, close.Width)[0].Zoom > tiles[0].Zoom);
    }

    [Fact]
    public void Scale_bar_is_a_round_length()
    {
        var map = SampleGrid.Create().Map!;
        var (metres, units) = map.ScaleBar(map.Bounds);
        Assert.Contains(metres / Math.Pow(10, Math.Floor(Math.Log10(metres))), new[] { 1.0, 2, 5 });
        Assert.InRange(units, map.Bounds.Width / 15, map.Bounds.Width / 5);
    }

    [Fact]
    public void Metres_are_drawn_without_tiles()
    {
        var model = SampleGrid.Create();
        model = model.WithBuses([.. model.Buses.Select(b => b with { MapX = 7_450_000 + b.X * 5.5, MapY = 4_960_000 - b.Y * 5.5 })]);
        var map = model.Map!;
        Assert.False(map.Degrees);
        Assert.Empty(map.Tiles(map.Bounds, map.Bounds.Width));
        Assert.Equal(1, map.UnitsPerMetre * 5.5 * 110 / DiagramLayout.Column, 1);
    }

    [Fact]
    public void Network_without_places_has_no_map() => Assert.Null(SampleGrid.CreateWithProtection().Map);

    [Fact]
    public void Places_come_through_Excel_and_a_missing_one_is_reported()
    {
        var model = SampleGrid.Create();
        Assert.NotNull(ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "").Model!.Map);

        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        var sheet = book.Worksheet("Stanice");
        var column = sheet.Row(1).CellsUsed().First(c => c.GetString() == "Mapa X").Address.ColumnNumber;
        sheet.Cell(sheet.Column(1).CellsUsed().First(c => c.GetString() == "Z11").Address.RowNumber, column).Value = Blank.Value;
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        var result = ExcelNetwork.Import(stream, "");

        Assert.Null(result.Model!.Map);
        Assert.Contains(result.Warnings, w => w.Text.Contains($"ima {model.Buses.Count - 1} od {model.Buses.Count}"));
    }

    [Fact]
    public void Places_of_a_drawn_network_go_to_CIM()
    {
        var model = SampleGrid.Create();
        var copy = CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(model, new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc))))], "izvoz").Result.Model!;

        // CIM has only one kind of coordinates, so they come back as a geographic diagram.
        Assert.Equal(DiagramKind.Geographic, copy.Diagram);
        foreach (var b in model.Buses.Where(b => !b.IsSource))
            Assert.Equal(model.MapPlace(b), copy.MapPlace(copy.BusById(b.Id)));
    }
}
