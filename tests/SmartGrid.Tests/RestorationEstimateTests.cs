using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>When the supply is likely to be back, and where the time of an outage went.</summary>
public sealed class RestorationEstimateTests : AppTest
{
    private static readonly DateTime Start = new(2026, 6, 1, 10, 0, 0);

    private static OutageRow Running(OutageCause cause = OutageCause.Unknown, OutageOrigin origin = OutageOrigin.Trip) => new()
    {
        Id = 9, Origin = origin, Cause = cause, StartedAt = Start, Feeder = "Z1",
        Stations = [new() { Station = "Z13", Customers = 100, From = Start }],
    };

    private static IReadOnlyList<PastOutage> Past(OutageOrigin origin, OutageCause cause, params int[] minutes) =>
        [.. minutes.Select(m => new PastOutage(origin, cause, TimeSpan.FromMinutes(m), null))];

    [Fact]
    public void The_estimate_comes_from_past_outages_that_had_lasted_as_long()
    {
        var history = Past(OutageOrigin.Trip, OutageCause.Equipment, 30, 60, 90, 120, 150, 180, 210, 240, 270, 300);
        // Twenty minutes in, all ten are longer: half of them had 130 minutes or less to go.
        var early = RestorationEstimate.Create(Running(), null, history, Start.AddMinutes(20))!;
        Assert.Equal(10, early.Samples);
        Assert.Equal(Start.AddMinutes(20 + 145), early.Expected);
        Assert.True(early.Early < early.Expected && early.Expected < early.Late);
        Assert.Contains("nije poslata", early.Note);

        // Two hours in, only the longer ones still count, so the estimate moves away.
        var later = RestorationEstimate.Create(Running(), null, history, Start.AddMinutes(125))!;
        Assert.Equal(6, later.Samples);
        Assert.Equal(Start.AddMinutes(125 + 100), later.Expected);

        // Too few past outages that long: no estimate rather than a guess.
        Assert.Null(RestorationEstimate.Create(Running(), null, history, Start.AddMinutes(200)));
        Assert.Null(RestorationEstimate.Create(Running(), null, Past(OutageOrigin.Trip, OutageCause.Equipment, 60, 90), Start.AddMinutes(5)));
    }

    [Fact]
    public void The_cause_narrows_the_history_and_the_work_of_the_crew_counts_once_it_has_begun()
    {
        var history = Past(OutageOrigin.Trip, OutageCause.Weather, 600, 600, 600, 600, 600)
            .Concat(Past(OutageOrigin.Trip, OutageCause.Equipment, 60, 60, 60, 60, 60)).ToList();
        Assert.Equal(Start.AddMinutes(600), RestorationEstimate.Create(Running(OutageCause.Weather), null, history, Start.AddMinutes(10))!.Expected);
        Assert.Equal(Start.AddMinutes(60), RestorationEstimate.Create(Running(OutageCause.Equipment), null, history, Start.AddMinutes(10))!.Expected);
        // Low voltage has no history of its own here, so the estimate says it stands on all outages.
        Assert.Contains("svi neplanirani prekidi", RestorationEstimate.Create(Running(origin: OutageOrigin.Reported), null, history, Start.AddMinutes(10))!.Basis);

        // Repairs took 40 minutes from the moment the crew began, whatever came before.
        var repairs = Enumerable.Range(0, 6).Select(i => new PastOutage(OutageOrigin.Trip, OutageCause.Equipment, TimeSpan.FromMinutes(100 + 30 * i), TimeSpan.FromMinutes(60 + 30 * i))).ToList();
        var working = new OrderRow { Status = OrderStatus.Working, StartedAt = Start.AddMinutes(50) };
        var estimate = RestorationEstimate.Create(Running(OutageCause.Equipment), working, repairs, Start.AddMinutes(60))!;
        Assert.Equal(Start.AddMinutes(60 + 30), estimate.Expected);
        Assert.Contains("od početka popravke", estimate.Basis);
        Assert.Equal("Ekipa radi.", estimate.Note);

        var ended = Running();
        ended.EndedAt = Start.AddMinutes(30);
        Assert.Null(RestorationEstimate.Create(ended, null, history, Start.AddMinutes(40)));
    }

