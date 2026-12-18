using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

[Collection(RealTime.Name)]
public class Iec61850ReportTests
{
    [Fact]
    public void A_report_is_read_back_as_it_was_written()
    {
        var position = Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.BitString, [0x06, 0x40]));
        var pdu = MmsReports.Report("rptA", "LD0/LLN0$Events", 10, [(9, Ber.Tlv(MmsData.Boolean, [1])), (2, position)]);
        var report = MmsReports.Read(Ber.Read(pdu))!;
        Assert.Equal(("rptA", "LD0/LLN0$Events"), (report.ReportId, report.DataSet));
        Assert.Equal([2, 9], report.Values.Select(v => v.Member));
        Assert.Equal(0.0, report.Values[0].Value.Reading()!.Value.Value);
        Assert.Equal(1.0, report.Values[1].Value.Reading()!.Value.Value);
        Assert.Equal(("LD0", "LLN0$Events"), MmsReports.DataSet("LD0/LLN0.Events"));
        Assert.Equal(["LLN0$BR$brcbA"], MmsReports.Controls(["LLN0$BR$brcbA", "LLN0$BR$brcbA$DatSet", "XCBR1$ST$Pos", "LLN0$ST$Mod"]));
    }

    [Fact]
    public async Task The_master_enables_a_report_and_takes_changes_from_it_instead_of_reading()
    {
        await using var server = new MmsTestServer();
        server.SetPosition("LD0", "XCBR1", closed: true);
        server.SetFloat("LD0", "MMXU1$MX$TotW$mag$f", 100f);
        server.Values[("LD0", "LLN0$BR$brcbA$DatSet")] = Ber.Text(MmsData.Visible, "LD0/LLN0$Events");
        server.Values[("LD0", "LLN0$BR$brcbA$RptID")] = Ber.Text(MmsData.Visible, "rptA");
        server.Values[("LD0", "LLN0$BR$brcbA$RptEna")] = Ber.Tlv(MmsData.Boolean, [0]);
        // Taken by another client.
        server.Values[("LD0", "LLN0$RP$urcbB$DatSet")] = Ber.Text(MmsData.Visible, "LD0/LLN0$Events");
        server.Values[("LD0", "LLN0$RP$urcbB$RptID")] = Ber.Text(MmsData.Visible, "rptB");
        server.Values[("LD0", "LLN0$RP$urcbB$RptEna")] = Ber.Tlv(MmsData.Boolean, [1]);
        server.Written = (_, _, _) => null;
        server.Other = pdu =>
        {
            var service = pdu.Children().Skip(1).First();
            if (service.Tag == MmsNames.Service && MmsNames.Asked(service) is (MmsNames.NamedVariable, "LD0", _))
                return MmsNames.Answer(["LLN0$BR$brcbA", "LLN0$BR$brcbA$DatSet", "LLN0$RP$urcbB", "MMXU1$MX$TotW", "XCBR1$ST$Pos"], false);
            if (service.Tag == MmsReports.GetVariableListAttributes && MmsReports.ListAsked(service) == ("LD0", "LLN0$Events"))
                return MmsReports.ListAttributesAnswer([("LD0", "LLN0$ST$Mod"), ("LD0", "XCBR1$ST$Pos"), ("LD0", "MMXU1$MX$TotW")]);
            return null;
        };
        Iec61850Point[] points =
        [
            new(1, 1, "LD0/XCBR1.Pos", false, false),
            new(1, 2, "LD0/MMXU1.TotW.mag.f", true, false),
        ];
        var master = new Iec61850Master("127.0.0.1", server.Port, points);
        var received = new ConcurrentDictionary<int, Reading>();
        master.Received += (p, r) => received[p.Address] = r;
        using var stop = new CancellationTokenSource();
        var run = master.RunAsync(stop.Token);
        try
        {
            await Until(() => received.Count == 2 && master.Reporting == (2, 1), "izveštaj uključen");
            Assert.Contains(server.Writes, w => w.Item == "LLN0$BR$brcbA$RptEna");
            Assert.Contains(server.Writes, w => w.Item == "LLN0$BR$brcbA$GI");
            // Buffered: nothing to reserve. And the control block of another client is left alone.
            Assert.DoesNotContain(server.Writes, w => w.Item.EndsWith("$Resv", StringComparison.Ordinal) || w.Item.StartsWith("LLN0$RP$urcbB", StringComparison.Ordinal));

            // The device reports the breaker open and a new power; what it says to a read stays as it was.
            server.SetPosition("TMP", "X", closed: false);
            var power = new byte[5];
            power[0] = 8;
            System.Buffers.Binary.BinaryPrimitives.WriteSingleBigEndian(power.AsSpan(1), 250f);
            await server.PushAsync(MmsReports.Report("rptA", "LD0/LLN0$Events", 3,
                [(1, server.Values[("TMP", "X$ST$Pos")]), (2, Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.Structure, Ber.Tlv(MmsData.Float, power))))]));
            await Until(() => received[1].Value == 0 && received[2].Value == 250, "vrednosti iz izveštaja");
            // Reported values are not read every few seconds, so the old value does not come back.
            await Task.Delay(Iec61850Master.Poll * 2);
            Assert.Equal((0.0, 250.0), (received[1].Value, received[2].Value));
        }
        finally
        {
            await stop.CancelAsync();
            await run;
        }
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 15)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(30))
        {
            bool ok;
            try { ok = condition(); } catch (KeyNotFoundException) { ok = false; }
            if (ok) return;
        }
        Assert.Fail($"Nije dočekano: {what}");
    }
}

