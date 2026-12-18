using System.Net;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The report about one outage, for the regulator: on a page to print and as a Word document.</summary>
public sealed class OutageStatementTests : AppTest
{
    [Fact]
    public async Task The_report_says_what_happened_to_whom_and_for_how_long_without_personal_data()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var start = engine.Snapshot.Time.AddHours(-2);
        int id;
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            var outage = new OutageRow
            {
                Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Device = "Z12-P", Feeder = "Z1", Section = "Z13-Z14",
                StartedAt = start, EndedAt = start.AddMinutes(95), Cause = OutageCause.Vegetation, EnergyKwh = 840, Note = "Grana na vodu",
                Stations =
                [
                    new() { Station = "Z13", Name = "Škola", Customers = 120, From = start, To = start.AddMinutes(2), Position = 0 },
                    new() { Station = "Z14", Name = "Dom zdravlja", Customers = 45, From = start, To = start.AddMinutes(95), Position = 1 },
                ],
            };
            db.Outages.Add(outage);
            await db.SaveChangesAsync();
            id = outage.Id;
            db.Calls.Add(new() { Scope = engine.Scope, Station = "Z14", OutageId = id, Caller = "Petar Petrović", Phone = "0601234567", ReceivedAt = start.AddMinutes(5) });
            db.Orders.Add(new() { Scope = engine.Scope, Title = "Uklanjanje grane", OutageId = id, CreatedAt = start, CreatedBy = "ana" });
            await db.SaveChangesAsync();
        }

        var statement = (await app.Services.GetRequiredService<OutageReports>().StatementAsync(engine, host.World.Mode, id, "ana"))!;
        Assert.Equal([165, 45, 0], statement.Course.Select(c => c.Total));
        Assert.Equal(165, statement.Peak);
        // Z13 was back within three minutes: a short interruption, outside SAIDI and SAIFI.
        Assert.Equal((45, 120), (statement.Figures.SustainedInterruptions, statement.Figures.MomentaryInterruptions));
        Assert.Equal(45 * 95, statement.Figures.CustomerMinutes, 3);
        Assert.Contains(statement.Facts(), f => f == ("Mesto kvara", "deonica Z13-Z14"));
        Assert.Contains(statement.Effects(), f => f == ("Prijava potrošača", "1"));
        Assert.Contains("Simulacija", statement.Footer, StringComparison.OrdinalIgnoreCase);

        var text = Text(statement.Word());
        Assert.Contains("Izveštaj o prekidu napajanja br.", text);
        Assert.Contains("Rastinje", text);
        Assert.Contains("Dom zdravlja", text);
        Assert.Contains("Uklanjanje grane", text);
        Assert.DoesNotContain("Petrović", text);
        Assert.DoesNotContain("0601234567", text);

        // Anyone signed in may take it, nobody else.
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "gost", Roles.Viewer, password: password);
        var anonymous = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.NotEqual(HttpStatusCode.OK, (await anonymous.GetAsync($"/prekidi/{id}/izvestaj.docx")).StatusCode);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var file = await client.GetAsync($"/prekidi/{id}/izvestaj.docx");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("Dom zdravlja", Text(await file.Content.ReadAsByteArrayAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/prekidi/9999/izvestaj.docx")).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/prekidi/{id}/izvestaj"));
        Assert.Contains("Štampaj ili sačuvaj kao PDF", page);
        Assert.Contains("Grana na vodu", page);
    }

    [Fact]
    public async Task The_report_of_a_period_compares_it_with_the_period_before()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var day = engine.Snapshot.Time.Date;
        var (from, to) = (day.AddDays(-9), day.AddDays(1));
        OutageRow Outage(DateTime start, int minutes, int customers, string feeder, OutageCause cause) => new()
        {
            Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Feeder = feeder, Cause = cause, StartedAt = start, EndedAt = start.AddMinutes(minutes),
            Stations = [new() { Station = "Z13", Name = "Škola", Customers = customers, From = start, To = start.AddMinutes(minutes) }],
        };
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            db.Outages.AddRange(
                Outage(from.AddDays(2).AddHours(10), 60, 100, "Z1", OutageCause.Vegetation),
                Outage(from.AddDays(5).AddHours(10), 30, 200, "Z2", OutageCause.Equipment),
                // The period before: ten days, one outage half as long.
                Outage(from.AddDays(-3), 30, 100, "Z1", OutageCause.Vegetation));
            await db.SaveChangesAsync();
        }

        var statement = await app.Services.GetRequiredService<OutageReports>().PeriodStatementAsync(engine, host.World.Mode, from, to, "ana");
        Assert.Equal((from.AddDays(-10), from), (statement.Before.From, statement.Before.To));
        var saidi = statement.Indicators()[0];
        var total = engine.Model.TotalCustomers;
        Assert.Equal((100 * 60 + 200 * 30) / (double)total, saidi.Now, 6);
        Assert.Equal(100 * 30 / (double)total, saidi.Before, 6);
        Assert.Equal("+300%", saidi.Change);
        Assert.True(saidi.Worse);
        Assert.Equal(["Z1", "Z2"], statement.WorstFeeders().Select(f => f.Name.Replace("Izvod ", "")).Order());
        Assert.Equal(2, statement.LargestOutages().Count);
        Assert.Contains("+300%", statement.Summary);

        var text = Text(statement.Word());
        Assert.Contains("Izveštaj o pouzdanosti napajanja", text);
        Assert.Contains("Rastinje", text);
        Assert.Contains("Kvar opreme", text);
        Assert.Contains("+300%", text);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "gost", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "gost", password)).StatusCode);
        var query = $"od={from:yyyy-MM-dd}&do={day:yyyy-MM-dd}";
        var file = await client.GetAsync($"/prekidi/pouzdanost.docx?{query}");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Contains("+300%", Text(await file.Content.ReadAsByteArrayAsync()));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/prekidi/pouzdanost.docx?od={day:yyyy-MM-dd}&do={from:yyyy-MM-dd}")).StatusCode);
        var page = WebUtility.HtmlDecode(await client.GetStringAsync($"/prekidi/pouzdanost?{query}"));
        Assert.Contains("Štampaj ili sačuvaj kao PDF", page);
        Assert.Contains("+300%", page);
        Assert.Contains("Period nije ispravan", WebUtility.HtmlDecode(await client.GetStringAsync("/prekidi/pouzdanost?od=x")));
    }

    [Fact]
    public async Task Feeders_are_coloured_by_the_minutes_of_their_own_customers_against_the_network()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var (model, now) = (engine.Model, engine.Snapshot.Time);
        var (from, to) = (now.Date.AddDays(-30), now.Date.AddDays(1));
        OutageRow Outage(string feeder, int minutes, int customers, int daysAgo) => new()
        {
            Key = Guid.NewGuid(), Scope = engine.Scope, Origin = OutageOrigin.Trip, Feeder = feeder, Cause = OutageCause.Equipment,
            StartedAt = now.AddDays(-daysAgo), EndedAt = now.AddDays(-daysAgo).AddMinutes(minutes),
            Stations = [new() { Station = "Z13", Customers = customers, From = now.AddDays(-daysAgo), To = now.AddDays(-daysAgo).AddMinutes(minutes) }],
        };
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            db.Outages.AddRange(Outage("Z1", 120, 400, 3), Outage("Z2", 10, 50, 5), Outage("Z2", 2, 300, 6), Outage("", 60, 10, 7));
            await db.SaveChangesAsync();
        }

        var report = await app.Services.GetRequiredService<OutageReports>().ComputeAsync(engine.Scope, model.TotalCustomers, from, to, now);
        var reliability = FeederReliability.Create(model, engine.Snapshot.Topology, report);
        var (z1, z2) = (reliability.Feeders.Single(f => f.Feeder.Id == "Z1"), reliability.Feeders.Single(f => f.Feeder.Id == "Z2"));
        Assert.True(z1.Customers > 0);
        Assert.Equal(400 * 120 / (double)z1.Customers, z1.Saidi, 6);
        Assert.Equal(3, z1.Step);
        Assert.Equal((1, 1), (z2.Sustained, z2.Momentary));
        Assert.Equal(z1.Saidi > 2 * reliability.Saidi ? 3 : 2, z1.Step);
        Assert.Equal(z2.Saidi > reliability.Saidi ? 2 : 1, z2.Step);
        Assert.Equal(1, reliability.Unassigned);
        Assert.Equal("Z1", reliability.Worst.First().Feeder.Id);
        Assert.All(reliability.Feeders.Where(f => f.Feeder.Id is not ("Z1" or "Z2")), f => Assert.Equal(0, f.Step));
        Assert.Same(z1, reliability.Of(z1.Feeder.Index));
    }

    private static string Text(byte[] docx)
    {
        using var document = WordprocessingDocument.Open(new MemoryStream(docx), false);
        return document.MainDocumentPart!.Document.Body!.InnerText;
    }
}