    [Fact]
    public void The_review_splits_the_outage_into_the_steps_of_the_crew()
    {
        var outage = Running(OutageCause.Equipment);
        outage.Stations.Add(new() { Station = "Z14", Customers = 300, From = Start, To = Start.AddMinutes(4) });
        outage.Stations[0].To = Start.AddMinutes(150);
        (outage.RepairedAt, outage.EndedAt) = (Start.AddMinutes(140), Start.AddMinutes(150));
        var order = new OrderRow
        {
            CreatedAt = Start.AddMinutes(10), StartedAt = Start.AddMinutes(70), Crew = new() { Name = "Ekipa 1" },
            Log =
            [
                new() { Time = Start.AddMinutes(10), Text = "Nalog otvoren" },
                new() { Time = Start.AddMinutes(15), Text = WorkOrders.LogAssigned + "Ekipa 1" },
                new() { Time = Start.AddMinutes(25), Text = WorkOrders.LogDeparted },
                new() { Time = Start.AddMinutes(55), Text = WorkOrders.LogArrived + " i traži dozvolu za rad" },
            ],
        };
        var review = OutageReview.Create(outage, order, Start.AddHours(5));
        Assert.Equal(
            [(ReviewPhase.Reaction, 10), (ReviewPhase.Assignment, 5), (ReviewPhase.Departure, 10), (ReviewPhase.Travel, 30), (ReviewPhase.Permission, 15), (ReviewPhase.Repair, 70), (ReviewPhase.Restoration, 10)],
            review.Phases.Select(p => (p.Phase, (int)p.Length.TotalMinutes)));
        Assert.Equal(TimeSpan.FromMinutes(150), review.Total);
        Assert.Equal(ReviewPhase.Repair, review.Longest!.Phase);
        Assert.Equal((Start.AddMinutes(4), 300), (review.FirstBack, review.CustomersFirstBack));
        Assert.False(review.Running);

        // Moments not written down give their time to the next step; a running outage ends now.
        var running = Running();
        var bare = new OrderRow { CreatedAt = Start.AddMinutes(20), Log = [new() { Time = Start.AddMinutes(30), Text = WorkOrders.LogDeparted }] };
        var partial = OutageReview.Create(running, bare, Start.AddMinutes(50));
        Assert.Equal([(ReviewPhase.Reaction, 20), (ReviewPhase.Departure, 10), (ReviewPhase.Travel, 20)], partial.Phases.Select(p => (p.Phase, (int)p.Length.TotalMinutes)));
        Assert.True(partial.Running);
        Assert.Equal([ReviewPhase.NoOrder], OutageReview.Create(Running(), null, Start.AddMinutes(30)).Phases.Select(p => p.Phase));
    }

