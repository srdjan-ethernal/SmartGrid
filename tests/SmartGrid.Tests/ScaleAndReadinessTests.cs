using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>N-1 around the fault, the overview of a large map, solar under clouds and readiness before a storm, without the application.</summary>
public sealed class ScaleTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 18, 0, 0);

    private static PlanConditions Conditions(GridEngine engine)
    {
        var method = typeof(GridEngine).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(m => m.Name == "Conditions" && m.GetParameters() is [{ ParameterType: var t }] && t == typeof(TimeSpan?));
        return (PlanConditions)method.Invoke(engine, [null])!;
    }

    [Fact]
    public void N1_around_the_fault_finds_the_same_as_on_the_whole_network()
    {
        var model = NetworkBuilder.Build(LargeGrid.File(substations: 12), []).Model!;
        var engine = new GridEngine(model, Evening, warmUp: false);
        var conditions = Conditions(engine);
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        var areas = new NetworkAreas(model, normal);
        var sections = ContingencyStudy.Sections(model, normal).Where((_, i) => i % 7 == 0).ToList();
        Assert.True(sections.Count > 50);
        foreach (var s in sections)
        {
            var whole = ContingencyStudy.One(model, closed, normal, conditions, Evening, s.Feeder, s.Nodes);
            var near = ContingencyStudy.One(model, closed, normal, conditions, Evening, s.Feeder, s.Nodes, areas);
            Assert.Equal(whole is null, near is null);
            if (whole is null) continue;
            Assert.Equal(whole with { Stations = [] }, near! with { Stations = [] });
            Assert.Equal(whole.Stations, near.Stations);
        }
        // The area is the substation and its neighbours, not the network.
        Assert.True(areas.Of(0).Substations.Length < model.Substations.Count);
        Assert.Contains(0, areas.Of(0).Substations);
    }

    [Fact]
    public void N1_in_a_copy_of_the_area_counts_the_supply_network_as_the_whole()
    {
        var model = SampleGrid.CreateWithSupply();
        Assert.NotNull(model.Supply);
        var engine = new GridEngine(model, Evening, warmUp: false);
        var conditions = Conditions(engine);
        var closed = model.NormalState();
        var normal = Topology.Trace(model, closed);
        // One ring only, so that the copy leaves substations out.
        var areas = new NetworkAreas(model, normal, rings: 1);
        var sections = ContingencyStudy.Sections(model, normal);
        Assert.NotEmpty(sections);
        foreach (var s in sections)
        {
            var whole = ContingencyStudy.One(model, closed, normal, conditions, Evening, s.Feeder, s.Nodes);
            var near = ContingencyStudy.One(model, closed, normal, conditions, Evening, s.Feeder, s.Nodes, areas);
            Assert.Equal(whole is null, near is null);
            if (whole is null) continue;
            Assert.Equal(whole with { Stations = [] }, near! with { Stations = [] });
            Assert.Equal(whole.Stations, near.Stations);
        }
        var area = AreaModel.Create(model, normal, [0]);
        Assert.Equal(model.Substations.Count, area.Model.Substations.Count);
        Assert.True(area.Model.Buses.Count < model.Buses.Count);
        Assert.All(area.Model.Switches, sw => Assert.Equal(model.Switches[area.Switches[sw.Index]].Id, sw.Id));
        Assert.All(Enumerable.Range(0, area.Model.NodeCount), n => Assert.Equal(n, area.NodeOf(area.WholeNode(n))));
    }

    [Fact]
    public void The_overview_draws_what_falls_on_the_same_pixel_once()
    {
        DiagramPoint P(double x, double y) => new(x, y);
        // Two lines over the same place and a third that is shorter than a pixel.
        var path = OverviewPaths.Lines([[P(0, 0), P(10, 0)], [P(10, 0.2), P(0.1, 0)], [P(20, 20), P(20.2, 20)]], grain: 1);
        Assert.Equal("M0 0L10 0", path);
        Assert.Equal("M0 0h0M5 5h0", OverviewPaths.Dots([P(0, 0), P(0.3, 0.2), P(5, 5)], grain: 1));
        // A crowded view is drawn coarser.
        var view = new DiagramRect(0, 0, 1600, 900);
        Assert.Equal(1, OverviewPaths.Grain(view, 100));
        Assert.Equal(4, OverviewPaths.Grain(view, OverviewPaths.ManyInView + 1));

        var paths = new OverviewPaths();
        var built = 0;
        string Build() { built++; return "x"; }
        paths.Memo(view, "cable", [1, 2, 3], Build);
        paths.Memo(view, "cable", [1, 2, 3], Build);
        Assert.Equal(1, built);
        paths.Memo(view, "cable", [1, 2], Build);
        paths.Memo(view with { X = 5 }, "cable", [1, 2], Build);
        Assert.Equal(3, built);
    }

    [Fact]
    public void Clouds_of_the_forecast_lower_what_the_sun_gives()
    {
        Assert.Equal(1, WeatherWindow.SkyFactor(0));
        Assert.Equal(0.25, WeatherWindow.SkyFactor(100), 6);
        Assert.True(WeatherWindow.SkyFactor(50) > 0.9); // thin clouds take little

        var noon = new DateTime(2026, 6, 14, 11, 0, 0);
        var engine = new GridEngine(SampleGrid.CreateWithPlants(), noon, warmUp: false);
        var clear = engine.StudyPlants().Sum(x => x.Check.ProductionKw);
        Assert.False(engine.SkyForecast);
        engine.SetSky([new(noon.AddHours(-1), noon.AddHours(12), CloudPercent: 100), new(noon, noon.AddHours(1))]);
        Assert.True(engine.SkyForecast);
        var cloudy = engine.StudyPlants().Sum(x => x.Check.ProductionKw);
        Assert.InRange(cloudy, clear * 0.2, clear * 0.3);
        Assert.True(engine.ForecastPlants(0).Where(p => p.Time < noon.AddHours(12)).Max(p => p.ProductionKw) < clear * 0.3);
        engine.SetSky([]);
        Assert.Equal(clear, engine.StudyPlants().Sum(x => x.Check.ProductionKw), 3);
    }

    [Fact]
    public void Readiness_prepares_parts_for_the_expected_faults_and_a_margin()
    {
        Assert.Equal(0, StockBook.Prepare(0));
        Assert.Equal(1, StockBook.Prepare(0.1));
        Assert.Equal(8, StockBook.Prepare(4)); // 4 and twice 2
        var risk = new RiskResult(Evening, Evening.AddDays(2), new(), 4, 1, [new(Evening, Evening.AddHours(6), "vetar", 4, 1, 3)], [], [], true, true) { OverheadFaults = 3 };
        Assert.Equal(1, risk.CableFaults);
        var items = StockBook.Usual().Select((i, n) => { i.Id = n + 1; return i; }).ToList();
        items.Single(i => i.Kind == StockKind.Insulator).Quantity = 100;
        var ready = StockBook.Ready(risk, items, activeCrews: 2);
        Assert.Equal(8, ready.Faults);
        Assert.Equal(3, ready.Crews);
        Assert.True(ready.Short);
        // 6 faults on lines, 2 on cables.
        var conductor = ready.Items.Single(i => i.Item.Kind == StockKind.Conductor);
        Assert.Equal(6 * 60, conductor.Need);
        Assert.Equal(conductor.Need, conductor.Missing);
        Assert.Equal(0, ready.Items.Single(i => i.Item.Kind == StockKind.Insulator).Missing);
        Assert.Equal(2 * 2, ready.Items.Single(i => i.Item.Kind == StockKind.Joint).Need);
        Assert.DoesNotContain(ready.Items, i => i.Item.Kind == StockKind.Transformer); // 0.2 of one
        Assert.Equal(["1 kvar", "3 kvara", "12 kvarova", "21 kvar", "5 kvarova"], new[] { 1, 3, 12, 21, 5 }.Select(StockBook.Faults));
        Assert.Equal(ready.Items.OrderByDescending(i => i.Missing).ThenBy(i => i.Item.Name).Select(i => i.Item.Name), ready.Items.Select(i => i.Item.Name));
    }
}

