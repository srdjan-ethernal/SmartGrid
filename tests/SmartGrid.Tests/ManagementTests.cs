using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The page for the management: reliability by month against last year and what goes on now.</summary>
public sealed class ManagementTests : AppTest
{
    [Fact]
    public async Task The_management_sees_the_months_against_last_year_and_what_goes_on_now()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var now = engine.Snapshot.Time;
        var total = engine.Model.TotalCustomers;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        OutageRow Outage(DateTime from, int minutes, int customers, bool running = false) => new()
        {
            Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Cause = OutageCause.Equipment, StartedAt = from, EndedAt = running ? null : from.AddMinutes(minutes),
            Stations = [new() { Station = "Z13", Customers = customers, From = from, To = running ? null : from.AddMinutes(minutes) }],
        };
        var thisMonth = new DateTime(now.Year, now.Month, 1);
        await using (var db = await database.CreateDbContextAsync())
        {
            db.Outages.AddRange(Outage(thisMonth.AddHours(1), 60, 100), Outage(thisMonth.AddYears(-1).AddHours(1), 30, 100), Outage(now.AddMinutes(-10), 0, 40, running: true));
            db.Orders.AddRange(
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Kasni", Status = OrderStatus.Open, PlannedTo = now.AddHours(-1), CreatedAt = now },
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Gotov", Status = OrderStatus.Done, CreatedAt = now });
            await db.SaveChangesAsync();
        }

        var board = await ManagementDashboard.CreateAsync(engine, host.World.Mode, database, app.Services.GetRequiredService<OutageReports>(),
            new WorkOrders(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, engine, app.Services.GetRequiredService<WorkFeed>(), database),
            app.Services.GetRequiredService<AssetReports>());
        Assert.Equal(ManagementDashboard.MonthsShown, board.Months.Count);
        var last = board.Months[^1];
        Assert.Equal(thisMonth, last.Month);
        Assert.True(last.Saidi >= 100 * 60.0 / total);
        Assert.Equal(100 * 30.0 / total, last.SaidiYearBefore, 6);
        Assert.Equal((1, 40), (board.Running, board.CustomersOut));
        Assert.Equal((1, 1, 1), (board.OpenOrders, board.LateOrders, board.Unassigned));
        Assert.Equal("+100%", ManagementDashboard.Change(2, 1));

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "gost", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync("/uprava"));
        Assert.Contains("Pregled za upravu", page);
        Assert.Contains("SAIDI po mesecima", page);
        // By now the engine has closed the outage written only to the database, because its station has supply.
        Assert.Contains("potrošača bez napona", page);
        Assert.Contains("kasni 1, bez ekipe 1", page);
        Assert.Contains("href=\"/uprava\"", page);
    }
}
