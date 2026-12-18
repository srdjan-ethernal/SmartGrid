using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public class GisDeskTests : AppTest
{
    [Fact]
    public async Task Differences_wait_for_a_decision_rejected_ones_stay_away_and_accepted_ones_become_a_version()
    {
        var app = Start();
        var services = app.Services;
        var (host, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var model = host.World.Network;
        var (renamed, other) = (model.Buses.First(b => !b.IsSource), model.Buses.Last(b => !b.IsSource));
        var json = new StringBuilder("""{"type":"FeatureCollection","features":[""");
        json.Append(string.Join(",", model.Buses.Where(b => !b.IsSource).Select(b =>
        {
            var p = model.MapPlace(b)!.Value;
            var name = b.Index == renamed.Index ? "Iz GIS-a" : b.Index == other.Index ? "Pogrešno u GIS-u" : b.Name;
            return $$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{p.X.ToString(System.Globalization.CultureInfo.InvariantCulture)}}},{{{p.Y.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}]},"properties":{"vrsta":"stanica","sifra":"{{{b.Id}}}","naziv":"{{{name}}}""" + "\"}}";
        })));
        json.Append("]}");
        Stream File() => new MemoryStream(Encoding.UTF8.GetBytes(json.ToString()));

        GisDesk Desk(AccessGuard guard) => new(guard, host, database,
            new NetworkAdministration(guard, host, services.GetRequiredService<GridHandover>(), database, services.GetRequiredService<WorkFeed>()), services.GetRequiredService<IConfiguration>());
        var admin = Desk(await WebTests.SignInAsync(app, "admin", Roles.Administrator));
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));

        Assert.False((await dispatcher.CheckAsync(File(), "gis.geojson")).Ok);
        var checkedOnce = await admin.CheckAsync(File(), "gis.geojson");
        Assert.True(checkedOnce.Ok, checkedOnce.Message);
        var view = (await dispatcher.ViewAsync())!;
        Assert.Equal(new[] { renamed.Id, other.Id }.Order(), view.Open.Where(d => d.Kind == GisDifferenceKind.Name).Select(d => d.Element).Order());
        var (take, refuse) = (view.Open.Single(d => d.Kind == GisDifferenceKind.Name && d.Element == renamed.Id), view.Open.Single(d => d.Kind == GisDifferenceKind.Name && d.Element == other.Id));
        Assert.True((await dispatcher.DecideAsync([take.Id], true)).Ok);
        Assert.True((await dispatcher.DecideAsync([refuse.Id], false)).Ok);
        Assert.False((await dispatcher.MakeVersionAsync()).Ok);

        Assert.True((await admin.CheckAsync(File(), "gis.geojson")).Ok);
        view = (await admin.ViewAsync())!;
        Assert.DoesNotContain(view.Open, d => d.Kind == GisDifferenceKind.Name);
        Assert.Equal(2, view.Checks.Count);
        Assert.Equal(0, view.Checks[0].New);

        var made = await admin.MakeVersionAsync();
        Assert.True(made.Ok, made.Message);
        await using var db = await database.CreateDbContextAsync();
        var version = GridStore.ReadModel(await db.Networks.SingleAsync(n => n.Id == made.Id));
        Assert.Equal("Iz GIS-a", version.Buses[renamed.Index].Name);
        Assert.Equal(other.Name, version.Buses[other.Index].Name);
        Assert.Equal(GisStatus.Applied, (await db.GisDifferences.SingleAsync(d => d.Id == take.Id)).Status);
        Assert.Equal(model, host.World.Network); // the network in use waits for the approval
    }
}