/// <summary>The warehouse, the trend kept for years and the quality of the voltage, in the application.</summary>
public sealed class ScaleAppTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    [Fact]
    public async Task Material_of_an_order_comes_off_the_stock_and_goes_back()
    {
        var app = Start();
        var (host, feed, database) = (Get<GridHost>(app), Get<WorkFeed>(app), Get<IDbContextFactory<DmsDb>>(app));
        var dispatcher = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        var stock = new StockDesk(dispatcher, host, host.Current, database);
        var viewer = new StockDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), host, host.Current, database);

        Assert.False((await viewer.AddUsualAsync()).Ok);
        Assert.True((await stock.AddUsualAsync()).Ok);
        Assert.Contains("već", (await stock.AddUsualAsync()).Message);
        Assert.False((await stock.SaveAsync(new() { Name = "Spojnica", Unit = "kom", Quantity = -1 })).Ok);
        Assert.True((await stock.SaveAsync(new() { Name = "Spojnica 20 kV", Unit = "kom", Warehouse = "Centar", Quantity = 10 })).Ok);
        Assert.False((await stock.SaveAsync(new() { Name = "spojnica 20 kV", Unit = "kom", Warehouse = "centar" })).Ok);
        var item = (await stock.ViewAsync())!.Items.Single(i => i.Name == "Spojnica 20 kV");
        Assert.Equal(10, item.Quantity);

        var orders = new WorkOrders(dispatcher, host, host.Current, feed, database);
        var id = (await orders.CreateAsync(new() { Title = "Kvar" })).Id;
        Assert.True((await orders.AddMaterialAsync(id, " spojnica 20 kv ", 3, "")).Ok);
        Assert.True((await orders.AddMaterialAsync(id, "Nešto drugo", 1, "kom")).Ok);
        var materials = (await orders.FindAsync(id))!.Materials.OrderBy(m => m.Id).ToList();
        Assert.Equal(item.Id, materials[0].StockItemId);
        Assert.Equal("kom", materials[0].Unit);
        Assert.Null(materials[1].StockItemId);

        // A simulation only records it.
        var view = (await stock.ViewAsync())!;
        Assert.Equal(10, view.Items.Single(i => i.Id == item.Id).Quantity);
        Assert.Equal(-3, view.Simulated[item.Id]);
        Assert.Contains(view.Moves, m => m.Move.OrderId == id && m.Move.Quantity == -3);
        Assert.True((await orders.RemoveMaterialAsync(id, materials[0].Id)).Ok);
        Assert.Equal(0, (await stock.ViewAsync())!.Simulated[item.Id]);
        Assert.False((await stock.DeleteAsync(item.Id)).Ok); // it was spent on an order

        // Real work changes what is on hand.
        await using (var db = await database.CreateDbContextAsync())
        {
            var row = await db.StockItems.SingleAsync(i => i.Id == item.Id);
            StockBook.Move(db, row, "live", -4, null, "nalog", "ana");
            await db.SaveChangesAsync();
        }
        Assert.Equal(6, (await stock.ViewAsync())!.Items.Single(i => i.Id == item.Id).Quantity);
        Assert.True((await stock.ReceiveAsync(item.Id, 5, "otpremnica 12")).Ok);
        Assert.False((await stock.ReceiveAsync(item.Id, 0, "")).Ok);
        Assert.Contains("simulaciji", (await stock.ReceiveAsync(item.Id, 1, "")).Message);

        // Readiness counts what is in the warehouse.
        var risk = new RiskDesk(dispatcher, host, host.Current, database, Get<OutageReports>(app), Get<AssetReports>(app));
        Assert.True((await risk.ProbeAsync()).Ok);
        var storm = (await risk.ViewAsync(new()))!;
        Assert.NotNull(storm.Ready);
        Assert.Contains(storm.Ready!.Items, i => i.Item.Kind == StockKind.Joint && i.Missing > 0);
        Assert.Equal(storm.Result.MostCrews, storm.Ready.Crews);
        // The probe storm also has clouds, which the engine now uses for the plants.
        Assert.All(storm.Weather, w => Assert.NotNull(w.CloudPercent));
        Assert.True(host.Current.SkyForecast);
        Assert.True((await risk.ClearProbeAsync()).Ok);
        Assert.False(host.Current.SkyForecast);
    }

    [Fact]
    public async Task Old_trend_becomes_hours_and_then_goes()
    {
        var app = Start();
        var database = Get<IDbContextFactory<DmsDb>>(app);
        var last = new DateTime(2026, 12, 18, 12, 0, 0);
        await using (var db = await database.CreateDbContextAsync())
        {
            var rows = new List<HistoryRow>();
            void Day(DateTime day)
            {
                for (var t = day; t < day.AddDays(1); t = t.AddMinutes(5))
                    rows.Add(new() { ModelFingerprint = "k", Time = t, DemandKw = t.Minute, SupplyKw = 100, MinVoltagePu = 0.95 - t.Minute / 10000.0, MaxVoltagePu = 1.01 + t.Minute / 10000.0, FeederKw = [t.Minute, 2] });
            }
            Day(last.Date.AddYears(-4));
            Day(last.Date.AddDays(-200));
            Day(last.Date.AddDays(-100));
            Day(last.Date.AddDays(-10));
            rows.Add(new() { ModelFingerprint = "k", Time = last });
            db.History.AddRange(rows);
            await db.SaveChangesAsync();
        }

        await using (var db = await database.CreateDbContextAsync())
        {
            var (days, removed) = await HistoryCompaction.RunAsync(db);
            Assert.Equal(2, days);
            Assert.Equal(288 + 2 * (288 - 24), removed);
            Assert.Equal((0, 0), await HistoryCompaction.RunAsync(db)); // nothing left to do
        }

        await using (var check = await database.CreateDbContextAsync())
        {
            var all = await check.History.Where(h => h.ModelFingerprint == "k").OrderBy(h => h.Time).ToListAsync();
            Assert.DoesNotContain(all, h => h.Time < last.AddYears(-3));
            var old = all.Where(h => h.Time < last.Date.AddDays(-90)).ToList();
            Assert.Equal(48, old.Count);
            Assert.All(old, h => Assert.Equal(0, h.Time.Minute));
            Assert.All(old, h => Assert.Equal(27.5, h.DemandKw, 6)); // average of 0, 5 … 55
            Assert.All(old, h => Assert.Equal([27.5, 2], h.FeederKw));
            Assert.All(old, h => Assert.Equal(0.95 - 55 / 10000.0, h.MinVoltagePu, 9));
            Assert.All(old, h => Assert.Equal(1.01 + 55 / 10000.0, h.MaxVoltagePu, 9));
            Assert.Equal(288 + 1, all.Count(h => h.Time >= last.Date.AddDays(-90)));
        }
    }

    [Fact]
    public async Task Voltage_quality_counts_by_week_only_the_stations_out_of_the_band()
    {
        var app = Start();
        var (host, database) = (Get<GridHost>(app), Get<IDbContextFactory<DmsDb>>(app));
        var engine = host.Current;
        var watch = new VoltageQualityWatch(host, database, NullLogger<VoltageQualityWatch>.Instance);
        Assert.False(watch.Take(engine));
        Assert.False(watch.Take(engine)); // the same ten minutes
        await watch.FlushAsync(default);
        var week = VoltageQuality.WeekOf(engine.Snapshot.Time);
        var stations = engine.Model.Buses.Where(b => !b.IsSource).ToList();
        await using (var db = await database.CreateDbContextAsync())
        {
            var row = await db.VoltageWeeks.SingleAsync();
            Assert.Equal((week, 1), (row.Week, row.Samples));
            Assert.Equal(VoltageQuality.Sample(engine.Model, engine.Snapshot).Count(), row.Stations);
            row.Samples = 1000;
            var key = row.Key;
            await db.VoltageDeviations.Where(d => d.Key == key).ExecuteDeleteAsync();
            db.VoltageDeviations.AddRange(
                new VoltageDeviationRow { Key = key, Week = week, Station = stations[0].Id, Below = 5, MinPu = 0.89, MaxPu = 0.99 },
                new VoltageDeviationRow { Key = key, Week = week, Station = stations[1].Id, Below = 20, Severe = 1, MinPu = 0.84, MaxPu = 0.98 });
            await db.SaveChangesAsync();
        }

        var view = (await new VoltageQualityDesk(await WebTests.SignInAsync(app, "gost", Roles.Viewer), engine, database).ViewAsync(null))!;
        Assert.Equal(week, view.Week);
        Assert.Equal(1000, view.Samples);
        Assert.Equal(2, view.Rows.Count);
        Assert.Equal(1, view.NotOk);
        var bad = view.Rows[0];
        Assert.Equal((stations[1].Id, 98.0, false), (bad.Station, bad.Within, bad.VoltageOk));
        Assert.Equal((99.5, true), (view.Rows[1].Within, view.Rows[1].VoltageOk));

        using var book = new XLWorkbook(new MemoryStream(VoltageQuality.Excel(view, engine.Model, "Mreža")));
        Assert.Equal(3, book.Worksheet("Stanice").LastRowUsed()!.RowNumber());
        Assert.NotEmpty(VoltageQuality.Word(view, engine.Model, "Mreža"));
    }
}
