using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Meter readings, free capacity, reports from the public page, capacitors and line regulators, history of measurements.</summary>
public sealed class GridFeatureTests : AppTest
{
    private static BusLoads Heavy(GridModel model, double factor) => new(
        [.. model.Buses.Select(b => b.PeakKw * factor)], [.. model.Buses.Select(b => b.PeakKw * factor * Math.Tan(Math.Acos(b.PowerFactor)))]);

    [Fact]
    public void A_capacitor_raises_the_voltage_and_a_line_regulator_holds_its_target()
    {
        var plain = SampleGrid.Create();
        var topology = Topology.Trace(plain, plain.NormalState());
        var (end, next) = (plain.BusById("Z17").Index, plain.BusById("Z15").Index);
        var loads = Heavy(plain, 1.2);
        var taps = new int[plain.Substations.Count];
        var before = PowerFlow.Solve(plain, topology, loads, taps);

        var withBank = plain.WithVoltageControl([new Capacitor(0, "K1", end, 1000)], []);
        var on = PowerFlow.Solve(withBank, topology, loads, taps);
        Assert.True(on.VoltagePu[end] > before.VoltagePu[end] + 0.001);
        Assert.Equal(1000 * Math.Pow(on.VoltagePu[end], 2), on.CapacitorKvar[0], 3);
        var off = PowerFlow.Solve(withBank, topology, loads with { CapacitorsOff = [true] }, taps);
        Assert.Equal(before.VoltagePu[end], off.VoltagePu[end], 9);
        Assert.Equal(0, off.CapacitorKvar[0]);

        var section = plain.Branches.Single(b => b.Id == "Z13-Z14");
        var regulated = plain.WithVoltageControl([], [new LineRegulator(0, "R1", section.Index, 1.02)]);
        var flow = PowerFlow.Solve(regulated, topology, loads, taps);
        Assert.True(flow.Converged);
        var after = plain.BusById("Z14").Index;
        Assert.InRange(flow.VoltagePu[after], 1.02 - VoltageRegulator.DeadbandPu - 1e-6, 1.02 + VoltageRegulator.DeadbandPu + 1e-6);
        Assert.NotEqual(0, flow.RegulatorTaps[0]);
        Assert.True(flow.VoltagePu[next] > before.VoltagePu[next]);
        // What flows into the section carries the power of everything after the regulator.
        Assert.Equal(before.SubstationKw[0], flow.SubstationKw[0], 0);
    }

    [Fact]
    public void The_advice_switches_on_a_bank_where_the_regulator_alone_is_not_enough()
    {
        var plain = SampleGrid.Create();
        var topology = Topology.Trace(plain, plain.NormalState());
        var end = plain.BusById("Z17").Index;
        var model = plain.WithVoltageControl([new Capacitor(0, "K1", end, 3000, Switched: true)], []);
        var substation = topology.NodeSubstation[end];
        var taps = new int[model.Substations.Count];
        var pv = new double[model.Buses.Count];
        // Low voltage on the 35 kV side: the regulator runs out of positions, and the bank has to help.
        SubstationVoltage? found = null;
        var seen = "";
        foreach (var factor in new[] { 1.0, 1.2, 1.4, 1.6, 1.8, 2.0 })
        {
            var loads = Heavy(model, factor) with { CapacitorsOff = [true], SupplyPu = [.. model.Substations.Select(_ => 0.86)] };
            var study = VoltageStudy.Create(model, topology, loads, taps, new bool[model.Substations.Count], null, pv).Single(s => s.Substation == substation);
            seen += $"{factor}: {study.Now.Min:0.000}/{study.Now.Converged} -> {study.Advised.Min:0.000} tap {study.AdvisedTap} banks {study.Capacitors.Count}; ";
            if (study is { Now.Converged: true, Advised.Converged: true } && study.Capacitors.Count > 0) { found = study; break; }
        }
        Assert.True(found is not null, seen);
        var step = Assert.Single(found.Capacitors);
        Assert.True(step.On);
        Assert.Contains("uključiti kondenzatorsku bateriju K1", found.Advice);
        Assert.True(found.Changes);
    }