public class IndicatorPlacementTests
{
    [Fact]
    public void Indicators_go_where_they_cut_the_search_the_most_and_none_where_nothing_is_gained()
    {
        var model = SampleGrid.Create();
        var plans = IndicatorPlacement.Propose(model, new HashSet<int>(), perFeeder: 2);
        var z1 = plans.Single(p => p.Feeder == "Z1");
        Assert.Equal(2, z1.Proposed.Count);
        Assert.True(z1.NowKm > z1.AfterKm && z1.AfterKm > 0);
        Assert.True(z1.Proposed[0].SavedKm >= z1.Proposed[1].SavedKm);
        Assert.Equal(z1.Proposed[0].AfterKm, z1.Proposed[1].BeforeKm);
        // A remote station already bounds the parts, so it is never proposed.
        Assert.DoesNotContain(z1.Proposed, p => p.Station == "Z13");

        var everywhere = model.Buses.Where(b => !b.IsSource).Select(b => b.Index).ToHashSet();
        var full = IndicatorPlacement.Propose(model, everywhere).Single(p => p.Feeder == "Z1");
        Assert.Empty(full.Proposed);
        Assert.True(full.NowKm < z1.AfterKm);
    }

    [Fact]
    public void The_accuracy_of_the_calculated_places_comes_from_what_the_crews_found()
    {
        Assert.Equal(0, FindingAccuracy.Of([]).Count);
        FaultFindingRow Row(double computed, double found) => new() { ComputedKm = computed, FoundKm = found, FromBus = "Z14", Section = "Z14-Z15" };
        var accuracy = FindingAccuracy.Of([Row(1.0, 0.9), Row(0.5, 0.45), Row(0.8, 0.72), new() { FoundKm = 0.3 }]);
        Assert.Equal(3, accuracy.Count);
        Assert.Equal(-10, accuracy.BiasPercent, 6);
        Assert.Equal(80, accuracy.TypicalErrorM, 6);
        Assert.Contains("10% bliže", accuracy.Text);
    }
}

