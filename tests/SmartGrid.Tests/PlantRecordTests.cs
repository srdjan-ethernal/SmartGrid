using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Limitations of plants in a real database.</summary>
public sealed class PlantRecordTests : AppTest
{
    private static GridEngine Engine(WebApplicationFactory<Program> app) => app.Services.GetRequiredService<GridHost>().Current;

    private static Task<IReadOnlyList<CurtailmentRow>> RowsAsync(WebApplicationFactory<Program> app) =>
        app.Services.GetRequiredService<PlantReports>().LimitsAsync(Engine(app).Scope, Engine(app).Snapshot.Time.Date.AddDays(-5), Engine(app).Snapshot.Time.Date.AddDays(5), Engine(app).Snapshot);

    /// <summary>Saving runs in the background.</summary>
    private static async Task<IReadOnlyList<CurtailmentRow>> UntilAsync(WebApplicationFactory<Program> app, Func<IReadOnlyList<CurtailmentRow>, bool> ready)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await RowsAsync(app) is var rows && ready(rows)) return rows;
            await Task.Delay(100);
        }
        throw new TimeoutException("Nothing was saved.");
    }

    [Fact]
    public async Task Limitation_is_recorded_survives_a_restart_and_ends_with_its_energy()
    {
        var app = Start();
        var engine = Engine(app);
        engine.SetClock(false, 1, "test");
        var plant = engine.Model.Plants.Single(p => p.Id == "SE-Z21").Index;

        var viewer = await WebTests.SignInAsync(app, "pera", Roles.Viewer);
        Assert.False((await new OperatorConsole(engine, viewer).OperateAsync((e, user) => e.LimitPlant(plant, 0, true, "Radovi", user))).Ok);
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        Assert.True((await new OperatorConsole(engine, guard).OperateAsync((e, user) => e.LimitPlant(plant, 0, true, "Radovi", user))).Ok);
        var row = (await UntilAsync(app, r => r.Count == 1)).Single();
        Assert.Equal(("SE-Z21", true, "Radovi", "ana", null), (row.Plant, row.Disconnected, row.Reason, row.User, row.EndedAt));

        engine.Advance(TimeSpan.FromDays(1));
        var lost = (await RowsAsync(app)).Single().EnergyKwh; // the newest figure, before anything is saved again
        Assert.True(lost > 0);
        await app.DisposeAsync();

        app = Start();
        engine = Engine(app);
        Assert.True(engine.Snapshot.Plants[plant].Limit!.Disconnected);
        Assert.Equal(lost, engine.Snapshot.Plants[plant].Limit!.EnergyKwh, 3);
        Assert.True(engine.LimitPlant(plant, 100, false, "", "ana").Ok);
        row = (await UntilAsync(app, r => r.Single().EndedAt is not null)).Single();
        Assert.Equal(lost, row.EnergyKwh, 3);

        // Those that ended before the period are left out.
        var reports = app.Services.GetRequiredService<PlantReports>();
        Assert.Empty(await reports.LimitsAsync(engine.Scope, row.EndedAt!.Value.AddDays(1), row.EndedAt.Value.AddDays(2), engine.Snapshot));
        using var book = new XLWorkbook(new MemoryStream(PlantReports.Export([row], row.StartedAt.Date, row.StartedAt.Date.AddDays(2), engine.Snapshot.Time, "Mreža", "Simulacija")));
        Assert.Equal("SE-Z21", book.Worksheet("Ograničenja").Cell(2, 1).GetString());
        Assert.Equal(lost, book.Worksheet("Ograničenja").Cell(2, 9).GetDouble(), 1);
    }
}
