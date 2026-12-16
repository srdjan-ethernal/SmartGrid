using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Measured demand and temperatures in the database, from files and on the page.</summary>
public class ForecastDeskTests : AppTest
{
    private static T Get<T>(WebApplicationFactory<Program> app) where T : notnull => app.Services.GetRequiredService<T>();

    private static async Task<ForecastDesk> DeskAsync(WebApplicationFactory<Program> app, string role = Roles.Administrator) =>
        new(Get<IDbContextFactory<DmsDb>>(app), Get<GridHost>(app), await WebTests.SignInAsync(app, role == Roles.Viewer ? "gost" : role == Roles.Dispatcher ? "ana" : "admin", role), Get<LoadForecaster>(app));

    private static DmsDb Db(WebApplicationFactory<Program> app) => Get<IDbContextFactory<DmsDb>>(app).CreateDbContext();

    /// <summary>Eight weeks that end yesterday.</summary>
    private static DemandFile File(GridEngine engine, int days = 56, double level = 800)
    {
        var from = DateOnly.FromDateTime(engine.Snapshot.Time).AddDays(-days);
        return new([.. engine.Model.Feeders.SelectMany(f => LoadForecastTests.Days(days, level, seed: f.Index, from: from, heating: 0).Select(d => new DemandLine(0, f.Id, d)))],
            Enumerable.Range(0, days).ToDictionary(i => from.AddDays(i), i => 5 + i % 9 * 1.0));
    }

    [Fact]
    public async Task Measured_hours_are_kept_once_also_over_a_restart()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        engine.Advance(TimeSpan.FromHours(30));
        await app.DisposeAsync();
        app = Start();
        engine = Get<GridHost>(app).Current;
        engine.Advance(TimeSpan.FromHours(3));
        await app.DisposeAsync();

