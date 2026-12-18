using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>What happened in the control centre in a day, and what the next shift takes over.</summary>
public sealed class DailyReportTests : AppTest
{
    [Fact]
    public async Task The_report_tells_outages_alarms_what_people_did_orders_and_what_is_left()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var now = engine.Snapshot.Time;
        var mode = host.World.Mode;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "ana", Roles.Dispatcher, password: password);
        await using (var db = await database.CreateDbContextAsync())
        {
            db.Outages.AddRange(
                new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Cause = OutageCause.Weather, StartedAt = now.AddHours(-3), EndedAt = now.AddHours(-2), Feeder = "Z1",
                    Stations = [new() { Station = "Z13", Customers = 120, From = now.AddHours(-3), To = now.AddHours(-2) }] },
                new() { Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Cause = OutageCause.Weather, StartedAt = now.AddDays(-3), EndedAt = now.AddDays(-3).AddHours(1),
                    Stations = [new() { Station = "Z13", Customers = 50, From = now.AddDays(-3), To = now.AddDays(-3).AddHours(1) }] });
            db.Events.AddRange(
                new() { Time = now.AddHours(-3), RecordedAt = DateTime.UtcNow, Source = "Alarm", Text = "Ispad TSZ/Z11", Severity = Severity.Critical, Mode = mode },
                new() { Time = now.AddHours(-2), RecordedAt = DateTime.UtcNow, Source = "Alarm", Text = "Prestao: Ispad TSZ/Z11", Severity = Severity.Info, Mode = mode },
                new() { Time = now.AddHours(-2.5), RecordedAt = DateTime.UtcNow, Source = "ana", Text = "Poslata komanda: uključi P13", Severity = Severity.Info, Mode = mode },
                new() { Time = now.AddHours(-2.5), RecordedAt = DateTime.UtcNow, Source = "FLISR", Text = "Plan izračunat", Severity = Severity.Info, Mode = mode },
                new() { Time = now.AddHours(-1), RecordedAt = DateTime.UtcNow, Source = "ana", Text = "Iz druge vrste rada", Severity = Severity.Info, Mode = mode == OperatingMode.Live ? OperatingMode.Simulation : OperatingMode.Live });
            db.Orders.AddRange(
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Kvar Z13", Element = "Z13", Status = OrderStatus.Done, CreatedAt = now.AddHours(-3), FinishedAt = now.AddHours(-2) },
                new() { Scope = engine.Scope, Kind = OrderKind.Repair, Title = "Stub", Element = "Z14", Status = OrderStatus.Open, CreatedAt = now.AddHours(-1) },
                new() { Scope = engine.Scope, Kind = OrderKind.Maintenance, Title = "Zamena prekidača", Element = "Z15", NeedsIsolation = true, Status = OrderStatus.Assigned,
                    CreatedAt = now.AddDays(-2), PlannedFrom = now.AddHours(5), PlannedTo = now.AddHours(8) });
            await db.SaveChangesAsync();
        }

        var report = await DailyReport.CreateAsync(engine, mode, database, app.Services.GetRequiredService<OutageReports>(), "ana", now.AddHours(-12), now.AddHours(1));
        Assert.InRange(report.To, now, now.AddMinutes(30));
        var mine = report.Outages.Where(o => o.Feeder == "Z1" && o.Cause == OutageCause.Weather).ToList();
        Assert.Single(mine);
        Assert.True(report.Started >= 1 && report.Ended >= 1);
        Assert.DoesNotContain(report.Outages, o => o.StartedAt < now.AddDays(-1));
        Assert.True(report.Saidi > 0);
        Assert.Contains(report.Alarms, a => a.Text == "Ispad TSZ/Z11");
        Assert.DoesNotContain(report.Alarms, a => a.Text.StartsWith("Prestao"));
        Assert.Contains(report.Actions, a => a.Text == "Poslata komanda: uključi P13");
        Assert.DoesNotContain(report.Actions, a => a.Source == "FLISR" || a.Text == "Iz druge vrste rada");
        Assert.Equal((2, 1), (report.Opened.Count, report.Closed.Count));
        Assert.True(report.UpToNow);
        Assert.Contains(report.Left, l => l.StartsWith("Naloga bez ekipe:"));
        Assert.Contains(report.Left, l => l.StartsWith("Planirani rad") && l.Contains("Zamena prekidača"));
        Assert.StartsWith($"Prekida: {report.Outages.Count} (počelo {report.Started}, završeno {report.Ended})", report.Summary);

        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "ana", password)).StatusCode);
        var from = Uri.EscapeDataString(now.AddHours(-12).ToString("yyyy-MM-ddTHH:mm"));
        var to = Uri.EscapeDataString(now.ToString("yyyy-MM-ddTHH:mm"));
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/izvestaj?od={from}&do={to}"));
        Assert.Contains("Izveštaj dispečerskog centra", page);
        Assert.Contains("Preuzima sledeća smena", page);
        Assert.Contains("Poslata komanda: uključi P13", page);
        Assert.DoesNotContain("Iz druge vrste rada", page);
        Assert.Contains("href=\"/izvestaj\"", page);
        var word = await client.GetAsync($"/izvestaj.docx?od={from}&do={to}");
        Assert.Equal(HttpStatusCode.OK, word.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document", word.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/izvestaj.docx?od={to}&do={from}")).StatusCode);
        Assert.Contains("Period nije ispravan", WebUtility.HtmlDecode(await client.GetStringAsync($"/izvestaj?od={to}&do={from}")));
    }
}
