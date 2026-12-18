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
    public void Houses_that_call_from_a_live_station_show_where_to_look_for_the_fault()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        var z15 = model.BusById("Z15");
        var place = model.MapPlace(z15)!.Value;
        var id = 0;
        CallRow Call(string feeder, double east, double north = 0, bool placed = true) => new()
        {
            Id = ++id, Station = "Z15", Kind = CallKind.NoSupply, LowFeeder = feeder,
            MapX = placed ? place.X + east : null, MapY = placed ? place.Y + north : null,
        };
        // Three houses on feeder 1 east of the station, one more without a place, and one on feeder 2 to the west.
        CallRow[] calls = [Call("1", 0.001), Call("1", 0.002, 0.0005), Call("1", 0.003), Call("1", 0, placed: false), Call("2", -0.002)];
        var topology = Topology.Trace(model, model.NormalState());
        var suspects = CallAnalysis.Suspect(model, topology, new Dictionary<int, int> { [z15.Index] = calls.Length });
        var pins = CallPin.Create(model, calls);
        Assert.Equal(4, pins.Count);

        var area = Assert.Single(CallArea.Create(model, suspects, calls, pins));
        Assert.Equal("1", area.LowFeeder);
        Assert.Equal([1, 2, 3], area.Pins.Select(p => p.Call.Id));
        Assert.Equal(3, area.Farthest.Call.Id);
        Assert.InRange(map.Metres(map.Buses[z15.Index], area.Farthest.At), 200, 260); // 0.003° east at 44.8° north
        Assert.True(area.Center.X > map.Buses[z15.Index].X);

        // Calls that an outage or an order already explains, and a single house, are no area.
        foreach (var c in calls.Skip(1)) c.OrderId = 7;
        Assert.Empty(CallArea.Create(model, suspects, calls, CallPin.Create(model, calls)));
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

        // A third house from the same live station: the map shows where they are, around the likely fault.
        var third = (await desk.ReceiveAsync(new() { Station = "Z15" })).Call!;
        Assert.True((await desk.PlaceCallAsync(third.Id, new(house.X + 0.001, house.Y))).Ok);
        Assert.True((await desk.PlaceCallAsync(placed.Id, new(house.X, house.Y + 0.001))).Ok);
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "mara", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(System.Net.HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "mara", password)).StatusCode);
        var page = System.Net.WebUtility.HtmlDecode(await client.GetStringAsync("/mapa"));
        Assert.Contains("Kuće koje su prijavile (3) su na mapi", page);
        Assert.Contains("class=\"call-area\"", page);
    }
}
