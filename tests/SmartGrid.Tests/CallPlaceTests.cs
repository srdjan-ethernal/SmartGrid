using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>A call gets the place of the customer on the map: from the list of metering points, or from the dispatcher.</summary>
public sealed class CallPlaceTests : AppTest
{
    [Fact]
    public void Places_of_metering_points_come_through_Excel()
    {
        var lines = new[] { new MeteringLine(2, "1-1", "Z15", "1", 20.4612345, 44.8123456), new MeteringLine(3, "1-2", "Z15") };
        var (read, messages) = ExcelMeteringPoints.Import(new MemoryStream(ExcelMeteringPoints.Export(lines)));
        Assert.Empty(messages);
        Assert.Equal(lines, read);

        using var book = new XLWorkbook(new MemoryStream(ExcelMeteringPoints.Export(lines)));
        book.Worksheet("Merna mesta").Cell(3, 5).Value = 44.8;
        using var half = new MemoryStream();
        book.SaveAs(half);
        half.Position = 0;
        var (none, errors) = ExcelMeteringPoints.Import(half);
        Assert.Null(none);
        Assert.Contains(errors, e => e.Text.Contains("obe koordinate"));
    }

    [Fact]
    public void A_place_of_the_network_goes_onto_the_picture_and_back()
    {
        var map = SampleGrid.Create().Map!;
        var place = map.Place(new DiagramPoint(300, 200));
        var back = map.Picture(place)!.Value;
        Assert.Equal(300, back.X, 1);
        Assert.Equal(200, back.Y, 1);
        Assert.Null(map.Picture(new DiagramPoint(7_456_000, 4_960_000)));
    }

    [Fact]
    public async Task A_call_takes_the_place_of_its_metering_point_and_the_dispatcher_can_move_it()
    {
        var app = Start();
        var s = app.Services;
        var (host, feed, database) = (s.GetRequiredService<GridHost>(), s.GetRequiredService<WorkFeed>(), s.GetRequiredService<IDbContextFactory<DmsDb>>());
        var model = host.Current.Model;
        var z15 = model.MapPlace(model.BusById("Z15"))!.Value;
        var house = new DiagramPoint(z15.X + 0.0004, z15.Y + 0.0003);
        var systems = new IntegrationDesk(await WebTests.SignInAsync(app, "admin", Roles.Administrator), host, feed, database, TimeProvider.System);
        Assert.True((await systems.ImportPointsAsync([new(2, "1-1", "Z15", "", house.X, house.Y), new(3, "1-2", "Z15")], "mesta.xlsx")).Ok);
        Assert.Equal(house.X, (await systems.PointsFileAsync() is { } file ? ExcelMeteringPoints.Import(new MemoryStream(file)).Lines![0].X : null));

        var desk = new OutageDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, host.Current, feed, database);
        var placed = (await desk.ReceiveAsync(new() { MeteringPoint = "1-1", Address = "Lipa 3" })).Call!;
        var unplaced = (await desk.ReceiveAsync(new() { MeteringPoint = "1-2" })).Call!;
        Assert.Equal((house.X, house.Y), (placed.MapX, placed.MapY));
        Assert.Null(unplaced.MapX);

        var pin = Assert.Single(CallPin.Create(model, await desk.CallsAsync(closed: false)));
        Assert.Equal(placed.Id, pin.Call.Id);
        Assert.Equal(model.BusById("Z15").Index, pin.Bus);
        Assert.Equal(model.Map!.Picture(house), pin.At);

        // The dispatcher puts the other customer on the map, and takes the first one off.
        Assert.True((await desk.PlaceCallAsync(unplaced.Id, house)).Ok);
        Assert.True((await desk.PlaceCallAsync(placed.Id, null)).Ok);
        Assert.Equal([unplaced.Id], CallPin.Create(model, await desk.CallsAsync(closed: false)).Select(p => p.Call.Id));
        Assert.False((await desk.PlaceCallAsync(9999, house)).Ok);

        // Who only looks sees no customers.
        var viewer = new OutageDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), host, host.Current, feed, database);
        Assert.Empty(CallPin.Create(model, await viewer.CallsAsync(closed: false)));
        Assert.False((await viewer.PlaceCallAsync(unplaced.Id, house)).Ok);
    }
}
