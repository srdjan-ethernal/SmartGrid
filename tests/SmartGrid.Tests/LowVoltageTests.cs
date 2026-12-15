using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>The 0.4 kV network: its feeders in the model, and customers who are counted only once.</summary>
public sealed class LowVoltageTests : AppTest
{
    private static readonly DateTime Noon = new(2026, 3, 10, 12, 0, 0);

    private static Interruption Station(int from, int? to, int customers = 100) => new("Z13", "", customers, Noon.AddMinutes(from), to is { } t ? Noon.AddMinutes(t) : null);
    private static Interruption Low(int customers, int from, int? to) => Station(from, to, customers) with { LowVoltage = true };

    private static void Check(Interruption[] all, double minutes, long sustained, long momentary, params int[] repeated)
    {
        var now = Noon.AddMinutes(300);
        var shares = OutageStatistics.Shares(all, now);
        Assert.Equal(repeated, shares.Select(s => s.Repeated));
        var total = OutageStatistics.Sum(shares, 100, 0);
        Assert.Equal((minutes, sustained, momentary), (total.CustomerMinutes, total.SustainedInterruptions, total.MomentaryInterruptions));
    }

    [Fact]
    public void A_customer_without_supply_for_two_reasons_is_counted_once()
    {
        // 10 customers from 0 to 180, the other 90 from 60 to 120.
        Check([Low(10, 0, 180), Station(60, 120)], 10 * 180 + 90 * 60, 100, 0, 0, 10);
        // The fault was found only when the station came back: they were dark from the beginning of the first outage.
        Check([Station(0, 60), Low(10, 60, 180)], 10 * 180 + 90 * 60, 100, 0, 0, 10);
        // Repaired while the station was still dark.
        Check([Low(10, 0, 90), Station(60, 120)], 10 * 120 + 90 * 60, 100, 0, 0, 10);
        // Two feeders, and nothing to do with the third outage, which is later.
        Check([Low(10, 0, 180), Low(20, 30, 100), Station(60, 120), Station(200, 210)], 10 * 180 + 20 * 90 + 70 * 60 + 100 * 10, 200, 0, 0, 0, 30, 0);
        // A short interruption of the station inside a long one is not a short one for those who were already dark.
        Check([Low(10, 0, 180), Station(60, 62)], 10 * 180, 10, 90, 0, 10);
        // Two short ones that make a long one together.
        Check([Station(0, 2), Low(10, 2, 4)], 10 * 4, 10, 90, 0, 10);
        // Both still last.
        Check([Low(10, 0, null), Station(290, null)], 10 * 300 + 90 * 10, 100, 0, 0, 10);
        // Other customers, other times: nothing changes.
        Check([Low(10, 0, 30), Station(31, 60)], 10 * 30 + 100 * 29, 110, 0, 0, 0);
    }

    [Fact]
    public void Every_customer_followed_alone_gives_the_same_figures()
    {
        var random = new Random(12);
        for (var round = 0; round < 300; round++)
        {
            List<(int From, int To)> Spans(int most)
            {
                var (list, t) = (new List<(int, int)>(), random.Next(0, 40));
                for (var i = random.Next(0, most + 1); i > 0; i--)
                {
                    var end = t + random.Next(1, 60);
                    list.Add((t, end));
                    t = end + random.Next(1, 50);
                }
                return list;
            }
            var whole = Spans(4);
            var feeders = Enumerable.Range(0, 3).Select(i => (Customers: 5 + i * 10, Spans: Spans(3))).ToList();
            var all = whole.Select(s => Station(s.From, s.To)).Concat(feeders.SelectMany(f => f.Spans.Select(s => Low(f.Customers, s.From, s.To)))).OrderBy(_ => random.Next()).ToList();
            var figures = OutageStatistics.Compute(all, 100, Noon.AddMinutes(1000));

            var (minutes, sustained, momentary) = (0, 0, 0);
            foreach (var (customers, spans) in feeders.Append((100 - feeders.Sum(f => f.Customers), [])))
            {
                var merged = new List<(int From, int To)>();
                foreach (var s in spans.Concat(whole).OrderBy(s => s.From))
                    if (merged.Count > 0 && s.From <= merged[^1].To) merged[^1] = (merged[^1].From, Math.Max(merged[^1].To, s.To));
                    else merged.Add(s);
                minutes += customers * merged.Where(m => m.To - m.From > 3).Sum(m => m.To - m.From);
                sustained += customers * merged.Count(m => m.To - m.From > 3);
                momentary += customers * merged.Count(m => m.To - m.From <= 3);
            }
            Assert.Equal((minutes, sustained, momentary), (Math.Round(figures.CustomerMinutes, 6), figures.SustainedInterruptions, figures.MomentaryInterruptions));
        }
    }

