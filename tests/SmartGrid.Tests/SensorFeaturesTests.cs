using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

public class TransformerAgeingTests
{
    [Fact]
    public void Insulation_ages_twice_as_fast_for_every_six_degrees_above_98()
    {
        Assert.Equal(1, TransformerAgeing.Rate(98), 9);
        Assert.Equal(2, TransformerAgeing.Rate(104), 9);
        Assert.Equal(0.5, TransformerAgeing.Rate(92), 9);
        Assert.Equal(60 + 25, TransformerAgeing.HotSpot(60, 1), 9);
        Assert.Equal(60 + 25, TransformerAgeing.HotSpot(60, null), 9);
        Assert.True(TransformerAgeing.HotSpot(60, 0.5) < 75);
        Assert.Equal(0, TransformerAgeing.Points(1.1));
        Assert.Equal(10, TransformerAgeing.Points(2));
        Assert.Equal(25, TransformerAgeing.Points(9));
    }

    [Fact]
    public void A_sensor_adds_up_the_ageing_between_readings_and_a_long_silence_counts_only_in_part()
    {
        var row = new SensorRow { Kind = SensorKind.TransformerTemperature, IntervalMinutes = 15 };
        var t = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        SensorWatch.Age(row, 79, t, 1); // the first reading only starts the count
        Assert.Equal(0, row.AgeingHours);
        SensorWatch.Age(row, 79, t.AddMinutes(15), 1); // hot spot 104 °C: twice as fast
        Assert.Equal(0.25, row.AgeingHours, 9);
        Assert.Equal(0.5, row.AgedHours, 9);
        SensorWatch.Age(row, 79, t.AddHours(5), 1); // 4 h 45 min of silence count as 45 min
        Assert.Equal(1, row.AgeingHours, 9);
        Assert.Null(row.AgeingFactor);
        row.AgeingHours = 30;
        row.AgedHours = 60;
        Assert.Equal(2, row.AgeingFactor);
    }

    [Fact]
    public void Faster_ageing_lowers_the_health_index_after_a_day_of_measuring()
    {
        var health = new AssetHealth(80, ["starost 10 od 40 godina: 82"]);
        Assert.Same(health, AssetRules.Ageing(health, 3, 10));
        var aged = AssetRules.Ageing(health, 3, 48);
        Assert.Equal(60, aged.Index);
        Assert.Contains(aged.Parts, p => p.Contains("starenje izolacije ×3") && p.Contains("−20"));
        Assert.Equal(80, AssetRules.Ageing(health, 1, 48).Index);
    }
}

public class IslandRunTests
{
    private static readonly DateTime Evening = new(2026, 12, 18, 19, 0, 0);

    private static (GridModel, GridEngine, IslandCase) Island(double kw)
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, Evening, warmUp: false);
        Assert.True(engine.Operate(model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        var island = engine.StudyIslands([new("BAT-1", model.BusById("Z25").Index, kw, 8000, 80)]).Single();
        return (model, engine, island);
    }

    [Fact]
    public void The_simulation_spends_the_energy_of_the_island_and_stops_it_at_the_reserve()
    {
        var (model, engine, island) = Island(6000);
        Assert.True(engine.StartIslandRun(island.Source, island.Buses, island.UsableKwh, "ana").Ok);
        Assert.False(engine.StartIslandRun(island.Source, island.Buses, island.UsableKwh, "ana").Ok);
        var start = engine.IslandRuns.Single();
        Assert.True(start.NetKw > 0);
        engine.Advance(TimeSpan.FromMinutes(30));
        var later = engine.IslandRuns.Single();
        Assert.True(later.LeftKwh < start.LeftKwh);
        Assert.InRange(start.LeftKwh - later.LeftKwh, start.NetKw * 0.25, start.NetKw * 1);
        Assert.Null(later.Stopped);

        engine.Advance(TimeSpan.FromHours(8));
        var empty = engine.IslandRuns.Single();
        Assert.Equal("baterija je stigla do rezerve", empty.Stopped);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == "island:BAT-1" && a.Severity == Severity.Critical && a.Active);
        Assert.True(engine.EndIslandRun("BAT-1", "ana").Ok);
        Assert.Empty(engine.IslandRuns);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == "island:BAT-1" && a.Active);
    }

    [Fact]
    public void An_island_whose_demand_grows_past_the_battery_stops()
    {
        var (model, engine, island) = Island(6000);
        // As if the dispatcher had switched on more than the battery can carry.
        Assert.True(engine.StartIslandRun(island.Source with { Kw = 100 }, island.Buses, island.UsableKwh, "ana").Ok);
        engine.Advance(TimeSpan.FromMinutes(5));
        Assert.Contains("veća od snage baterije", engine.IslandRuns.Single().Stopped);
    }

    [Fact]
    public void A_ban_inside_the_part_forbids_the_island()
    {
        var (model, engine, _) = Island(6000);
        Assert.True(engine.SetTag(model.SwitchById("Z23/Z24").Index, "radovi u Z24", "ana").Ok);
        var island = engine.StudyIslands([new("BAT-1", model.BusById("Z25").Index, 6000, 8000, 80)]).Single();
        Assert.False(island.Fits);
        Assert.Contains(island.Problems, p => p.Contains("radovi u Z24"));
    }
}