public class TransformerOutlookTests
{
    [Fact]
    public void An_evening_peak_ahead_is_seen_hours_before_the_oil_gets_there()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0);
        // Half loaded at noon, 130% from five in the afternoon for four hours.
        var loadings = Enumerable.Range(0, 25).Select(h => h is >= 5 and < 9 ? 130.0 : 50.0).ToList();
        var outlook = TransformerOutlook.Study(0, 45, now, loadings);
        Assert.NotNull(outlook.Over);
        Assert.True(outlook.Over.At > now.AddHours(4) && outlook.Over.At < now.AddHours(9));
        Assert.True(outlook.Hottest.HotSpot > TransformerOutlook.CyclicHotSpot);

        var calm = TransformerOutlook.Study(0, 45, now, [.. loadings.Select(_ => 70.0)]);
        Assert.Null(calm.Over);
        Assert.False(calm.Emergency);
    }

    [Fact]
    public void The_engine_warns_of_a_transformer_that_the_forecast_takes_too_warm()
    {
        var model = SampleGrid.Create();
        // Late afternoon: the evening peak is ahead.
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 15, 0, 0), warmUp: false);
        // A hot transformer: the evening peak of the sample network takes the oil past 105 °C a few hours later.
        engine.SetTransformerTemperatures(new Dictionary<int, double> { [0] = 104.5 });
        var outlook = Assert.Single(engine.Outlooks);
        Assert.Equal(25, outlook.Hours.Count);
        Assert.NotNull(outlook.Over);
        Assert.True(outlook.Over.At > new DateTime(2026, 12, 18, 15, 0, 0) && outlook.Over.At < new DateTime(2026, 12, 18, 21, 0, 0));
        Assert.Contains(engine.Snapshot.Alarms, a => a.Text.Contains("prelazi dozvoljenu temperaturu"));

        engine.SetTransformerTemperatures(new Dictionary<int, double> { [0] = 30 });
        Assert.Null(Assert.Single(engine.Outlooks).Over);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active && a.Text.Contains("prelazi dozvoljenu temperaturu"));
    }
}

public class PlanIslandTests
{
    [Fact]
    public void A_restoration_plan_that_leaves_customers_dark_proposes_the_island_of_a_battery()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 19, 0, 0), warmUp: false);
        var z25 = model.Buses.First(b => b.Id == "Z25").Index;
        engine.SetIslandSources([new IslandSource("BAT-Z25", z25, 6000, 8000, 90, Synchronizes: true)]);
        // Both ties of feeder Z2 are not available, so its end has no reserve. The bans are on their open ends, outside the part.
        foreach (var id in new[] { "I25/Z25", "Z24/Z14" })
            if (model.Switches.FirstOrDefault(s => s.Id == id) is { } sw) Assert.True(engine.SetTag(sw.Index, "radovi", "test").Ok);
        Assert.True(engine.InjectFault(model.Branches.First(b => b.Id == "Z22-Z23").Index, "test").Ok);
        engine.Advance(TimeSpan.FromMinutes(2));
        var plan = engine.Snapshot.Plans.Where(p => p.Kind is PlanKind.Restoration or PlanKind.ManualRestoration).OrderBy(p => p.Id).LastOrDefault();
        Assert.NotNull(plan);
        Assert.True(plan.CustomersOutAfter > 0);
        var island = plan.Island;
        Assert.NotNull(island);
        Assert.Equal("BAT-Z25", island.Battery);
        Assert.True(island.Customers > 0);
        Assert.True(island.Synchronizes);
        Assert.Contains(island.Return, s => s.Contains("bez prekida"));
    }

    [Fact]
    public void An_island_without_synchronizing_goes_back_with_a_short_interruption()
    {
        var model = SampleGrid.Create();
        var z25 = model.Buses.First(b => b.Id == "Z25").Index;
        var closed = model.NormalState();
        foreach (var s in model.Switches.Where(s => s.Id is "Z24/Z25" or "Z25/Z24")) closed[s.Index] = false;
        var topology = Topology.Trace(model, closed);
        var demand = new double[model.NodeCount];
        foreach (var b in model.Buses) demand[b.Index] = b.PeakKw * 0.5;
        var plain = IslandStudy.Study(model, closed, topology, demand, new double[model.NodeCount], [new("B", z25, 6000, 8000, 90)], new HashSet<int>()).Single();
        Assert.Contains(plain.Return, s => s.Text.Contains("kratko ostaje bez napona"));
        var synchronized = IslandStudy.Study(model, closed, topology, demand, new double[model.NodeCount], [new("B", z25, 6000, 8000, 90, true)], new HashSet<int>()).Single();
        Assert.Contains(synchronized.Return, s => s.Text.Contains("bez prekida"));
    }
}