    [Fact]
    public void The_likely_feeder_is_the_only_one_with_enough_calls()
    {
        static string Likely(params (string, int)[] counts) => CallAnalysis.LikelyLowFeeder(counts.ToDictionary(c => c.Item1, c => c.Item2));
        Assert.Equal("1", Likely(("1", 3), ("2", 1), ("", 2)));
        Assert.Equal("1", Likely(("1", 2)));
        Assert.Equal("", Likely(("1", 3), ("2", 4)));   // the station itself
        Assert.Equal("", Likely(("1", 2), ("2", 2)));
        Assert.Equal("", Likely(("", 5)));
    }

    private static readonly LowFeeder[] Feeders = [new("Z13", "1", "Pijaca levo", 250), new("Z13", "2"), new("Z14", "1", "", 160)];

    private static ImportResult Import(GridModel model, Action<XLWorkbook>? edit = null)
    {
        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        edit?.Invoke(book);
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        return ExcelNetwork.Import(stream, "x");
    }

    [Fact]
    public void Low_voltage_feeders_go_through_Excel_and_mistakes_are_named()
    {
        var model = SampleGrid.Create().WithLowFeeders(Feeders);
        var back = Import(model);
        Assert.Empty(back.Messages);
        Assert.Equal(Feeders, back.Model!.LowFeeders);
        Assert.Equal(["1", "2"], back.Model.LowFeedersOf("z13").Select(f => f.Id));
        // Positions and orders of a running network are kept by its fingerprint.
        Assert.Equal(EngineState.Fingerprint(SampleGrid.Create()), EngineState.Fingerprint(back.Model));
        Assert.Equal(Feeders, JsonSerializer.Deserialize<GridModel>(JsonSerializer.Serialize(model))!.LowFeeders);

        // A file from before has no such sheet.
        Assert.Empty(Import(model, b => b.Worksheet("Izvodi 0,4 kV").Delete()).Model!.LowFeeders);

        var wrong = Import(model, b =>
        {
            var s = b.Worksheet("Izvodi 0,4 kV");
            s.Cell(3, 2).Value = "1";
            s.Cell(4, 1).Value = "NEMA";
            s.Cell(5, 1).Value = "Z15";
            s.Cell(6, 1).Value = "Z15";
            s.Cell(6, 2).Value = "1";
            s.Cell(6, 4).Value = 0;
        });
        Assert.Null(wrong.Model);
        Assert.Equal(4, wrong.Errors.Count());
        Assert.Contains(wrong.Errors, m => m.Place == "Izvodi 0,4 kV, red 3" && m.Text.Contains("već postoji u redu 2"));
        Assert.Contains(wrong.Errors, m => m.Place == "Izvodi 0,4 kV, red 4" && m.Text.Contains("NEMA"));
        Assert.Contains(wrong.Errors, m => m.Place == "Izvodi 0,4 kV, red 5" && m.Text.Contains("nedostaje"));
        Assert.Contains(wrong.Errors, m => m.Place == "Izvodi 0,4 kV, red 6" && m.Text.Contains("Osigurač"));
    }

