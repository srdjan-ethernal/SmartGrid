using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Which crew could be at the place of an order first.</summary>
public sealed class CrewAdviceTests : AppTest
{
    private static readonly DateTime Now = new(2026, 6, 1, 12, 0, 0);

    [Fact]
    public void A_free_crew_nearby_comes_before_a_busy_one_and_unknown_places_come_last()
    {
        var model = SampleGrid.Create();
        CrewRow[] crews = [new() { Id = 1, Name = "Blizu" }, new() { Id = 2, Name = "Daleko" }, new() { Id = 3, Name = "Zauzeta" }, new() { Id = 4, Name = "Nepoznata" }, new() { Id = 5, Name = "Bez kraja" }];
        var order = new OrderRow { Id = 20, Element = "Z16", Status = OrderStatus.Open };
        OrderRow[] active =
        [
            order,
            new() { Id = 21, Element = "Z16", Status = OrderStatus.Working, CrewId = 3, PlannedTo = Now.AddMinutes(30) },
            new() { Id = 22, Element = "Z12", Status = OrderStatus.Working, CrewId = 5 },
        ];
        OrderRow[] done =
        [
            new() { Id = 1, Element = "Z15", Status = OrderStatus.Done, CrewId = 1, FinishedAt = Now.AddHours(-1) },
            new() { Id = 2, Element = "I12", Status = OrderStatus.Done, CrewId = 2, FinishedAt = Now.AddHours(-1) },
        ];
        var advice = CrewAdvice.Create(model, CrewMarks.Create(model, Now, active, crews, done), order, Now, [])!;

        // Those that can be told come first, by the time they could be there.
        var arrivals = advice.Options.TakeWhile(o => o.Arrival is not null).Select(o => o.Arrival!.Value).ToList();
        Assert.Equal(3, arrivals.Count);
        Assert.Equal(arrivals.Order(), arrivals);
        var best = advice.Best!;
        Assert.Equal("Blizu", best.Crew.Crew.Name);
        Assert.Equal(CrewAdvice.DefaultSpeedKmh, advice.SpeedKmh);
        Assert.Equal(best.Distance!.Value * CrewAdvice.RoadFactor / 1000 / CrewAdvice.DefaultSpeedKmh, best.Travel!.Value.TotalHours, 6);
        // A busy crew is counted from the planned end of its work, at its place: here the same station.
        var busy = advice.Options.Single(o => o.Crew.Crew.Name == "Zauzeta");
        Assert.Equal((Now.AddMinutes(30), 0.0), (busy.Arrival!.Value, busy.Distance!.Value));
        Assert.Null(advice.Options.Single(o => o.Crew.Crew.Name == "Bez kraja").Arrival);
        Assert.Equal("Nepoznata", advice.Options[^1].Crew.Crew.Name);
        Assert.Contains("nije poznato", advice.Options[^1].Note);
        // An order outside the network gets no advice.
        Assert.Null(CrewAdvice.Create(model, CrewMarks.None, new() { Element = "" }, Now, []));
    }

    [Fact]
    public void The_speed_comes_from_earlier_trips_between_known_places()
    {
        var model = SampleGrid.Create();
        var map = model.Map!;
        var metres = map.Metres(map.At(model, GridElement.Find(model, "I12")!), map.At(model, GridElement.Find(model, "Z17")!)) * CrewAdvice.RoadFactor;
        var history = new List<OrderRow>();
        for (var i = 0; i < 6; i++)
        {
            var start = Now.AddDays(-i - 1);
            // Half an hour on the road: the speed is twice the distance in kilometres.
            history.Add(new() { Id = 100 + 2 * i, Element = "I12", Status = OrderStatus.Done, CrewId = 1, FinishedAt = start });
            history.Add(new()
            {
                Id = 101 + 2 * i, Element = "Z17", Status = OrderStatus.Done, CrewId = 1, FinishedAt = start.AddHours(3), StartedAt = start.AddHours(1),
                Log = [new() { Time = start.AddMinutes(20), Text = WorkOrders.LogDeparted }, new() { Time = start.AddMinutes(50), Text = WorkOrders.LogArrived + " i traži dozvolu za rad" }],
            });
        }
        var (kmh, samples) = CrewAdvice.Speed(model, history);
        Assert.Equal(6, samples);
        Assert.Equal(metres / 1000 * 2, kmh, 6);
        Assert.Contains("6 ranijih polazaka", (new CrewAdvice([], kmh, samples)).SpeedText);
        // Too few trips: the usual speed of a crew in town.
        Assert.Equal((CrewAdvice.DefaultSpeedKmh, 3), CrewAdvice.Speed(model, history.Take(6)));
    }

    [Fact]
    public async Task The_order_page_offers_the_crew_that_can_be_there_first()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var now = engine.Snapshot.Time;
        int order;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            var crews = new[] { new CrewRow { Name = "Ekipa Sever", Active = true }, new CrewRow { Name = "Ekipa Jug", Active = true } };
            db.Crews.AddRange(crews);
            await db.SaveChangesAsync();
            db.Orders.AddRange(
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Ranije", Element = "Z15", Status = OrderStatus.Done, CrewId = crews[0].Id, CreatedAt = now.AddHours(-3), FinishedAt = now.AddHours(-1) },
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Ranije 2", Element = "I12", Status = OrderStatus.Done, CrewId = crews[1].Id, CreatedAt = now.AddHours(-3), FinishedAt = now.AddHours(-1) });
            var row = new OrderRow { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Kvar", Element = "Z16", Status = OrderStatus.Open, CreatedAt = now };
            db.Orders.Add(row);
            await db.SaveChangesAsync();
            order = row.Id;
        }
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "ana", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/nalozi/{order}"));
        Assert.Contains("Predlog: Ekipa Sever", page);
        Assert.Contains("Dodeli Ekipa Sever", page);
        Assert.Contains("Sve ekipe (2)", page);
    }
}