    [Fact]
    public async Task The_review_of_a_period_shows_which_step_takes_longest_by_feeder_crew_and_month()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var now = engine.Snapshot.Time;
        var crews = new[] { new CrewRow { Name = "Brza", Active = true }, new CrewRow { Name = "Spora", Active = true } };
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            db.Crews.AddRange(crews);
            await db.SaveChangesAsync();
            void Add(int daysAgo, string feeder, CrewRow crew, int travel)
            {
                var from = now.AddDays(-daysAgo);
                var outage = new OutageRow
                {
                    Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Cause = OutageCause.Equipment, Feeder = feeder,
                    StartedAt = from, RepairedAt = from.AddMinutes(10 + travel + 30), EndedAt = from.AddMinutes(10 + travel + 35),
                    Stations = [new() { Station = "Z13", Customers = 10, From = from, To = from.AddMinutes(10 + travel + 35) }],
                };
                db.Outages.Add(outage);
                db.SaveChanges();
                db.Orders.Add(new()
                {
                    Scope = engine.Scope, Kind = OrderKind.Repair, Status = OrderStatus.Done, Title = "Kvar", OutageId = outage.Id, CrewId = crew.Id,
                    CreatedAt = from.AddMinutes(5), StartedAt = from.AddMinutes(10 + travel), FinishedAt = from.AddMinutes(10 + travel + 30),
                    Log = [new() { Time = from.AddMinutes(7), Text = WorkOrders.LogAssigned + crew.Name }, new() { Time = from.AddMinutes(10), Text = WorkOrders.LogDeparted }],
                });
            }
            Add(3, "Z1", crews[0], 15);
            Add(5, "Z1", crews[0], 25);
            Add(40, "Z2", crews[1], 120);
            await db.SaveChangesAsync();
        }

        var report = await app.Services.GetRequiredService<OutageReports>().ReviewsAsync(engine.Scope, now.AddDays(-60), now, now);
        Assert.Equal(3, report.Reviews.Count);
        Assert.Equal(ReviewPhase.Travel, report.Biggest!.Phase);
        Assert.Equal(TimeSpan.FromMinutes(25), report.Phases.Single(p => p.Phase == ReviewPhase.Travel).Median);
        Assert.Equal(["Izvod Z2", "Izvod Z1"], report.ByFeeder.Select(g => g.Name));
        var slow = report.ByCrew.First();
        Assert.Equal(("Spora", ReviewPhase.Travel), (slow.Name, slow.Slowest));
        Assert.Equal(report.Reviews.Select(r => r.Outage.StartedAt.Month).Distinct().Count(), report.ByMonth.Count);
        Assert.Equal(report.Reviews.Max(r => r.Total), report.LongestReviews.First().Total);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "gost", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/prekidi/analiza?od={now.AddDays(-60):yyyy-MM-dd}&do={now:yyyy-MM-dd}"));
        Assert.Contains("Najviše vremena ode na korak „put do mesta“", page);
        Assert.Contains("Spora", page);
        Assert.Contains("Period nije ispravan", WebUtility.HtmlDecode(await client.GetStringAsync("/prekidi/analiza?od=2026-05-01&do=2026-01-01")));
    }

    [Fact]
    public async Task The_outage_page_the_list_and_the_contact_centre_get_the_estimate_of_the_system()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var now = engine.Snapshot.Time;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            for (var i = 0; i < 6; i++)
            {
                var from = now.AddDays(-10 - i);
                db.Outages.Add(new()
                {
                    Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Equipment, StartedAt = from, EndedAt = from.AddMinutes(90),
                    Stations = [new() { Station = "Z13", Customers = 10, From = from, To = from.AddMinutes(90) }],
                });
            }
            db.Outages.Add(new()
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Reported, Cause = OutageCause.Equipment, StartedAt = now.AddMinutes(-30), Device = "Z13",
                Stations = [new() { Station = "Z13", Customers = 10, From = now.AddMinutes(-30) }],
            });
            await db.SaveChangesAsync();
        }
        var reports = app.Services.GetRequiredService<OutageReports>();
        var running = (await reports.RunningAsync(engine.Scope)).Single();
        var estimate = (await reports.EstimatesAsync(engine.Scope, now))[running.Id]!;
        Assert.Equal(6, estimate.Samples);
        Assert.InRange(estimate.Expected - now, TimeSpan.FromMinutes(60), TimeSpan.FromMinutes(65));

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "ana", password)).StatusCode);
        Assert.Contains("(sistem)", WebUtility.HtmlDecode(await client.GetStringAsync("/prekidi")));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/prekidi/{running.Id}"));
        Assert.Contains("Procena sistema iz istorije: 6 ranijih prekida", page);
        Assert.Contains("Uzmi procenu sistema", page);
        Assert.Contains("Gde je otišlo vreme", page);
        Assert.Contains("Bez naloga", page);

        var desk = new OutageDesk(await WebTests.SignInAsync(app, "pera", Roles.Dispatcher), app.Services.GetRequiredService<GridHost>(), engine,
            app.Services.GetRequiredService<WorkFeed>(), app.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var call = await desk.ReceiveAsync(new() { Kind = CallKind.NoSupply, Station = "Z13" });
        Assert.Contains("Po ranijim sličnim prekidima, napajanje se vraća oko", call.Text);
    }
}