    [Fact]
    public void Versions_show_what_changes_in_the_low_voltage_network()
    {
        var plain = SampleGrid.Create();
        var old = plain.WithLowFeeders(Feeders);
        Assert.True(NetworkComparison.Create(old, plain.WithLowFeeders([.. Feeders.Reverse()])).IsEmpty);
        var changes = NetworkComparison.Create(old, plain.WithLowFeeders([new("Z13", "1", "Pijaca levo", 315), new("Z14", "1", "", 160), new("Z15", "4")])).Changes;
        Assert.Equal([("Z13, izvod 2", ElementChangeKind.Removed), ("Z15, izvod 4", ElementChangeKind.Added), ("Z13, izvod 1", ElementChangeKind.Changed)], changes.Select(c => (c.Id, c.Kind)));
        Assert.Equal(new FieldChange("Osigurač (A)", "250", "315"), Assert.Single(changes.Last().Fields));

        // Importing it for the first time is one change, not a hundred thousand.
        var first = Assert.Single(NetworkComparison.Create(plain, old).Changes);
        Assert.Equal((ElementGroup.LowVoltage, ElementChangeKind.Added, "izvoda: 3, stanica: 2"), (first.Group, first.Kind, first.Name));
        Assert.True(Assert.Single(NetworkComparison.Create(old, plain).Changes) is { Kind: ElementChangeKind.Removed, Important: true });
    }

    private sealed record Desk(WebApplicationFactory<Program> App, GridEngine Engine, OutageDesk Outages, IntegrationDesk Systems, OutageReports Reports)
    {
        public Task<DmsDb> OpenAsync() => App.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync();
        public async Task<OutageRow> FindAsync(string station, string feeder) =>
            (await Reports.RunningAsync(Engine.Scope)).Single(o => o.Origin == OutageOrigin.Reported && o.Device == station && o.LowFeeder == feeder);
    }

    /// <summary>Z15 has 20 metering points on feeder 1, 10 on feeder 2 and 2 without a feeder.</summary>
    private async Task<Desk> OpenAsync()
    {
        var app = Start();
        var s = app.Services;
        var (host, feed, database) = (s.GetRequiredService<GridHost>(), s.GetRequiredService<WorkFeed>(), s.GetRequiredService<IDbContextFactory<DmsDb>>());
        host.Current.SetClock(false, 1, "test");
        var systems = new IntegrationDesk(await WebTests.SignInAsync(app, "admin", Roles.Administrator), host, feed, database, TimeProvider.System);
        var result = await systems.ImportPointsAsync([
            .. Enumerable.Range(1, 20).Select(i => new MeteringLine(i, $"1-{i}", "Z15", "1")),
            .. Enumerable.Range(1, 10).Select(i => new MeteringLine(i, $"2-{i}", "z15", "2")),
            new(90, "0-1", "Z15"), new(91, "0-2", "Z15"), new(92, "X-1", "Z11", "1")], "mesta.xlsx");
        Assert.True(result.Ok, result.Message);
        Assert.Contains("Z15, izvod 2", result.Message);
        return new(app, host.Current, new(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, host.Current, feed, database), systems, s.GetRequiredService<OutageReports>());
    }