    [Fact]
    public void The_dispatcher_switches_a_bank_and_the_state_keeps_it()
    {
        var plain = SampleGrid.Create();
        var end = plain.BusById("Z17").Index;
        var model = plain.WithVoltageControl([new Capacitor(0, "K1", end, 600, Switched: true), new Capacitor(1, "K2", end, 300)], []);
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 18, 0, 0), warmUp: false);
        Assert.True(engine.Snapshot.Flow.CapacitorKvar[0] > 500);
        Assert.False(engine.SwitchCapacitor(1, false, "ana").Ok); // fixed
        Assert.True(engine.SwitchCapacitor(0, false, "ana").Ok);
        Assert.False(engine.SwitchCapacitor(0, false, "ana").Ok);
        Assert.True(engine.Snapshot.CapacitorsOff[0]);
        Assert.Equal(0, engine.Snapshot.Flow.CapacitorKvar[0]);
        Assert.True(engine.Snapshot.Flow.CapacitorKvar[1] > 250);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("K1") && e.Text.Contains("isključena"));

        var batch = engine.PrepareSave();
        Assert.Equal(["K1"], batch.State.CapacitorsOff);
        var again = GridEngine.Restore(model, batch.State, [], []);
        Assert.True(again.Snapshot.CapacitorsOff[0]);
        Assert.Equal(0, again.Snapshot.Flow.CapacitorKvar[0]);
    }

    [Fact]
    public void Banks_and_regulators_come_through_Excel_and_wrong_rows_are_named()
    {
        var plain = SampleGrid.Create();
        var model = plain.WithVoltageControl([new Capacitor(0, "K1", plain.BusById("Z17").Index, 600, Switched: true)],
            [new LineRegulator(0, "R1", plain.Branches.Single(b => b.Id == "Z13-Z14").Index, 1.02, 10, 16)]);
        var excel = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(model)), "");
        Assert.Empty(excel.Errors);
        Assert.Equal(model.Capacitors, excel.Model!.Capacitors);
        var regulator = Assert.Single(excel.Model.Regulators);
        Assert.Equal(("R1", "Z13-Z14", 16), (regulator.Id, excel.Model.Branches[regulator.Branch].Id, regulator.Steps));
        Assert.Equal(1.02, regulator.TargetPu, 9);

        using var book = new XLWorkbook(new MemoryStream(ExcelNetwork.Export(model)));
        book.Worksheet(NetworkBuilder.RegulatorSheet).Cell(2, 2).Value = "nema-je";
        book.Worksheet(NetworkBuilder.CapacitorSheet).Cell(2, 3).Value = 0;
        using var changed = new MemoryStream();
        book.SaveAs(changed);
        changed.Position = 0;
        var wrong = ExcelNetwork.Import(changed, "");
        Assert.Contains(wrong.Errors, e => e.Place == $"{NetworkBuilder.RegulatorSheet}, red 2" && e.Text.Contains("„nema-je“ ne postoji"));
        Assert.Contains(wrong.Errors, e => e.Place == $"{NetworkBuilder.CapacitorSheet}, red 2" && e.Text.Contains("nije moguća"));
    }

    [Fact]
    public void Energy_between_two_registers_is_spread_over_the_hours()
    {
        var parts = MeterReadings.Spread(new DateTime(2026, 12, 1, 10, 30, 0), new DateTime(2026, 12, 1, 12, 30, 0), 8).ToList();
        Assert.Equal([new DateTime(2026, 12, 1, 10, 0, 0), new DateTime(2026, 12, 1, 11, 0, 0), new DateTime(2026, 12, 1, 12, 0, 0)], parts.Select(p => p.Hour));
        Assert.Equal([2, 4, 2], parts.Select(p => Math.Round(p.Kwh, 9)));
    }

    [Fact]
    public async Task Meter_reads_arrive_through_the_interface_and_become_energy_of_the_station()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        await using (var db = await database.CreateDbContextAsync())
        {
            db.MeteringPoints.AddRange(new MeteringPointRow { Number = "M1", Station = "Z16" }, new MeteringPointRow { Number = "M2", Station = "Z16" },
                new MeteringPointRow { Number = "M3", Station = "Z17" });
            await db.SaveChangesAsync();
        }
        var admin = await WebTests.SignInAsync(app, "admin", Roles.Administrator);
        var desk = new IntegrationDesk(admin, host, app.Services.GetRequiredService<WorkFeed>(), database, TimeProvider.System);
        var key = (await desk.AddAsync("Brojila", SystemKind.Meters, 60)).Key!;
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, key);
        async Task<System.Text.Json.JsonElement> SendAsync(params OcitavanjeBrojila[] reads)
        {
            var response = await client.PostAsJsonAsync($"{ExternalApi.Prefix}/brojila/ocitavanja", reads);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        }
        var start = DateTime.Now.Date.AddHours(DateTime.Now.Hour - 5);
        DateTimeOffset At(double hours) => new(start.AddHours(hours));

        var first = await SendAsync(new("M1", At(0), 100), new("M2", At(0), 50), new("M3", At(0), 10), new("NEPOZNATO", At(0), 1));
        Assert.Equal((3, 3, 1), (first.GetProperty("primljeno").GetInt32(), first.GetProperty("prvoStanje").GetInt32(), first.GetProperty("nepoznataMernaMesta").GetInt32()));
        var second = await SendAsync(new("M1", At(2), 110), new("M2", At(2), 56), new("M3", At(2), 5));
        Assert.Equal(1, second.GetProperty("sumnjivo").GetInt32()); // the register went back
        var again = await SendAsync(new("M1", At(2), 110), new("M2", At(1), 53));
        Assert.Equal(2, again.GetProperty("ponovljeno").GetInt32());
        var bad = await client.PostAsJsonAsync($"{ExternalApi.Prefix}/brojila/ocitavanja", new[] { new OcitavanjeBrojila("M1", At(3), -1) });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        await using (var db = await database.CreateDbContextAsync())
        {
            var rows = await db.StationEnergy.Where(e => !e.Probe).OrderBy(e => e.Hour).ToListAsync();
            Assert.Equal(["Z16", "Z16"], rows.Select(r => r.Station));
            Assert.Equal([8, 8], rows.Select(r => Math.Round(r.Kwh, 9)));
            Assert.Equal(5, (await db.MeterRegisters.SingleAsync(r => r.Number == "M3")).Kwh); // the new start
        }
        var view = await MeterReadings.ViewAsync(await database.CreateDbContextAsync(), host.Current, 1);
        var z16 = view.Stations.Single(s => s.Station.Id == "Z16");
        Assert.Equal((2, 1.0, 16.0), (z16.Points, z16.Reading, Math.Round(z16.Kwh, 6)));
        Assert.False(view.Probe);
    }

    [Fact]
    public async Task Probe_reads_show_where_the_model_is_wrong_and_the_losses_of_a_feeder()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        var desk = new MeterEnergyDesk(guard, app.Services.GetRequiredService<GridHost>(), engine, database);
        Assert.False((await new MeterEnergyDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), app.Services.GetRequiredService<GridHost>(), engine, database).ProbeAsync()).Ok);
        Assert.True((await desk.ProbeAsync()).Ok);

        // A day of the trend in which feeder Z1 took 1 MW all the time.
        var to = MeterReadings.HourOf(engine.Snapshot.Time);
        var feeder = engine.Model.Feeders.Single(f => f.Id == "Z1");
        await using (var db = await database.CreateDbContextAsync())
        {
            await db.History.ExecuteDeleteAsync();
            for (var t = to.AddDays(-7); t < to; t = t.AddMinutes(5))
            {
                var kw = new double[engine.Model.Feeders.Count];
                kw[feeder.Index] = 1000;
                db.History.Add(new HistoryRow { ModelFingerprint = MeterReadings.HistoryKey(engine), Time = t, DemandKw = 1000, SupplyKw = 1000, LossesKw = 20, FeederKw = kw });
            }
            await db.SaveChangesAsync();
        }
        var view = (await desk.ViewAsync(7))!;
        Assert.True(view.Probe);
        Assert.Equal(engine.Model.Buses.Count(b => !b.IsSource), view.Stations.Count);
        var advised = view.Stations.Where(s => s.AdvisedPeakKw is not null).ToList();
        Assert.NotEmpty(advised);
        Assert.All(advised, s => Assert.Equal(s.Station.PeakKw * s.Kwh / s.ExpectedKwh, s.AdvisedPeakKw!.Value, 6));
        Assert.Equal(2, view.TechnicalPercent!.Value, 6);
        var z1 = view.Feeders.Single(f => f.Feeder.Id == "Z1");
        Assert.True(z1.Complete);
        Assert.Equal(7 * 24 * 1000, z1.HeadKwh, 3);
        Assert.Equal((z1.HeadKwh - z1.MeterKwh) / z1.HeadKwh * 100, z1.LossPercent!.Value, 6);

        Assert.True((await desk.ClearProbeAsync()).Ok);
        Assert.Empty((await desk.ViewAsync(7))!.Stations);
    }

    [Fact]
    public async Task History_compares_a_day_with_the_day_before_for_the_network_a_feeder_and_a_substation()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var day = engine.Snapshot.Time.Date.AddDays(-10);
        var model = engine.Model;
        var z1 = model.Feeders.Single(f => f.Id == "Z1");
        await using (var db = await database.CreateDbContextAsync())
        {
            foreach (var (date, kw) in new[] { (day, 1000.0), (day.AddDays(-1), 500.0) })
                for (var t = date; t < date.AddDays(1); t = t.AddMinutes(5))
                {
                    var feeders = new double[model.Feeders.Count];
                    feeders[z1.Index] = kw * 2;
                    db.History.Add(new HistoryRow { ModelFingerprint = MeterReadings.HistoryKey(engine), Time = t, DemandKw = kw, SupplyKw = kw, MinVoltagePu = 0.97, MaxVoltagePu = 1.03, FeederKw = feeders });
                }
            await db.SaveChangesAsync();
        }
        var history = new MeasurementHistory(await WebTests.SignInAsync(app, "gost", Roles.Viewer), engine, database);

        var view = (await history.ViewAsync(new("", HistoryMeasure.Demand, day, 1, 1)))!;
        Assert.Equal(288, view.Times.Count);
        Assert.Equal((1.0, 0.5), (view.Now.Average!.Value, view.Before!.Average!.Value));
        Assert.Equal(24, view.Mwh(view.Now)!.Value, 6);

        var feeder = (await history.ViewAsync(new("f:Z1", HistoryMeasure.Power, day, 7, 0)))!;
        Assert.Equal(7 * 24, feeder.Times.Count);
        Assert.Equal(2.0, feeder.Now.Max!.Value, 6);
        Assert.Null(feeder.Before);

        var west = model.Substations.Single(s => model.Switches[z1.HeadSwitch].Bus == s.Bus);
        var substation = (await history.ViewAsync(new($"s:{west.Name}", HistoryMeasure.Power, day, 1, 0)))!;
        Assert.Equal(2.0, substation.Now.Average!.Value, 6);
        Assert.Null(await history.ViewAsync(new("f:nema", HistoryMeasure.Power, day, 1, 0)));
        var voltage = (await history.ViewAsync(new("", HistoryMeasure.MinVoltage, day, 1, 0)))!;
        Assert.Equal(model.IsSingleVoltage ? 0.97 * model.NominalKv : 97, voltage.Now.Average!.Value, 6);
    }

    [Fact]
    public async Task Free_capacity_is_found_for_every_station_and_only_operators_start_it()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var stations = engine.Model.Buses.Where(b => b.Id is "Z11" or "Z17").ToList();
        var result = HostingCapacity.Calculate(engine, stations);
        Assert.Equal(2, result.Stations.Count);
        Assert.All(result.Stations, s =>
        {
            Assert.True(s.PvKw > 0, s.PvReason);
            Assert.True(s.LoadKw > 0, s.LoadReason);
        });
        // At the end of a feeder there is less room than at its beginning.
        Assert.True(result.Of(engine.Model.BusById("Z17").Index)!.LoadKw <= result.Of(engine.Model.BusById("Z11").Index)!.LoadKw);
        Assert.Equal(0, HostingCapacity.Step(null));
        Assert.Equal(3, HostingCapacity.Step(5000));

        var capacity = app.Services.GetRequiredService<HostingCapacity>();
        var viewer = new CapacityDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), engine, capacity);
        Assert.False((await viewer.StartAsync()).Ok);
        var dispatcher = new CapacityDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), engine, capacity);
        Assert.True((await dispatcher.StartAsync()).Ok);
        for (var i = 0; i < 600 && (await dispatcher.ViewAsync()).Progress is not null; i++) await Task.Delay(100);
        var (done, old, progress) = await dispatcher.ViewAsync();
        Assert.Null(progress);
        Assert.False(old);
        Assert.Equal(engine.Model.Buses.Count(b => !b.IsSource), done!.Stations.Count);
    }

    [Fact]
    public async Task A_customer_reports_from_the_public_page_once_and_only_for_a_known_metering_point()
    {
        var app = Start();
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        await using (var db = await database.CreateDbContextAsync())
        {
            db.MeteringPoints.Add(new MeteringPointRow { Number = "MM-100", Station = "Z16" });
            await db.SaveChangesAsync();
        }
        var client = app.CreateClient();
        async Task<string> PostAsync(string point, string website = "")
        {
            var page = await client.GetStringAsync("/javno");
            var form = new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value,
                ["_handler"] = "prijava", ["Input.MeteringPoint"] = point, ["Input.Kind"] = nameof(CallKind.NoSupply), ["Input.Phone"] = "064 123 4567",
                ["Input.Website"] = website,
            };
            var response = await client.PostAsync("/javno", new FormUrlEncodedContent(form));
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }
        var empty = WebUtility.HtmlDecode(await client.GetStringAsync("/javno"));
        Assert.Contains("Prijavite kvar", empty);
        Assert.Contains("name=\"Input.MeteringPoint\"", empty);

        Assert.Contains("Taj broj mernog mesta nije poznat", await PostAsync("NEMA-GA"));
        Assert.Contains("Mreža do vaše trafostanice radi", await PostAsync("MM-100"));
        Assert.Contains("Vašu prijavu već imamo", await PostAsync("MM-100"));
        Assert.Contains("Prijava je primljena", await PostAsync("MM-100", website: "http://reklama"));
        await using (var db = await database.CreateDbContextAsync())
        {
            var call = Assert.Single(await db.Calls.ToListAsync());
            Assert.Equal((PublicReports.Source, "MM-100", "Z16", CallKind.NoSupply), (call.ReceivedBy, call.MeteringPoint, call.Station, call.Kind));
            Assert.StartsWith("Sa javne strane.", call.Note);
        }

        var limits = new PublicReportLimits(TimeProvider.System);
        var someone = IPAddress.Parse("10.0.0.1");
        for (var i = 0; i < PublicReportLimits.PerAddress; i++) Assert.True(limits.TryTake(someone));
        Assert.False(limits.TryTake(someone));
        Assert.True(limits.TryTake(IPAddress.Parse("10.0.0.2")));
    }
}
