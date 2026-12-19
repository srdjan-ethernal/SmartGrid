using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Tests;

/// <summary>Uneven phases of 0.4 kV networks from the meters, and the points proposed to move.</summary>
public class PhaseBalanceTests : AppTest
{
    private static List<PhasePoint> Points(params (MeterPhase Phase, double KwhPerDay)[] points) =>
        [.. points.Select((p, i) => new PhasePoint($"M-{i + 1}", i % 2 == 0 ? "I1" : "I2", p.Phase, p.KwhPerDay * 30))];

    [Theory]
    [InlineData("L1", MeterPhase.L1)]
    [InlineData(" r ", MeterPhase.L1)]
    [InlineData("S", MeterPhase.L2)]
    [InlineData("3", MeterPhase.L3)]
    [InlineData("3F", MeterPhase.Three)]
    [InlineData("trofazno", MeterPhase.Three)]
    [InlineData("L1-L2-L3", MeterPhase.Three)]
    [InlineData("", MeterPhase.Unknown)]
    [InlineData("L4", MeterPhase.Unknown)]
    public void Phases_are_read_as_utilities_write_them(string text, MeterPhase phase) => Assert.Equal(phase, PhaseBalance.Parse(text));

    [Fact]
    public void An_even_station_has_no_proposals_and_an_uneven_one_gets_the_points_that_even_it_out()
    {
        var even = PhaseBalance.Study("Z1", Points((MeterPhase.L1, 10), (MeterPhase.L2, 10), (MeterPhase.L3, 10), (MeterPhase.L1, 8), (MeterPhase.L2, 8), (MeterPhase.L3, 8)), 30)!;
        Assert.True(even.Unbalance < 1);
        Assert.Empty(even.Moves);

        var uneven = PhaseBalance.Study("Z2", Points((MeterPhase.L1, 10), (MeterPhase.L1, 9), (MeterPhase.L1, 8), (MeterPhase.L1, 6), (MeterPhase.L1, 4),
            (MeterPhase.L2, 7), (MeterPhase.L3, 5), (MeterPhase.Three, 30)), 30)!;
        // L1 37 + 10, L2 7 + 10, L3 5 + 10: average 26.3, L1 is 79% above it.
        Assert.Equal([47, 17, 15], uneven.KwhPerDay.Select(k => Math.Round(k, 6)));
        Assert.Equal(78.5, uneven.Unbalance, 1);
        Assert.Equal(MeterPhase.L1, uneven.Heaviest);
        Assert.NotEmpty(uneven.Moves);
        Assert.All(uneven.Moves, m => Assert.Equal(MeterPhase.L1, m.From));
        Assert.Contains(uneven.Moves, m => m.To == MeterPhase.L3);
        Assert.True(uneven.After < 15, $"after {uneven.After}");
        Assert.True(uneven.Moves.Count <= PhaseBalance.MaxMoves);
        // A three-phase point is never moved.
        Assert.DoesNotContain(uneven.Moves, m => m.Number == "M-8");

        // Too few points of known phase say nothing.
        Assert.Null(PhaseBalance.Study("Z3", Points((MeterPhase.L1, 10), (MeterPhase.L1, 9), (MeterPhase.Unknown, 8), (MeterPhase.Unknown, 6), (MeterPhase.L2, 4),
            (MeterPhase.L2, 7), (MeterPhase.L3, 5), (MeterPhase.Unknown, 30)), 30));
    }

    [Fact]
    public void The_list_of_metering_points_carries_the_phase()
    {
        var file = ExcelMeteringPoints.Export([new(2, "M-1", "Z13", "I1", null, null, "L2"), new(3, "M-2", "Z13", "", null, null, "")]);
        using var book = new XLWorkbook(new MemoryStream(file));
        var sheet = book.Worksheets.Single(s => s.Name == "Merna mesta");
        Assert.Equal("Faza", sheet.Cell(1, 6).GetString());
        sheet.Cell(4, 1).Value = "M-3";
        sheet.Cell(4, 2).Value = "Z13";
        sheet.Cell(4, 6).Value = "T";
        var saved = new MemoryStream();
        book.SaveAs(saved);
        saved.Position = 0;
        var (lines, messages) = ExcelMeteringPoints.Import(saved);
        Assert.Empty(messages);
        Assert.Equal(["L2", "", "L3"], lines!.Select(l => l.Phase));

        sheet.Cell(4, 6).Value = "L7";
        saved = new MemoryStream();
        book.SaveAs(saved);
        saved.Position = 0;
        var (refused, problems) = ExcelMeteringPoints.Import(saved);
        Assert.Null(refused);
        Assert.Contains(problems, p => p.Text.Contains("L7"));
    }