    [Fact]
    public async Task A_call_with_a_metering_point_finds_the_station_the_feeder_and_the_outage()
    {
        var desk = await OpenAsync();
        var now = desk.Engine.Snapshot.Time;
        Assert.Equal(new CustomerPlace("2-3", "Z15", "2", true), await desk.Outages.FindPointAsync(" 2-3 "));
        Assert.Null(await desk.Outages.FindPointAsync("nema"));
        Assert.Equal(33, await desk.Systems.PointsWithFeederAsync() + 2);

        var calls = new List<CallRow>();
        foreach (var point in new[] { "1-1", "1-2", "2-1" }) calls.Add((await desk.Outages.ReceiveAsync(new() { MeteringPoint = point })).Call!);
        // The billing system knows better than whoever typed the station.
        calls.Add((await desk.Outages.ReceiveAsync(new() { MeteringPoint = "1-3", Station = "Z11" })).Call!);
        Assert.All(calls, c => Assert.Equal(("Z15", null), (c.Station, c.OutageId)));
        Assert.Equal(["1", "1", "2", "1"], calls.Select(c => c.LowFeeder));
        Assert.Single(desk.Outages.Suspect(await desk.Outages.CallsAsync(false)));

        Assert.Contains("nema izvod", (await desk.Outages.ReportLocalAsync("Z15", 5, now.AddMinutes(-20), "", "9")).Message);
        Assert.Contains("20 mernih mesta", (await desk.Outages.ReportLocalAsync("Z15", 21, now.AddMinutes(-20), "", "1")).Message);
        var recorded = await desk.Outages.ReportLocalAsync("Z15", 20, now.AddMinutes(-20), "", "1");
        Assert.True(recorded.Ok, recorded.Message);
        var first = await desk.FindAsync("Z15", "1");
        // Only those on the feeder belong to the outage.
        Assert.Equal(["1-1", "1-2", "1-3"], (await desk.Outages.CallsAsync(false, outage: first.Id)).Select(c => c.MeteringPoint).Order());

        Assert.Equal(first.Id, (await desk.Outages.ReceiveAsync(new() { MeteringPoint = "1-9" })).Call!.OutageId);
        var other = await desk.Outages.ReceiveAsync(new() { MeteringPoint = "2-2" });
        Assert.Null(other.Call!.OutageId);
        Assert.Contains("na izvodu 0,4 kV 2", other.Text);
        var unknown = await desk.Outages.ReceiveAsync(new() { Station = "Z15" });
        Assert.Null(unknown.Call!.OutageId);
        Assert.Contains("Broj mernog mesta", unknown.Text);
        var unlisted = await desk.Outages.ReceiveAsync(new() { MeteringPoint = "nema", Station = "Z15" });
        Assert.Contains("nije u spisku", unlisted.Text);
        Assert.False((await desk.Outages.ReceiveAsync(new() { MeteringPoint = "nema" })).Ok);

        // One customer must not be in two open outages.
        Assert.False((await desk.Outages.ReportLocalAsync("Z15", 5, now.AddMinutes(-5), "", "1")).Ok);
        Assert.Contains("Izaberi izvod", (await desk.Outages.ReportLocalAsync("Z15", 5, now.AddMinutes(-5), "")).Message);
        Assert.True((await desk.Outages.ReportLocalAsync("Z15", 10, now.AddMinutes(-5), "", "2")).Ok);

        var states = await desk.Systems.LowFeedersAsync("Z15");
        Assert.Equal([("1", 20, true), ("2", 10, true), ("", 2, false)], states.Select(f => (f.Id, f.Customers, f.OutageId is not null)));

        var viewer = new OutageDesk(await WebTests.SignInAsync(desk.App, "gost", Roles.Viewer), desk.App.Services.GetRequiredService<GridHost>(), desk.Engine,
            desk.App.Services.GetRequiredService<WorkFeed>(), desk.App.Services.GetRequiredService<IDbContextFactory<DmsDb>>());
        Assert.All(await viewer.CallsAsync(false), c => Assert.Equal("", c.MeteringPoint));
        Assert.Null(await viewer.FindPointAsync("1-1"));
    }

    [Fact]
    public async Task Meters_show_the_feeder_and_what_is_already_known_is_not_repeated()
    {
        var desk = await OpenAsync();
        var now = DateTime.Now;
        async Task DarkAsync(params string[] numbers)
        {
            await using var db = await desk.OpenAsync();
            db.MeterStates.AddRange(numbers.Select(n => new MeterStateRow { Number = n, Station = "Z15", Dark = true, Since = now.AddMinutes(-30) }));
            await db.SaveChangesAsync();
        }
        await DarkAsync("1-1", "1-2", "1-3");
        Assert.Equal(["1"], Assert.Single((await desk.Systems.AlertsAsync()).Alerts).LowFeeders.Keys);
        await DarkAsync("2-1", "0-1");
        var alert = Assert.Single((await desk.Systems.AlertsAsync()).Alerts);
        Assert.Equal((5, "1"), (alert.Dark, CallAnalysis.LikelyLowFeeder(alert.LowFeeders)));
        Assert.Equal(["", "1", "2"], alert.LowFeeders.Keys.Order());

        Assert.True((await desk.Outages.ReportLocalAsync("Z15", 3, desk.Engine.Snapshot.Time.AddMinutes(-20), "", "1")).Ok);
        Assert.Empty((await desk.Systems.AlertsAsync()).Alerts);   // one meter on feeder 2 may be its own fuse
        await DarkAsync("2-2", "2-3");
        alert = Assert.Single((await desk.Systems.AlertsAsync()).Alerts);
        Assert.Equal((3, "2"), (alert.Dark, CallAnalysis.LikelyLowFeeder(alert.LowFeeders)));

        // After the end only meters of that feeder are its hidden faults. Feeder 2 has its own open outage.
        Assert.True((await desk.Outages.ReportLocalAsync("Z15", 3, desk.Engine.Snapshot.Time.AddMinutes(-20), "", "2")).Ok);
        var first = await desk.FindAsync("Z15", "1");
        // Silent meters are no sign of the end until one of this feeder says that the voltage is back.
        Assert.False(await desk.Systems.ReturnReportedAsync(first));
        await using (var db = await desk.OpenAsync())
        {
            db.MeterStates.Add(new() { Number = "1-9", Station = "Z15", Dark = false, Since = first.StartedAt.AddMinutes(5) });
            await db.SaveChangesAsync();
        }
        Assert.True(await desk.Systems.ReturnReportedAsync(first));
        Assert.False(await desk.Systems.ReturnReportedAsync(await desk.FindAsync("Z15", "2")));
        Assert.True((await desk.Outages.EndLocalAsync(first.Id, desk.Engine.Snapshot.Time)).Ok);
        first = (await desk.Reports.FindAsync(desk.Engine.Scope, first.Id))!;
        first.EndedAt = now;
        Assert.Equal(["1-1", "1-2", "1-3"], (await desk.Systems.StillDarkAsync(first)).Select(s => s.Number));
    }

