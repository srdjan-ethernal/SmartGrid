using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Integrations;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Solar in the growth plan, managing congestion and the risk of faults, without the application.</summary>
public sealed class GridOutlookTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);
    private static readonly DateTime June = new(2026, 6, 14);

    /// <summary>One 9 MW plant at the end of a 2 km cable that carries less.</summary>
    private static GridModel OnePlant()
    {
        var roofs = new GridBuilder(10).Source("S", "S", 0, 0, 40, 5).Station("A", "A", 1, 0, 100, 10, LoadProfile.Residential, 9000)
            .Feeder("F", "S", "A", 2, SampleGrid.Al150).Build();
        var plant = roofs.WithPlants([new(0, "SE", "SE", 1, 9000, 9000)]);
        return new GridModel
        {
            NominalKv = 10, Buses = [plant.Buses[0], plant.Buses[1] with { PvKwp = 0 }], Branches = plant.Branches, Switches = plant.Switches,
            Substations = plant.Substations, Feeders = plant.Feeders, Plants = plant.Plants,
        };
    }

    private static void Until(GridEngine engine, int hour)
    {
        while (engine.Snapshot.Time < June.AddHours(hour)) engine.Advance(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void The_growth_plan_checks_a_summer_noon_with_many_roofs()
    {
        var engine = new GridEngine(SampleGrid.CreateWithPlants(), Evening, warmUp: false);
        var result = engine.StudyGrowth(new(Years: 10, SolarPer100: 4, SolarKwp: 8), []);
        var summer = result.Limits.Where(l => l.Summer).ToList();
        Assert.NotEmpty(summer);
        Assert.All(summer, l =>
        {
            Assert.True(GrowthStudy.Over(l.Kind, l.ValueThen), $"{l.Kind} {l.Element} {l.ValueThen}");
            Assert.Equal(GrowthStudy.Proposal(l.Kind, true), l.Proposal);
        });
        // At noon the network sends power back to the supply.
        Assert.Contains(result.Years, y => y.NoonKw < 0);
        Assert.True(result.Years[^1].SolarKwp > result.Years[0].SolarKwp);

        // Without plants and with few roofs, summer is no problem.
        var calm = new GridEngine(SampleGrid.Create(), Evening, warmUp: false).StudyGrowth(new(Years: 10), []);
        Assert.DoesNotContain(calm.Limits, l => l.Summer);
    }

    [Fact]
    public void In_auto_mode_the_system_limits_a_plant_while_the_cable_is_overloaded_and_lets_it_go_after()
    {
        var engine = new GridEngine(OnePlant(), June, warmUp: false);
        Until(engine, 6);
        Assert.Null(engine.Snapshot.Plants[0].Limit);
        Assert.True(engine.SetCongestion(CongestionMode.Auto, "ana").Ok);
        Until(engine, 12);
        var limit = engine.Snapshot.Plants[0].Limit;
        Assert.NotNull(limit);
        Assert.Equal(GridEngine.CongestionPlan, limit.Plan);
        Assert.InRange(limit.Percent, 1, 99);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("Zagušenje u"));
        Assert.Contains(engine.StudyCongestion(), a => a.Plants.Any(p => p.Plant == "SE" && p.Percent < 100));

        // The mode survives a restart.
        var batch = engine.PrepareSave();
        Assert.Equal(CongestionMode.Auto, batch.State.Congestion);
        Assert.Equal(CongestionMode.Auto, GridEngine.Restore(engine.Model, batch.State, [], []).Congestion);

        Until(engine, 20);
        Assert.Null(engine.Snapshot.Plants[0].Limit);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("Zagušenje je prošlo"));
    }

    [Fact]
    public void In_propose_mode_the_system_only_asks_and_a_limit_given_on_request_stays_the_systems()
    {
        var engine = new GridEngine(OnePlant(), June, warmUp: false);
        Assert.True(engine.SetCongestion(CongestionMode.Propose, "ana").Ok);
        Until(engine, 12);
        var plant = engine.Snapshot.Plants[0];
        Assert.Null(plant.Limit);
        var request = Assert.IsType<PlantRequest>(plant.Request);
        Assert.Equal(GridEngine.CongestionPlan, request.Plan);
        Assert.True(request.Percent < 100);

        Assert.True(engine.LimitPlant(0, request.Percent, false, "po zahtevu", "ana").Ok);
        Assert.Equal(GridEngine.CongestionPlan, engine.Snapshot.Plants[0].Limit!.Plan);

        // Turned off, the system lifts what it asked for.
        Assert.True(engine.SetCongestion(CongestionMode.Off, "ana").Ok);
        Assert.Null(engine.Snapshot.Plants[0].Limit);
        Assert.Equal(CongestionMode.Off, engine.Congestion);
    }

    [Fact]
    public void A_storm_raises_the_risk_of_overhead_lines_most()
    {
        var model = SampleGrid.Create();
        var topology = Topology.Trace(model, model.NormalState());
        string FeederOf(Branch b) => topology.NodeFeeder[model.BranchNode(b.Index)] is >= 0 and var f ? model.Feeders[f].Id : "";
        var facts = model.Branches.Where(b => !b.Coupler).ToDictionary(b => b.Id,
            b => new SectionFacts(FeederOf(b) == "Z1", b.Id == model.Branches[1].Id ? 20 : null, null));
        var options = new RiskOptions(OverheadFaultsPerKm: 20);
        var from = FaultRisks.Start(Evening);

        var calm = FaultRiskStudy.Run(model, facts, [], options, from, FaultRisks.Horizon);
        Assert.False(calm.Forecast);
        Assert.False(calm.Storm);
        Assert.Equal(calm.Usual, calm.ExpectedFaults, 9);
        Assert.Equal(8, calm.Windows.Count);
        // Equipment in poor condition counts even in calm weather.
        Assert.Equal(model.Branches[1].Id, calm.Sections[0].Section);
        Assert.Contains("lošem stanju", calm.Sections[0].Why);
        Assert.All(calm.Sections, s => Assert.Equal(1, s.Factor, 9));

        var storm = FaultRiskStudy.Run(model, facts, FaultRisks.Probe(Evening), options, from, FaultRisks.Horizon);
        Assert.True(storm.Forecast);
        Assert.True(storm.ExpectedFaults > calm.ExpectedFaults * 3);
        Assert.Equal("Z1", storm.Feeders[0].Feeder);
        Assert.True(storm.Storm, $"{storm.ExpectedFaults}");
        Assert.True(storm.MostCrews >= 2);
        Assert.All(storm.Feeders, f => Assert.InRange(f.Probability, 0, 1));
        // The worst hours are in the middle of the storm.
        Assert.Equal(storm.Windows.Max(w => w.ExpectedFaults), storm.Windows[3].ExpectedFaults, 9);
        Assert.True(storm.Windows[0].ExpectedFaults < storm.Windows[3].ExpectedFaults);
    }

    [Theory]
    [InlineData("Al/Č 50/8", true)]
    [InlineData("SKS X00/0-A 3x70", true)]
    [InlineData("XHE 49-A 3x150", false)]
    [InlineData("NA2XS(F)2Y 1x150", false)]
    public void Overhead_lines_are_known_by_the_conductor(string cable, bool overhead) => Assert.Equal(overhead, FaultRisks.LooksOverhead(cable));

    [Fact]
    public void A_forecast_out_of_range_is_refused()
    {
        var from = FaultRisks.Start(Evening);
        Assert.Null(FaultRisks.Check(new(from, from.AddHours(6), 80, 2)));
        Assert.NotNull(FaultRisks.Check(new(from, from.AddHours(6), 300, 2)));
        Assert.NotNull(FaultRisks.Check(new(from, from, 10, 2)));
        Assert.NotNull(FaultRisks.Check(new(from, from.AddHours(6), 10, 2, IceMm: -1)));
    }
}