public class SensorFlowTests : AppTest
{
    [Fact]
    public async Task Simulated_indicators_narrow_the_fault_zone_through_the_whole_path()
    {
        var app = Start();
        var services = app.Services;
        var (host, database, hub) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>(), services.GetRequiredService<SensorHub>());
        var engine = host.Current;
        var desk = new SensorDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, engine, hub, database);
        var added = await desk.AddDemoAsync();
        Assert.True(added.Ok, added.Message);
        Assert.True((await desk.SimulateAsync(true)).Ok);
        var model = engine.Model;
        var faultBranch = model.Branches.First(b => b.Id == "Z24-Z25");
        Assert.True(engine.InjectFault(faultBranch.Index, "ana").Ok);
        var before = engine.Snapshot.Faults.Single().Nodes;

        var noise = new Random(1);
        var now = DateTime.UtcNow;
        Assert.True(await SensorSimulator.RunAsync(host, hub, database, now, noise) > 0);
        await SensorWatch.RunAsync(host, hub, database, now);
        var narrowed = engine.Snapshot.Faults.Single().Nodes;
        Assert.True(narrowed.Count < before.Count);
        Assert.Contains(model.BranchNode(faultBranch.Index), narrowed);
        Assert.DoesNotContain(model.BranchNode(model.Branches.First(b => b.Id == "Z23-Z24").Index), narrowed);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == "sensor:sim/Z24/indikator" && a.Active);

        // A minute later Z25 reports that it saw nothing, which leaves only the section between Z24 and Z25.
        engine.Advance(TimeSpan.FromMinutes(1));
        await SensorSimulator.RunAsync(host, hub, database, now.AddSeconds(15), noise);
        await SensorWatch.RunAsync(host, hub, database, now.AddSeconds(15));
        var last = engine.Snapshot.Faults.Single().Nodes;
        Assert.DoesNotContain(model.BusById("Z25").Index, last);
        Assert.Contains(model.BranchNode(faultBranch.Index), last);
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("suzili zonu kvara"));

        // Temperatures follow the loading; live stations report something between the ambient and the hot.
        var view = (await desk.ViewAsync())!;
        Assert.All(view.Sensors.Where(s => s.Sensor.Kind == SensorKind.TransformerTemperature && s.Reading is not null), s => Assert.InRange(s.Reading!.Value!.Value, -5, 120));
        Assert.True((await desk.SimulateAsync(false)).Ok);
        Assert.Equal(0, await SensorSimulator.RunAsync(host, hub, database, now.AddSeconds(30), noise));
    }

    [Fact]
    public void Simulated_temperature_follows_the_loading()
    {
        Assert.Equal(75, SensorSimulation.TopOil(20, 1), 9);
        Assert.True(SensorSimulation.TopOil(20, 0.5) < SensorSimulation.TopOil(20, 1));
        Assert.True(SensorSimulation.TopOil(20, 0) > 20);
    }

    [Fact]
    public async Task A_battery_that_can_carry_a_dead_part_is_offered_by_an_alarm()
    {
        var app = Start();
        var services = app.Services;
        var (host, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var engine = host.Current;
        var desk = new IslandDesk(await WebTests.SignInAsync(app, "ana", Roles.Dispatcher), host, engine, database);
        Assert.True((await desk.SaveBatteryAsync(null, "Z25", "BAT-1", 6000, 8000, 80)).Ok);
        await IslandWatch.RunAsync(host, database);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key.StartsWith("ostrvo:") && a.Active);

        Assert.True(engine.Operate(engine.Model.SwitchById("TSZ/Z21").Index, false, "ana").Ok);
        await IslandWatch.RunAsync(host, database);
        Assert.Contains(engine.Snapshot.Alarms, a => a.Key == "ostrvo:BAT-1" && a.Active && a.Text.Contains("BAT-1"));

        var battery = (await desk.ViewAsync())!.Batteries.Single();
        var started = await desk.StartAsync(battery.Id);
        Assert.True(started.Ok, started.Message);
        await IslandWatch.RunAsync(host, database);
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Key == "ostrvo:BAT-1" && a.Active);
        var running = Assert.Single((await desk.ViewAsync())!.Running);
        Assert.Equal(engine.IslandRuns.Single().LeftKwh, running.RemainingKwh);
    }
}

