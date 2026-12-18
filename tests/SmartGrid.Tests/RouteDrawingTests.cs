using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Security;
using static SmartGrid.Tests.WebTests;

namespace SmartGrid.Tests;

/// <summary>Routes drawn on the map become a version of the network that goes through approval.</summary>
public sealed class RouteDrawingTests : AppTest
{
    [Fact]
    public void A_point_of_the_map_goes_back_to_the_coordinates_of_the_data()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        Assert.True(map.Degrees);
        foreach (var b in model.Buses)
        {
            var (place, back) = (model.MapPlace(b)!.Value, map.Place(map.Buses[b.Index]));
            Assert.Equal(place.X, back.X, 6);
            Assert.Equal(place.Y, back.Y, 6);
        }
        Assert.True(MapLayout.Differs(2.0, 1.0));
        Assert.True(MapLayout.Differs(0.3, 1.0));
        Assert.False(MapLayout.Differs(1.1, 1.0));
    }

    [Fact]
    public void A_draft_knows_what_was_changed()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        var (curved, straight) = (model.Routes[0].Branch, model.Branches.First(b => !b.Coupler && model.RouteOf(b.Index).Count == 0).Index);
        var draft = RouteDraft.Start(map, curved, null);
        Assert.Equal(map.Turns(curved), draft.Current);
        Assert.Empty(draft.Changed(map));
        draft = RouteDraft.Start(map, straight, draft.With([])).With([map.Along(model.Branches[straight], 0.5)]);
        Assert.Equal(new[] { curved, straight }.Order(), draft.Changed(map));
        Assert.Equal(3, RouteDraft.Line(map, model.Branches[straight], draft.Current).Length);
    }

    [Fact]
    public async Task Drawn_routes_become_a_version_with_nothing_else_changed()
    {
        var app = Start();
        var networks = NetworkVersionTests.Networks(app, await SignInAsync(app, "admin", Roles.Administrator));
        var model = app.Services.GetRequiredService<GridHost>().Current.Model;
        var map = model.Map!;
        var curved = model.Branches[model.Routes[0].Branch];
        var straight = model.Branches.First(b => !b.Coupler && model.RouteOf(b.Index).Count == 0);

        // A small bend in the middle of a straight section, and the bent one made straight.
        var (a, z) = (map.Buses[straight.From], map.Buses[straight.To]);
        var bend = map.Place(new DiagramPoint((a.X + z.X) / 2 + 3, (a.Y + z.Y) / 2 + 3));
        var saved = await networks.RoutesAsync(new Dictionary<string, IReadOnlyList<DiagramPoint>> { [straight.Id] = [bend], [curved.Id] = [] });
        Assert.True(saved.Ok, saved.Message);

        var next = (await networks.ModelAsync(saved.Id))!;
        Assert.Equal([bend], next.RouteOf(straight.Index));
        Assert.Empty(next.RouteOf(curved.Index));
        Assert.Equal(model.Routes.Count, next.Routes.Count);
        Assert.Equal(model.Name, next.Name);
        Assert.Equal(model.Branches, next.Branches);
        Assert.Equal(model.Buses, next.Buses);
        var details = (await networks.FindAsync(saved.Id))!;
        Assert.Contains($"{straight.Id}, {curved.Id}", details.Info.FileName);
        Assert.Empty(details.Warnings);

        // A detour much longer than the section is saved, with a warning.
        var far = map.Place(new DiagramPoint(a.X + 4000, a.Y));
        var detour = await networks.RoutesAsync(new Dictionary<string, IReadOnlyList<DiagramPoint>> { [straight.Id] = [far] });
        Assert.True(detour.Ok, detour.Message);
        Assert.Contains((await networks.FindAsync(detour.Id))!.Warnings, w => w.Text.Contains("mnogo razlikuju") && w.Text.Contains(straight.Id));

        Assert.False((await networks.RoutesAsync(new Dictionary<string, IReadOnlyList<DiagramPoint>> { [curved.Id] = model.RouteOf(curved.Index) })).Ok);
        Assert.Contains("ne postoji", (await networks.RoutesAsync(new Dictionary<string, IReadOnlyList<DiagramPoint>> { ["X1-X2"] = [] })).Message);
        var dispatcher = NetworkVersionTests.Networks(app, await SignInAsync(app, "ana", Roles.Dispatcher));
        Assert.False((await dispatcher.RoutesAsync(new Dictionary<string, IReadOnlyList<DiagramPoint>> { [straight.Id] = [bend] })).Ok);
    }
}
