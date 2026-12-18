using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Many outages at once: the order of work and the crews for it.</summary>
public sealed class StormTests : AppTest
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0);

    private static OutageRow Outage(int id, string station, int customers, int minutes) => new()
    {
        Id = id, StartedAt = Now.AddMinutes(-minutes), Cause = OutageCause.Weather,
        Stations = [new() { Station = station, Name = $"TS {station}", Customers = customers, From = Now.AddMinutes(-minutes) }],
    };

    [Fact]
    public void Important_customers_come_first_then_size_and_time_and_each_crew_goes_to_one_order()
    {
        var model = SampleGrid.Create();
        OutageRow[] running = [Outage(1, "Z12", 900, 30), Outage(2, "Z16", 50, 20), Outage(3, "Z15", 400, 240), Outage(4, "Z17", 30, 10)];
        running[3].Cause = OutageCause.Planned;
        KeyCustomerRow[] key = [new() { Station = "Z16", Name = "Bolnica", Kind = KeyCustomerKind.Health }, new() { Station = "Z11", Name = "Škola", Kind = KeyCustomerKind.School }];
        CrewRow[] crews = [new() { Id = 1, Name = "A" }, new() { Id = 2, Name = "B" }];
        OrderRow[] active =
        [
            new() { Id = 11, OutageId = 1, Element = "Z12", Status = OrderStatus.Open, Kind = OrderKind.Repair, CreatedAt = Now.AddMinutes(-25) },
            new() { Id = 12, OutageId = 2, Element = "Z16", Status = OrderStatus.Open, Kind = OrderKind.Repair, CreatedAt = Now.AddMinutes(-15) },
            new() { Id = 13, OutageId = 3, Element = "Z15", Status = OrderStatus.Open, Kind = OrderKind.Repair, CreatedAt = Now.AddMinutes(-200) },
            new() { Id = 14, Element = "Z13", Status = OrderStatus.Open, Kind = OrderKind.Maintenance, CreatedAt = Now.AddHours(-1) },
        ];
        OrderRow[] done = [new() { Id = 1, Element = "Z14", Status = OrderStatus.Done, CrewId = 1, FinishedAt = Now.AddHours(-1) }, new() { Id = 2, Element = "I12", Status = OrderStatus.Done, CrewId = 2, FinishedAt = Now.AddHours(-1) }];
        var marks = CrewMarks.Create(model, Now, active, crews, done);

        var board = StormBoard.Create(model, Now, running, key, marks, (30, 0), active);

        // The hospital first; then 400 customers for four hours before 900 for half an hour; the planned outage is not here.
        Assert.Equal([2, 3, 1], board.Outages.Select(o => o.Outage.Id));
        Assert.Equal("Bolnica", Assert.Single(board.Outages[0].KeyDark).Name);
        Assert.Contains("bez napona: Bolnica", board.Outages[0].Why);
        Assert.Equal((1350, 1), (board.CustomersOut, board.KeyDark));
        Assert.Equal(12, board.Outages[0].Order!.Id);

        // Orders by the rank of their outage; two crews for three orders, each crew once; maintenance waits.
        Assert.Equal([12, 13, 11], board.Proposal.Select(p => p.Order.Id));
        Assert.Equal(2, board.Proposed.Count());
        Assert.Equal(2, board.Proposed.Select(p => p.Crew!.Crew.Crew.Id).Distinct().Count());
        Assert.Null(board.Proposal[2].Crew);
        Assert.Equal(2, board.FreeCrews);
    }

    [Fact]
    public async Task The_board_assigns_the_proposed_crews_at_once()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var now = engine.Snapshot.Time;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        int order;
        await using (var db = await database.CreateDbContextAsync())
        {
            var crew = new CrewRow { Name = "Ekipa Oluja", Active = true };
            db.Crews.Add(crew);
            db.KeyCustomers.Add(new() { Station = "Z16", Name = "Vodovod", Kind = KeyCustomerKind.Water });
            await db.SaveChangesAsync();
            db.Orders.Add(new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Ranije", Element = "Z15", Status = OrderStatus.Done, CrewId = crew.Id, CreatedAt = now.AddHours(-3), FinishedAt = now.AddHours(-1) });
            var outage = new OutageRow
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Weather, StartedAt = now.AddMinutes(-40), Device = "Z16",
                Stations = [new() { Station = "Z16", Name = "TS Z16", Customers = 25, From = now.AddMinutes(-40) }],
            };
            db.Outages.Add(outage);
            await db.SaveChangesAsync();
            var row = new OrderRow { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Kvar posle oluje", Element = "Z16", Status = OrderStatus.Open, OutageId = outage.Id, CreatedAt = now };
            db.Orders.Add(row);
            await db.SaveChangesAsync();
            order = row.Id;
        }
        var orders = new WorkOrders(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), app.Services.GetRequiredService<GridHost>(), engine,
            app.Services.GetRequiredService<WorkFeed>(), database);
        var board = await StormBoard.LoadAsync(engine, app.Services.GetRequiredService<OutageReports>(), orders, database);
        var proposed = Assert.Single(board.Proposed);
        Assert.Equal(("Ekipa Oluja", order), (proposed.Crew!.Crew.Crew.Name, proposed.Order.Id));
        Assert.Equal("Vodovod", Assert.Single(board.Outages[0].KeyDark).Name);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "pera", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "pera", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync("/nevreme"));
        Assert.Contains("Dodeli sve predložene (1)", page);
        Assert.Contains("Vodovod (vodovod i kanalizacija)", page);
        Assert.Contains("href=\"/nevreme\"", page);

        Assert.True((await orders.AssignAsync(order, proposed.Crew.Crew.Crew.Id)).Ok);
        Assert.Empty((await StormBoard.LoadAsync(engine, app.Services.GetRequiredService<OutageReports>(), orders, database)).Proposal);
    }
}