        using var db = OpenDatabase();
        var rows = await db.LoadDays.AsNoTracking().OrderBy(r => r.Day).ToListAsync();
        Assert.Equal(rows.Count, rows.Select(r => (r.Scope, r.Feeder, r.Day)).Distinct().Count());
        Assert.All(rows, r => Assert.False(r.Imported));
        foreach (var feeder in engine.Model.Feeders)
        {
            var hours = rows.Where(r => r.Feeder == feeder.Id).SelectMany(r => r.Kw).ToList();
            Assert.InRange(hours.Count(h => h is not null), 54, 57); // a day before the start, then 30 and 3 hours
            var known = hours.Select((h, i) => (h, i)).Where(x => x.h is not null).Select(x => x.i).ToList();
            Assert.Equal(known.Count, known[^1] - known[0] + 1); // without a gap where the application was stopped
        }
    }

    [Fact]
    public async Task Earlier_measurements_give_a_forecast_at_once()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var desk = await DeskAsync(app);
        Assert.Equal(0, engine.Forecast?.Feeders.Values.Count(f => f.Usable) ?? 0);

        // The way through the file changes nothing.
        var (file, messages) = ExcelDemand.Import(new MemoryStream(ExcelDemand.Export(File(engine))));
        Assert.Empty(messages);
        var preview = await desk.PreviewAsync(file!);
        Assert.Empty(preview.Problems);
        Assert.Equal(56 * engine.Model.Feeders.Count, preview.New + preview.Kept);
        Assert.True((await desk.ImportAsync(file!, "merenja.xlsx")).Ok);

        var forecast = engine.Forecast!;
        Assert.All(engine.Model.Feeders, f => Assert.True(forecast.Feeders[f.Id].Usable));
        Assert.Contains(engine.Snapshot.Events, e => e.Text.Contains("merenja.xlsx"));
        var from = engine.Snapshot.Time.AddDays(2);
        Assert.NotNull(engine.PlanWork(GridElement.Find(engine.Model, "Z13")!, from, from.AddHours(4), []).Program!.Demand);

        // Yesterday was measured only in part, and the file has filled the rest in.
        await using (var db = Db(app))
        {
            var yesterday = DateOnly.FromDateTime(engine.Snapshot.Time).AddDays(-1);
            Assert.All(await db.LoadDays.Where(r => r.Day == yesterday).ToListAsync(), r => Assert.DoesNotContain(null, r.Kw));
        }

        // A corrected file replaces the earlier one, but not what the system has measured itself.
        await using (var db = Db(app))
        {
            var day = file!.Days[10].Day.Day;
            await db.LoadDays.Where(r => r.Day == day).ExecuteUpdateAsync(u => u.SetProperty(r => r.Imported, false));
        }
        var corrected = File(engine, level: 1600);
        preview = await desk.PreviewAsync(corrected);
        Assert.Equal(0, preview.New);
        Assert.InRange(preview.Kept, engine.Model.Feeders.Count, 3 * engine.Model.Feeders.Count);
        Assert.True((await desk.ImportAsync(corrected, "ispravka.xlsx")).Ok);
        await using (var db = Db(app))
        {
            var day = file.Days[10].Day.Day;
            Assert.All(await db.LoadDays.Where(r => r.Day == day).ToListAsync(), r => Assert.InRange(r.Kw.Max()!.Value, 400, 1000));
            Assert.All(await db.LoadDays.Where(r => r.Day == day.AddDays(1)).ToListAsync(), r => Assert.InRange(r.Kw.Max()!.Value, 900, 2000));
        }

        // The export can be imported again.
        (file, messages) = ExcelDemand.Import(new MemoryStream(await desk.ExportAsync()));
        Assert.Empty(messages);
        Assert.Contains(file!.Days, d => d.Day.Day == DateOnly.FromDateTime(engine.Snapshot.Time).AddDays(-20));

        // After a restart the forecast comes back by itself.
        await app.DisposeAsync();
        app = Start();
        engine = Get<GridHost>(app).Current;
        Assert.True(SpinWait.SpinUntil(() => engine.Forecast?.Feeders.Values.All(f => f.Usable) == true, TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task Mistakes_in_the_file_are_told_and_nothing_is_imported()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var desk = await DeskAsync(app);
        var today = DateOnly.FromDateTime(engine.Snapshot.Time);
        double?[] kw = [.. Enumerable.Repeat<double?>(100, 24)];
        var preview = await desk.PreviewAsync(new([new(2, "NEMA", new(today.AddDays(-3), kw)), new(3, engine.Model.Feeders[0].Id, new(today, kw))], new Dictionary<DateOnly, double>()));
        Assert.Equal(2, preview.Problems.Count);
        Assert.Contains("NEMA", preview.Problems[0].Text);

        using var book = new XLWorkbook(new MemoryStream(ExcelDemand.Export(File(engine, days: 3))));
        var sheet = book.Worksheet("Potrošnja");
        sheet.Cell(2, 4).Value = -5;
        sheet.Cell(3, 5).Value = "mnogo";
        sheet.Cell(4, 2).Value = sheet.Cell(5, 2).Value = new DateTime(2026, 1, 5);
        sheet.Cell(6, 2).Value = "juče";
        book.Worksheet("Temperatura").Cell(2, 2).Value = 99;
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        var (file, messages) = ExcelDemand.Import(stream);
        Assert.Null(file);
        Assert.True(messages.Count(m => m.Level == MessageLevel.Error) >= 4, string.Join("\n", messages));
        Assert.NotEmpty(ExcelDemand.Import(new MemoryStream(ExcelTables.Export(new ExcelSheet("Nešto", ["A"], [])))).Messages);
    }

    [Fact]
    public async Task Temperatures_are_entered_by_operators_and_written_in_the_journal()
    {
        var app = Start();
        var engine = Get<GridHost>(app).Current;
        var day = DateOnly.FromDateTime(engine.Snapshot.Time).AddDays(1);
        Assert.False((await (await DeskAsync(app, Roles.Viewer)).SetTemperaturesAsync(new Dictionary<DateOnly, double?> { [day] = 3 })).Ok);
        var desk = await DeskAsync(app, Roles.Dispatcher);
        Assert.False((await desk.SetTemperaturesAsync(new Dictionary<DateOnly, double?> { [day] = 80 })).Ok);
        Assert.False((await desk.ImportAsync(File(engine), "x.xlsx")).Ok);
        Assert.Empty(await desk.TemperaturesAsync(day, day));

        Assert.True((await desk.SetTemperaturesAsync(new Dictionary<DateOnly, double?> { [day] = -7.5, [day.AddDays(1)] = null })).Ok);
        var saved = (await desk.TemperaturesAsync(day, day))[day];
        Assert.Equal((-7.5, DateTimeKind.Utc), (saved.Celsius, saved.EnteredAt.Kind));
        Assert.Contains(engine.Snapshot.Events, e => e.Text.StartsWith("Srednja temperatura") && e.Source == saved.User);
        Assert.Equal(-7.5, engine.Forecast?.Temperatures[day] ?? -7.5);
        Assert.True((await desk.SetTemperaturesAsync(new Dictionary<DateOnly, double?> { [day] = null })).Ok);
        Assert.Empty(await desk.TemperaturesAsync(day, day));
    }

    [Fact]
    public async Task Measurements_follow_a_corrected_network_with_another_name()
    {
        var app = Start();
        var host = Get<GridHost>(app);
        Assert.True((await (await DeskAsync(app)).ImportAsync(File(host.Current), "merenja.xlsx")).Ok);
        var networks = NetworkVersionTests.Networks(app, await WebTests.SignInAsync(app, "sef", Roles.Administrator));
        var bytes = ExcelNetwork.Export(SampleGrid.Create());
        var (renamed, _) = ExcelNetwork.Import(new MemoryStream(bytes), "Ista");
        Assert.True((await NetworkVersionTests.TakeIntoUseAsync(app, networks, renamed!, "ista.xlsx")).Ok);
        await Get<LoadForecaster>(app).RefreshAsync(force: true);
        Assert.All(host.Current.Forecast!.Feeders.Values, f => Assert.True(f.Usable));
    }
}