    [Fact]
    public async Task Reports_count_the_customer_once_also_when_the_first_outage_began_before_the_period()
    {
        var desk = await OpenAsync();
        var (scope, day, total) = (desk.Engine.Scope, new DateTime(2026, 1, 20), 1000);
        OutageRow Outage(OutageOrigin origin, int customers, DateTime from, DateTime to, OutageCause cause) => new()
        {
            Key = Guid.NewGuid(), Scope = scope, Origin = origin, Device = "Z15", Feeder = "Z1", StartedAt = from, EndedAt = to, Cause = cause,
            Stations = [new() { Station = "Z15", Name = "Park", Customers = customers, From = from, To = to }],
        };
        var low = Outage(OutageOrigin.Reported, 20, day.AddHours(-2), day.AddHours(4), OutageCause.Equipment);
        var whole = Outage(OutageOrigin.Trip, 290, day.AddHours(1), day.AddHours(2), OutageCause.Weather);
        await using (var db = await desk.OpenAsync())
        {
            db.Outages.AddRange(low, whole);
            await db.SaveChangesAsync();
        }
        Task<OutageReport> ReportAsync(DateTime from, DateTime to) => desk.Reports.ComputeAsync(scope, total, from, to, day.AddDays(5));

        var all = await ReportAsync(day.AddDays(-1), day.AddDays(1));
        Assert.Equal((20 * 360 + 270 * 60, 290), (all.Total.CustomerMinutes, all.Total.SustainedInterruptions));
        Assert.Equal(all.Total.CustomerMinutes, all.ByCause.Sum(g => g.Figures.CustomerMinutes));
        Assert.Equal((0, 20), (all.Shares[low.Id].Repeated, all.Shares[whole.Id].Repeated));

        var before = await ReportAsync(day.AddDays(-1), day);
        var after = await ReportAsync(day, day.AddDays(1));
        Assert.Equal(whole.Id, Assert.Single(after.Outages).Id);
        Assert.Equal(all.Total.CustomerMinutes, before.Total.CustomerMinutes + after.Total.CustomerMinutes);
        Assert.Equal(all.Total.SustainedInterruptions, before.Total.SustainedInterruptions + after.Total.SustainedInterruptions);

        foreach (var row in new[] { low, whole })
        {
            var (share, together) = await desk.Reports.ShareAsync((await desk.Reports.FindAsync(scope, row.Id))!, total, day.AddDays(5));
            Assert.Equal(all.Shares[row.Id], share);
            Assert.Equal([row == low ? whole.Id : low.Id], together);
        }
        using var book = new XLWorkbook(new MemoryStream(OutageReports.Export(all, "Mreža", "Simulacija")));
        Assert.Contains(book.Worksheet("Prekidi").RowsUsed().Skip(1), r => r.LastCellUsed()!.GetString() == "20");
    }

