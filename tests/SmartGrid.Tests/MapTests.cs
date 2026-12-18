using ClosedXML.Excel;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;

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

    // ---- routes of sections --------------------------------------------------------------------

    private static (string, string)[] Routes(GridModel model) =>
        [.. model.Routes.Select(r => (model.Branches[r.Branch].Id, string.Join("; ", r.Points))).OrderBy(r => r.Item1, StringComparer.Ordinal)];

    [Fact]
    public void Sections_follow_their_routes_on_the_map()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        Assert.NotEmpty(model.Routes);
        var b = model.Branches[model.Routes[0].Branch];
        var line = map.Line(b);
        Assert.Equal(3, line.Length);
        Assert.Equal(map.Buses[b.From], line[0]);
        Assert.Equal(map.Buses[b.To], line[^1]);

        // The place of work on the section is half way along the route, not in the middle of the straight line.
        var middle = map.At(model, new GridElement(ElementKind.Section, b.Index, b.Id, ""));
        Assert.Equal(map.RouteMetres(b) / 2, map.Metres(line[0], line[1]) >= map.RouteMetres(b) / 2
            ? map.Metres(line[0], middle) : map.Metres(line[0], line[1]) + map.Metres(line[1], middle), 3);
        Assert.True(map.RouteMetres(b) > map.Metres(line[0], line[^1]));

        // A switch stands on the first part of the route, toward the turn.
        Assert.Equal(line[1], map.Toward(b, b.From));
        Assert.Equal(line[1], map.Toward(b, b.To));

        // A section without a route is a straight line.
        var straight = model.Branches.First(x => !x.Coupler && model.RouteOf(x.Index).Count == 0);
        Assert.Equal(2, map.Line(straight).Length);
    }

    [Fact]
    public void Routes_come_through_Excel_and_CIM()
    {
        var model = SampleGrid.Create();
        var excel = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "");
        Assert.DoesNotContain(excel.Warnings, w => w.Place == NetworkBuilder.RouteSheet);
        Assert.Equal(Routes(model), Routes(excel.Model!));

        var cim = CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(model, new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc))))], "izvoz").Result.Model!;
        Assert.Equal(Routes(model), Routes(cim));
        Assert.Equal(0, NetworkComparison.Create(model, excel.Model!).Moved);

        // The network is kept in the database as JSON.
        Assert.Equal(Routes(model), Routes(System.Text.Json.JsonSerializer.Deserialize<GridModel>(System.Text.Json.JsonSerializer.Serialize(model))!));
    }

    [Fact]
    public void Routes_in_Excel_are_checked()
    {
        var model = SampleGrid.Create();
        var routed = model.Branches[model.Routes[0].Branch];

        static MemoryStream Changed(GridModel model, Action<IXLWorksheet> change)
        {
            using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
            change(book.Worksheet(NetworkBuilder.RouteSheet));
            var stream = new MemoryStream();
            book.SaveAs(stream);
            stream.Position = 0;
            return stream;
        }

        var unknown = ExcelNetwork.Import(Changed(model, s => s.Cell(2, 1).Value = "nema-je"), "");
        Assert.Null(unknown.Model);
        Assert.Contains(unknown.Errors, e => e.Place == $"{NetworkBuilder.RouteSheet}, red 2" && e.Text.Contains("„nema-je“ ne postoji"));

        // A point far away makes the route much longer than the cable.
        var far = ExcelNetwork.Import(Changed(model, s => s.Cell(2, 3).Value = s.Cell(2, 3).GetDouble() + 0.05), "");
        Assert.Contains(far.Warnings, w => w.Place == NetworkBuilder.RouteSheet && w.Text.Contains("mnogo razlikuju"));

        // Without places of stations a route cannot be drawn, which is said.
        var noMap = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model.WithBuses([.. model.Buses.Select(b => b with { MapX = null, MapY = null })]))), "");
        Assert.Null(noMap.Model!.Map);
        Assert.Contains(noMap.Warnings, w => w.Place == NetworkBuilder.RouteSheet && w.Text.Contains("nema mesta stanica"));
        Assert.Contains(routed.Id, Routes(noMap.Model).Select(r => r.Item1));
    }

    // ---- the 110 and 35 kV network ---------------------------------------------------------------

    private static string SupplyMap(GridModel model) => string.Join("; ", model.Supply!.Buses.OrderBy(b => b.Id, StringComparer.Ordinal).Select(b => $"{b.Id} {model.SupplyPlaces[b.Index]}")
        .Concat(model.SupplyRoutes.Select(r => $"{model.Supply.Elements[r.Branch].Id}: {string.Join(" ", r.Points)}")));

    [Fact]
    public void Supply_network_is_on_the_map_with_its_routes()
    {
        var model = SampleGrid.CreateWithSupply();
        var (net, map) = (model.Supply!, model.Map!);
        Assert.All(model.SupplyPlaces, p => Assert.NotNull(p));
        // A 35 kV busbar is where the substation it feeds is, and the sections of TS 110/35 Grad are where its own place is.
        Assert.Equal(map.Buses[model.Substations[0].Bus], map.SupplyBuses[net.Buses.Single(b => b.Id == "Z35").Index]);
        Assert.Equal(model.SupplyPlaces[net.Buses.Single(b => b.Id == "G110").Index], model.SupplyPlaces[net.Buses.Single(b => b.Id == "G35-2").Index]);
        Assert.True(map.Bounds.Contains(map.SupplyBuses[net.Buses.Single(b => b.Id == "G110").Index]!.Value));

        Assert.Equal(4, map.SupplyLine(net.Elements.Single(e => e.Id == "Zapad-Istok"))!.Length);
        Assert.Equal(2, map.SupplyLine(net.Elements.Single(e => e.Id == "Grad-Zapad"))!.Length);
        Assert.All(net.Elements.Where(e => e.Kind == SupplyKind.Substation), e => Assert.Null(map.SupplyLine(e)));

        var excel = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "");
        Assert.Empty(excel.Errors);
        Assert.Equal(SupplyMap(model), SupplyMap(excel.Model!));
        var cim = CimNetwork.Import([("mreža.zip", new MemoryStream(CimWriter.Export(model, new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc))))], "izvoz").Result.Model!;
        Assert.Equal(SupplyMap(model), SupplyMap(cim));
    }

    [Fact]
    public void A_route_must_say_whose_it_is()
    {
        var model = SampleGrid.CreateWithSupply();
        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        var lines = book.Worksheet("VN vodovi");
        // A 35 kV line named like a section.
        lines.Cell(lines.Column(1).CellsUsed().First(c => c.GetString() == "Zapad-Istok").Address.RowNumber, 1).Value = "Z13-Z14";
        var routes = book.Worksheet(NetworkBuilder.RouteSheet);
        var row = routes.Column(1).CellsUsed().First(c => c.GetString() == "Zapad-Istok").Address.RowNumber;
        foreach (var cell in routes.Column(1).CellsUsed().Where(c => c.GetString() == "Zapad-Istok")) cell.Value = "Z13-Z14";
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;

        var result = ExcelNetwork.Import(stream, "");
        Assert.Contains(result.Errors, e => e.Place == $"{NetworkBuilder.RouteSheet}, red {row}" && e.Text.Contains("i deonica i VN vod"));
    }

    // ---- outages and calls ---------------------------------------------------------------------

    private static (GridModel Model, Topology Topology) Running()
    {
        var engine = new GridEngine(SampleGrid.Create(), new DateTime(2026, 1, 15, 18, 0, 0), warmUp: false);
        return (engine.Model, engine.Snapshot.Topology);
    }

    private static int[] Buses(GridModel model, params string[] ids) => [.. ids.Select(id => model.BusById(id).Index)];

    [Fact]
    public void Marks_place_outages_and_calls_on_stations()
    {
        var (model, topology) = Running();
        var outage = new OutageRow { Id = 7, Device = "Z13/Z14", StartedAt = new(2026, 1, 15, 17, 0, 0),
            Stations = [new() { Station = "Z14", Customers = 45 }, new() { Station = "Z15", Customers = 290 }, new() { Station = "Z16", Customers = 260, To = new(2026, 1, 15, 17, 30, 0) }] };
        CallRow[] calls =
        [
            new() { Id = 1, Station = "Z14", Kind = CallKind.NoSupply, OutageId = 7 },
            new() { Id = 2, Station = "Z14", Kind = CallKind.Danger },
            new() { Id = 3, Station = "I12", Kind = CallKind.NoSupply },
            new() { Id = 6, Station = "I12", Kind = CallKind.NoSupply },
            new() { Id = 7, Station = "I12", Kind = CallKind.NoSupply },
            new() { Id = 8, Station = "I12", Kind = CallKind.NoSupply, OrderId = 3 },
            new() { Id = 4, Station = "", Kind = CallKind.Other },
            new() { Id = 5, Station = "I13", Kind = CallKind.NoSupply, ClosedAt = new(2026, 1, 15, 17, 10, 0) },
        ];

        var marks = MapMarks.Create(model, topology, [outage], calls);

        var o = Assert.Single(marks.Outages);
        Assert.Equal(Buses(model, "Z14", "Z15"), o.Buses);
        Assert.Equal(model.BusById("Z13").Index, o.Bus);
        Assert.Equal(new MarkedCalls(model.BusById("Z14").Index, 2, 1, true), marks.Calls[model.BusById("Z14").Index]);
        Assert.Equal(1, marks.Elsewhere);
        Assert.Equal(7, marks.OpenCalls);
        // Only calls that no outage or order explains, from a station with voltage, as on the page of calls.
        var suspect = Assert.Single(marks.Suspects);
        Assert.Equal(Buses(model, "I12"), suspect.Stations);
        Assert.Equal((-1, 3), (suspect.Switch, suspect.Calls));
    }

    [Fact]
    public void Crews_stand_where_their_orders_are_and_the_nearest_free_one_is_found()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        var now = new DateTime(2026, 1, 15, 18, 0, 0);
        CrewRow[] crews =
        [
            new() { Id = 1, Name = "Ekipa 1" }, new() { Id = 2, Name = "Ekipa 2" }, new() { Id = 3, Name = "Ekipa 3" },
            new() { Id = 4, Name = "Ekipa 4" }, new() { Id = 5, Name = "Ekipa 5" }, new() { Id = 6, Name = "Stara", Active = false },
        ];
        OrderRow[] active =
        [
            new() { Id = 10, Element = "Z14", Status = OrderStatus.Working, CrewId = 1 },
            new() { Id = 11, Element = "Z12", Status = OrderStatus.Assigned, CrewId = 1 },
            new() { Id = 12, Element = "Z13-Z14", Status = OrderStatus.EnRoute, CrewId = 2 },
            new() { Id = 13, Element = "z16", Status = OrderStatus.Open, Priority = OrderPriority.Urgent },
            new() { Id = 14, Element = "", Status = OrderStatus.Open },
            new() { Id = 15, Element = "Z12", Status = OrderStatus.Assigned, CrewId = 5 },
        ];
        OrderRow[] done =
        [
            new() { Id = 1, Element = "I12", Status = OrderStatus.Done, CrewId = 3, FinishedAt = now.AddHours(-1) },
            new() { Id = 2, Element = "Z11", Status = OrderStatus.Done, CrewId = 3, FinishedAt = now.AddHours(-3) },
            new() { Id = 3, Element = "Z15", Status = OrderStatus.Done, CrewId = 4, FinishedAt = now.AddHours(-2) },
            new() { Id = 4, Element = "Z17", Status = OrderStatus.Done, CrewId = 5, FinishedAt = now.AddDays(-2) },
        ];

        var work = CrewMarks.Create(model, now, active, crews, done);

        Assert.Equal([10, 11, 12, 13, 15], work.Orders.Select(o => o.Row.Id));
        Assert.Equal(1, work.Unplaced);
        // On a section the place of work is half way along its route.
        Assert.Equal(map.Along(model.Branches.Single(b => b.Id == "Z13-Z14"), 0.5), work.Orders.Single(o => o.Row.Id == 12).At);

        var byName = work.Crews.ToDictionary(c => c.Crew.Name);
        Assert.Equal(5, byName.Count);
        // Work comes before work that waits.
        Assert.Equal((CrewWhere.Working, 10, "Z14"), (byName["Ekipa 1"].Where, byName["Ekipa 1"].Order!.Id, byName["Ekipa 1"].Element!.Id));
        Assert.Equal((CrewWhere.EnRoute, "Z13-Z14"), (byName["Ekipa 2"].Where, byName["Ekipa 2"].Element!.Id));
        Assert.Equal((CrewWhere.LastPlace, "I12", true), (byName["Ekipa 3"].Where, byName["Ekipa 3"].Element!.Id, byName["Ekipa 3"].Free));
        // A crew that has not set out yet is not free; a place from two days ago is not known.
        Assert.Equal((CrewWhere.Unknown, false), (byName["Ekipa 5"].Where, byName["Ekipa 5"].Free));

        var near = work.Nearest(map, map.At(model, GridElement.Find(model, "Z16")!), 5);
        Assert.Equal(["Ekipa 4", "Ekipa 3"], near.Select(n => n.Crew.Crew.Name));
        Assert.True(near[0].Distance < near[1].Distance);
        Assert.InRange(map.Metres(map.Buses[model.BusById("Z13").Index], map.Buses[model.BusById("Z14").Index]), 100, 2000);
    }
}