/// <summary>A crew writes down where it found the fault, beside where the system had put it.</summary>
public sealed class FaultFindingTests : AppTest
{
    private static string Token(string page) => Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;

    [Fact]
    public async Task The_crew_sees_the_calculated_place_and_corrects_it()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var factory = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        var engine = host.Current;
        var dispatcher = new WorkOrders(guard, host, engine, app.Services.GetRequiredService<WorkFeed>(), factory);
        Assert.True((await dispatcher.SaveCrewAsync(0, "Ekipa 1", "", "", true)).Ok);
        var crew = (await dispatcher.CrewsAsync()).Single().Id;

        var model = engine.Model;
        var branch = model.Branches.First(b => b.Id == "Z16-Z17").Index;
        Assert.True(engine.InjectFault(branch, "test").Ok);
        var fault = Assert.Single(engine.Snapshot.Faults);
        var passage = engine.FaultPassage();
        engine.SetStationIndicators(model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Index, b => (passage.Contains(b.Index), DateTime.UtcNow)));
        engine.Advance(TimeSpan.FromMinutes(1));
        engine.SetStationIndicators(model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Index, b => (passage.Contains(b.Index), DateTime.UtcNow.AddSeconds(5))));
        var feeder = model.FeederOfHead(fault.TrippedBreaker);
        var pin = engine.PinpointFault(feeder, engine.SimulatedFaultCurrent(fault, FaultType.ThreePhase)!.Value, FaultType.ThreePhase, "struji kvara", fault.OccurredAt);
        Assert.NotNull(pin);

        var reports = app.Services.GetRequiredService<OutageReports>();
        IReadOnlyList<OutageRow> outages = [];
        for (var i = 0; i < 100 && outages.Count == 0; i++)
        {
            await Task.Delay(100);
            outages = await reports.RunningAsync(engine.Scope);
        }
        var created = await dispatcher.CreateAsync(new() { Title = "Popravka", Element = "Z16-Z17", OutageId = outages[0].Id });
        Assert.True(created.Ok, created.Message);
        Assert.True((await dispatcher.AssignAsync(created.Id, crew)).Ok);

        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "pera", Roles.Crew, password: password);
        await using (var db = factory.CreateDbContext())
            await db.Users.Where(u => u.UserName == "pera").ExecuteUpdateAsync(u => u.SetProperty(x => x.CrewId, crew));
        var phone = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(phone, "pera", password)).StatusCode);

        var page = await phone.GetStringAsync($"/teren/nalozi/{created.Id}");
        Assert.Contains($"{pin.AlongKm * 1000:N0} m od stanice Z16", page);
        Assert.Contains("fault-pin", page);

        async Task<(bool Ok, string Text)> SendAsync(string metres)
        {
            var now = await phone.GetStringAsync($"/teren/nalozi/{created.Id}");
            var form = new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Token(now), ["radnja"] = "mesto-kvara", ["broj"] = metres,
                ["verzija"] = Regex.Match(now, "name=\"verzija\" value=\"([0-9]+)\"").Groups[1].Value,
            };
            var response = await phone.PostAsync($"/teren/nalozi/{created.Id}/radnja", new FormUrlEncodedContent(form));
            var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            return (response.IsSuccessStatusCode, answer.GetProperty("poruka").GetString()!);
        }

        Assert.False((await SendAsync("99999")).Ok);
        var found = Math.Round(pin.AlongKm * 1000 - 40);
        Assert.True((await SendAsync(found.ToString(System.Globalization.CultureInfo.InvariantCulture))).Ok);
        var row = await factory.CreateDbContext().FaultFindings.SingleAsync();
        Assert.Equal(("Z16-Z17", "Z16", created.Id), (row.Section, row.FromBus, row.OrderId));
        Assert.Equal(pin.AlongKm, row.ComputedKm!.Value, 6);
        Assert.Equal(found - pin.AlongKm * 1000, row.ErrorKm!.Value * 1000, 3);
        Assert.Contains((await dispatcher.FindAsync(created.Id))!.Log, l => l.Text.Contains("razlika -40 m"));
        Assert.Equal(1, (await FaultFindings.AccuracyAsync(factory, engine.Scope)).Count);
    }
}