    [Fact]
    public async Task Other_systems_send_and_get_the_feeder()
    {
        var desk = await OpenAsync();
        async Task<HttpClient> ConnectAsync(string name, SystemKind kind)
        {
            var client = desk.App.CreateClient();
            client.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, (await desk.Systems.AddAsync(name, kind, 0)).Key);
            return client;
        }
        static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        }
        var (billing, centre) = (await ConnectAsync("Obračun", SystemKind.Billing), await ConnectAsync("Kontakt centar", SystemKind.ContactCenter));
        var stored = await JsonAsync(await billing.PutAsJsonAsync("/api/v1/merna-mesta", new object[]
            { new { broj = "A", stanica = "Z15", izvod = "1" }, new { broj = "B", stanica = "Z15", izvod = "2" }, new { broj = "C", stanica = "Z15" } }));
        Assert.Equal((3, 1, 2), (stored.GetProperty("uvezeno").GetInt32(), stored.GetProperty("bezIzvoda").GetInt32(), stored.GetProperty("nepoznatiIzvodi").GetArrayLength()));

        Assert.True((await desk.Outages.ReportLocalAsync("Z15", 1, desk.Engine.Snapshot.Time.AddMinutes(-10), "", "1")).Ok);
        var outage = await desk.FindAsync("Z15", "1");
        async Task<(bool, int?, int)> SupplyAsync(string point)
        {
            var answer = await JsonAsync(await centre.GetAsync($"/api/v1/napajanje?mernoMesto={point}"));
            var known = answer.GetProperty("prekid");
            return (answer.GetProperty("napon").GetBoolean(), known.ValueKind == JsonValueKind.Null ? null : known.GetProperty("broj").GetInt32(), answer.GetProperty("izvodiBezNapona").GetArrayLength());
        }
        Assert.Equal((false, outage.Id, 0), await SupplyAsync("A"));
        Assert.Equal((true, null, 0), await SupplyAsync("B"));
        Assert.Equal((true, null, 1), await SupplyAsync("C"));
        var call = await JsonAsync(await centre.PostAsJsonAsync("/api/v1/prijave", new { vrsta = "bez-napona", mernoMesto = "A" }));
        Assert.Equal(("Z15", "1", outage.Id), (call.GetProperty("stanica").GetString(), call.GetProperty("izvod").GetString(), call.GetProperty("prekid").GetInt32()));
        Assert.Equal("1", (await JsonAsync(await centre.GetAsync("/api/v1/prekidi"))).GetProperty("prekidi")[0].GetProperty("izvod").GetString());
    }

    [Fact]
    public async Task A_version_without_a_feeder_names_the_metering_points_that_lose_it()
    {
        var desk = await OpenAsync();
        async Task<NetworkAdministration> NetworksAsync(string user) =>
            ActivatorUtilities.CreateInstance<NetworkAdministration>(desk.App.Services, await WebTests.SignInAsync(desk.App, user, Roles.Administrator));
        var (networks, second) = (await NetworksAsync("sefica"), await NetworksAsync("mika"));
        // The sample has no low-voltage network, so nothing disappears.
        var id = (await networks.ImportAsync(SampleGrid.Create().WithLowFeeders([new("Z15", "1"), new("Z15", "2"), new("Z11", "1")]), "niski.xlsx")).Id;
        var review = (await networks.ReviewAsync(id))!;
        Assert.Empty(review.Records);
        Assert.Equal(ElementGroup.LowVoltage, Assert.Single(review.Comparison.Changes).Group);

        Assert.True((await networks.SubmitAsync(id, "Niski napon")).Ok);
        Assert.True((await second.ApproveAsync(id)).Ok);
        var activated = await networks.ActivateAsync(id);
        Assert.True(activated.Ok, activated.Message);
        Assert.Equal([("1", true, 20), ("2", true, 10), ("", false, 2)], (await desk.Systems.LowFeedersAsync("Z15")).Select(f => (f.Id, f.InNetwork, f.Customers)));

        var smaller = (await networks.ImportAsync(SampleGrid.Create().WithLowFeeders([new("Z15", "1"), new("Z11", "1")]), "manje.xlsx")).Id;
        Assert.Equal(["Merna mesta čijeg izvoda 0,4 kV više nema: 10"], (await networks.ReviewAsync(smaller))!.Records);
        var none = (await networks.ImportAsync(SampleGrid.Create(), "bez.xlsx")).Id;
        Assert.Equal(["Merna mesta čijeg izvoda 0,4 kV više nema: 31"], (await networks.ReviewAsync(none))!.Records);
    }
}