    [Fact]
    public async Task Meters_with_their_phases_show_the_uneven_station_and_a_crew_gets_the_order()
    {
        var app = Start();
        var host = app.Services.GetRequiredService<GridHost>();
        var engine = host.Current;
        var database = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var station = engine.Model.Buses.First(b => !b.IsSource && b.Customers > 0).Id;
        var other = engine.Model.Buses.Where(b => !b.IsSource && b.Customers > 0).Skip(1).First().Id;
        var to = engine.Snapshot.Time.Date;
        await using (var db = await database.CreateDbContextAsync())
        {
            void Point(string number, string at, string phase, double kwh)
            {
                db.MeteringPoints.Add(new() { Number = number, Station = at, LowFeeder = "I1", Phase = phase });
                for (var d = 1; d <= PhaseBalances.Days; d++) db.MeterDays.Add(new() { Number = number, Station = at, Day = to.AddDays(-d), Kwh = kwh });
            }
            string[] heavy = ["L1", "L1", "L1", "L1", "L2", "L3", "3F"];
            for (var i = 0; i < heavy.Length; i++) Point($"A-{i}", station, heavy[i], 8 + i);
            string[] even = ["L1", "L2", "L3", "L1", "L2", "L3"];
            for (var i = 0; i < even.Length; i++) Point($"B-{i}", other, even[i], 10);
            await db.SaveChangesAsync();
        }
        var guard = await WebTests.SignInAsync(app, "ana", Roles.Dispatcher);
        var orders = new WorkOrders(guard, host, engine, app.Services.GetRequiredService<WorkFeed>(), database);
        var desk = new PhaseBalanceDesk(guard, engine, new PhaseBalanceCache(database), orders);
        var view = (await desk.ViewAsync())!;
        Assert.False(view.Probe);
        Assert.Equal((13, 13, 2), (view.Points, view.WithPhase, view.Studied));
        var shown = Assert.Single(view.Stations);
        Assert.Equal(station, shown.Station.Id);
        Assert.True(shown.Study.Unbalance > PhaseBalance.High);
        Assert.NotEmpty(shown.Study.Moves);

        var sent = await desk.SendAsync(shown);
        Assert.True(sent.Ok, sent.Message);
        var again = Assert.Single((await desk.ViewAsync())!.Stations);
        Assert.NotNull(again.Sent);
        Assert.False((await desk.SendAsync(again)).Ok);
        await using (var db = await database.CreateDbContextAsync())
        {
            var order = await db.Orders.SingleAsync(o => o.Id == again.Sent);
            Assert.Equal((OrderKind.Maintenance, station), (order.Kind, order.Element));
            Assert.Contains(shown.Study.Moves[0].Number, order.Description);
        }
    }

    [Fact]
    public void Made_up_phases_of_a_simulation_lean_on_one_phase_in_some_stations_only()
    {
        var (leaning, even) = (0, 0);
        for (var s = 0; s < 40; s++)
        {
            var points = Enumerable.Range(0, 8).Select(i => ($"PROBA-Z{s}-{i}", 4.0 + (i * 7 + s) % 12)).ToList();
            var phases = PhaseBalances.ProbePhases($"Z{s}", points);
            Assert.All(phases.Values, p => Assert.InRange((int)p, 1, 3));
            var study = PhaseBalance.Study($"Z{s}", [.. points.Select(p => new PhasePoint(p.Item1, "", phases[p.Item1], p.Item2 * 30))], 30)!;
            if (study.Unbalance >= PhaseBalance.Shown) leaning++;
            else even++;
        }
        // About one station in four leans on a phase, the rest are fairly even.
        Assert.InRange(leaning, 4, 16);
        Assert.True(even >= 24, $"even {even}");
    }
}