/// <summary>The forecast of the weather, the risk page and the losses by month, in the application.</summary>
public sealed class GridOutlookAppTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    [Fact]
    public async Task A_forecast_service_sends_the_weather_and_the_risk_follows_it()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var database = Get<IDbContextFactory<DmsDb>>(app);
        RiskDesk Desk(AccessGuard guard) => new(guard, Get<GridHost>(app), engine, database, Get<OutageReports>(app), Get<AssetReports>(app));
        var dispatcher = Desk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher));
        var viewer = Desk(await WebTests.SignInAsync(app, "gost", Roles.Viewer));

        var calm = (await viewer.ViewAsync(new()))!;
        Assert.False(calm.Result.Forecast);
        Assert.False((await viewer.ProbeAsync()).Ok);

        Assert.True((await dispatcher.ProbeAsync()).Ok);
        var probe = (await viewer.ViewAsync(new()))!;
        Assert.True(probe.Probe);
        Assert.True(probe.Result.Forecast);
        Assert.Equal(8, probe.Weather.Count);
        Assert.True(probe.Result.ExpectedFaults > calm.Result.ExpectedFaults);

        // A real forecast comes first.
        var integration = new IntegrationDesk(await WebTests.SignInAsync(app, "admin", Roles.Administrator), Get<GridHost>(app), Get<WorkFeed>(app), database, TimeProvider.System);
        var key = await integration.AddAsync("Prognoza", SystemKind.Weather, SystemKind.Weather.DefaultStaleMinutes());
        Assert.True(key.Ok, key.Message);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Add(ExternalApi.KeyHeader, key.Key);
        var from = FaultRisks.Start(engine.Snapshot.Time);
        DateTimeOffset At(DateTime t) => new(t, TimeZoneInfo.Local.GetUtcOffset(t));
        var sent = await client.PostAsJsonAsync($"{ExternalApi.Prefix}/vreme/prognoza", new[]
        {
            new PrognozaVremena(At(from), At(from.AddHours(6)), 40, 5, null, null, false),
            new PrognozaVremena(At(from.AddHours(6)), At(from.AddHours(12)), 75, 3, null, null, true),
        });
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        var wrong = await client.PostAsJsonAsync($"{ExternalApi.Prefix}/vreme/prognoza", new[] { new PrognozaVremena(At(from), At(from.AddHours(6)), 400, 5, null, null, null) });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);

        var real = (await viewer.ViewAsync(new()))!;
        Assert.False(real.Probe);
        Assert.Equal(2, real.Weather.Count);
        Assert.Equal("Prognoza", real.WeatherFrom);
        Assert.Equal(75, real.Weather[1].GustKmh);
        Assert.True(real.Result.Windows[1].ExpectedFaults > real.Result.Windows[0].ExpectedFaults);

        // A person can correct it.
        Assert.False((await viewer.SaveAsync([new(from, from.AddHours(6), 10, 5)])).Ok);
        Assert.False((await dispatcher.SaveAsync([new(from, from.AddHours(6), 500, 5)])).Ok);
        Assert.True((await dispatcher.SaveAsync([new(from, from.AddHours(6), 10, 5)])).Ok);
        Assert.Equal(10, (await viewer.ViewAsync(new()))!.Weather[0].GustKmh);
        Assert.True((await dispatcher.ClearProbeAsync()).Ok);
    }

    [Fact]
    public async Task A_month_shows_what_came_in_what_was_metered_and_what_was_lost()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var database = Get<IDbContextFactory<DmsDb>>(app);
        var model = engine.Model;
        var topology = Topology.Trace(model, model.NormalState());
        var z1 = model.Feeders.Single(f => f.Id == "Z1");
        var station = model.Buses.First(b => !b.IsSource && topology.NodeFeeder[b.Index] == z1.Index).Id;
        var month = new DateTime(engine.Snapshot.Time.Year, engine.Snapshot.Time.Month, 1).AddMonths(-1);
        var days = DateTime.DaysInMonth(month.Year, month.Month);

        // Feeder Z1 took 1 MW all month and lost 2% of it; in the second half the losses of feeders were not kept yet.
        await using (var db = await database.CreateDbContextAsync())
        {
            await db.History.ExecuteDeleteAsync();
            var key = MeterReadings.HistoryKey(engine);
            for (var t = month; t < month.AddMonths(1); t = t.AddMinutes(5))
            {
                var kw = new double[model.Feeders.Count];
                kw[z1.Index] = 1000;
                var losses = new double[model.Feeders.Count];
                losses[z1.Index] = 20;
                db.History.Add(new HistoryRow
                {
                    ModelFingerprint = key, Time = t, DemandKw = 980, SupplyKw = 1000, LossesKw = 20, FeederKw = kw, FeederLossesKw = t.Day <= 15 ? losses : [],
                });
            }
            db.MeteringPoints.Add(new MeteringPointRow { Number = "M1", Station = station });
            for (var t = month; t < month.AddMonths(1); t = t.AddHours(1)) db.StationEnergy.Add(new StationEnergyRow { Station = station, Hour = t, Kwh = 900 });
            await db.SaveChangesAsync();
        }

        await using (var db = await database.CreateDbContextAsync())
        {
            Assert.Equal(Math.Min(EnergyBalance.DaysAtOnce, (DateOnly.FromDateTime(engine.Snapshot.Time).DayNumber - DateOnly.FromDateTime(month).DayNumber)),
                await EnergyBalance.CloseDaysAsync(db, engine));
            Assert.Equal(0, await EnergyBalance.CloseDaysAsync(db, engine));
        }

        var view = (await new EnergyBalanceDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), Get<GridHost>(app), engine, database).ViewAsync(month, 4))!;
        var n = view.Network;
        Assert.Equal(12, view.Months.Count);
        Assert.Equal(month, view.Months[^1].Month);
        Assert.Equal(1, n.Coverage, 3);
        Assert.True(n.Complete);
        Assert.False(view.Probe);
        Assert.Equal(days * 24 * 1000, n.InKwh, 0);
        Assert.Equal(days * 24 * 900, n.MeteredKwh, 0);
        Assert.Equal(10, n.Percent(n.LossKwh), 3);
        Assert.Equal(2, n.Percent(n.TechnicalKwh), 3);
        Assert.Equal(4, n.Percent(n.OtherTechnicalKwh), 3);
        Assert.Equal(4, n.Percent(n.NonTechnicalKwh), 3);
        var feeder = Assert.Single(view.Feeders);
        Assert.Equal(("Z1", true), (feeder.Name, feeder.Complete));
        Assert.Equal(2, feeder.Percent(feeder.TechnicalKwh), 3);
        Assert.Equal(n.MeteredKwh, feeder.MeteredKwh, 3);
        Assert.Equal(0, view.Months[0].Line.InKwh);

        Assert.NotEmpty(EnergyBalance.Excel(view, "Proba"));
        Assert.NotEmpty(EnergyBalance.Word(view, "Proba"));
    }

    [Fact]
    public async Task The_new_pages_open()
    {
        var app = Start();
        var password = WebTests.NewPassword();
        await WebTests.SignInAsync(app, "citalac", Roles.Viewer, password: password);
        var client = app.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Redirect, (await WebTests.PostLoginAsync(client, "citalac", password)).StatusCode);
        Assert.Contains("Upravljanje zagušenjem", WebUtility.HtmlDecode(await client.GetStringAsync("/zagusenje")));
        Assert.Contains("Rizik od kvara u naredna 2 dana", WebUtility.HtmlDecode(await client.GetStringAsync("/rizik")));
        Assert.Contains("Gubici po mesecima", WebUtility.HtmlDecode(await client.GetStringAsync("/gubici")));
        Assert.Contains("kWp po solaru na krovu", WebUtility.HtmlDecode(await client.GetStringAsync("/razvoj")));
        var month = await client.GetAsync("/gubici/mesecno.xlsx?mesec=2026-11&ostalo=4");
        Assert.Equal(HttpStatusCode.OK, month.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/gubici/mesecno.docx?mesec=nesto")).StatusCode);
    }
}