[Collection(RealTime.Name)]
public class RecordingFetchTests : AppTest
{
    /// <summary>A relay with its recordings in a folder, read in parts as a device gives them.</summary>
    private static Func<Ber.Node, byte[]?> Device(ConcurrentDictionary<string, (byte[] Data, DateTime Modified)> files, int part = 700)
    {
        var open = new ConcurrentDictionary<long, (byte[] Data, int At)>();
        long next = 0;
        return pdu =>
        {
            var service = pdu.Children().Skip(1).First();
            if (service.Tag == MmsFiles.Directory)
                return MmsFiles.DirectoryAnswer(files.OrderBy(f => f.Key).Select(f => new MmsFile(f.Key, f.Value.Data.Length, f.Value.Modified)), false);
            if (service.Tag == MmsFiles.Open)
            {
                var name = MmsFiles.OpenedName(service).Replace("COMTRADE/", "");
                if (!files.TryGetValue(name, out var file)) return null;
                var frsm = Interlocked.Increment(ref next);
                open[frsm] = (file.Data, 0);
                return MmsFiles.OpenAnswer(frsm, file.Data.Length, file.Modified);
            }
            if (MmsFiles.IsReadRequest(service))
            {
                var frsm = service.Integer();
                var (data, at) = open[frsm];
                var take = Math.Min(part, data.Length - at);
                open[frsm] = (data, at + take);
                return MmsFiles.ReadAnswer(data[at..(at + take)], at + take < data.Length);
            }
            if (service.Tag == MmsFiles.Close)
            {
                open.TryRemove(service.Integer(), out _);
                return MmsFiles.CloseAnswer();
            }
            return null;
        };
    }

    [Fact]
    public async Task New_recordings_are_taken_from_the_relay_once_and_old_or_broken_ones_are_left()
    {
        var app = Start();
        var services = app.Services;
        var (host, database) = (services.GetRequiredService<GridHost>(), services.GetRequiredService<IDbContextFactory<DmsDb>>());
        var c = ComtradeTests.Channels("BC");
        var now = DateTime.UtcNow;
        var files = new ConcurrentDictionary<string, (byte[], DateTime)>
        {
            ["Z1_kvar.cfg"] = (System.Text.Encoding.ASCII.GetBytes(ComtradeTests.Cfg(c[0].Length)), now.AddMinutes(-2)),
            ["Z1_kvar.dat"] = (ComtradeTests.AsciiDat(c), now.AddMinutes(-2)),
            ["stari.cfg"] = (System.Text.Encoding.ASCII.GetBytes(ComtradeTests.Cfg(c[0].Length)), now.AddDays(-30)),
            ["stari.dat"] = (ComtradeTests.AsciiDat(c), now.AddDays(-30)),
            ["bez_dat.cfg"] = (System.Text.Encoding.ASCII.GetBytes(ComtradeTests.Cfg(c[0].Length)), now),
            ["los.cff"] = ([1, 2, 3], now),
        };
        await using var server = new MmsTestServer { Other = Device(files) };
        var master = new Iec61850Master("127.0.0.1", server.Port, []);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = master.RunAsync(stop.Token);
        for (var i = 0; i < 200 && !master.Connected; i++) await Task.Delay(25);
        Assert.True(master.Connected);

        var listed = await master.DirectoryAsync("COMTRADE/", stop.Token);
        Assert.Equal(6, listed!.Count);
        Assert.Equal(files["Z1_kvar.dat"].Item1, await master.ReadFileAsync("COMTRADE/Z1_kvar.dat", 1_000_000, stop.Token));
        Assert.Null(await master.ReadFileAsync("COMTRADE/Z1_kvar.dat", 100, stop.Token));

        var refused = new HashSet<string>();
        Assert.Equal(1, await RecordingFetch.RunAsync(host, "REL-Z1", master, "COMTRADE/", database, now, refused, stop.Token));
        Assert.Contains("REL-Z1:los.cff", refused);
        Assert.Equal(0, await RecordingFetch.RunAsync(host, "REL-Z1", master, "COMTRADE/", database, now, refused, stop.Token));

        await using (var db = await database.CreateDbContextAsync())
        {
            var row = await db.FaultRecordings.AsNoTracking().SingleAsync();
            Assert.Equal(("Z1_kvar.cfg", "REL-Z1:Z1_kvar.cfg", "Z1", RecordingFetch.User), (row.Name, row.Source, row.Feeder, row.UploadedBy));
            Assert.Equal("dvopolni", row.Kind);
        }
        Assert.Contains(host.Current.Snapshot.Events, e => e.Text.Contains("Preuzet zapis kvara Z1_kvar.cfg sa REL-Z1"));
        await stop.CancelAsync();
        await run;
    }
}
