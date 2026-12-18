using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Web;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public sealed class FaultHistoryTests : AppTest
{
    [Fact]
    public async Task Faults_of_a_period_are_placed_where_they_happened()
    {
        var app = Start();
        var engine = app.Services.GetRequiredService<GridHost>().Current;
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        OutageRow Outage(DateTime at, OutageCause cause = OutageCause.Equipment, string? section = "Z12-Z13", OutageOrigin origin = OutageOrigin.Trip) =>
            new() { Key = Guid.NewGuid(), Scope = scope, Origin = origin, Device = "TSZ/Z11", Feeder = "Z1", Section = section, Cause = cause, StartedAt = at, EndedAt = at.AddHours(1) };

        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<DmsDb>>().CreateDbContextAsync())
        {
            var elsewhere = Outage(now.AddDays(-3));
            elsewhere.Scope = "druga oblast";
            var low = Outage(now.AddDays(-5), OutageCause.Unknown, null, OutageOrigin.Reported);
            low.Stations = [new() { Station = "Z14", Name = "Z14", Customers = 40, From = now.AddDays(-5), To = now.AddDays(-5).AddHours(1) }];
            db.Outages.AddRange(
                Outage(now.AddDays(-10)), Outage(now.AddDays(-100), OutageCause.Weather), Outage(now.AddDays(-200), OutageCause.Vegetation),
                Outage(now.AddDays(-30), section: "I12-I13"),
                low,
                Outage(now.AddDays(-20), section: null), // the faulty section was never found
                Outage(now.AddDays(-15), OutageCause.Planned), // planned work is not a fault
                Outage(now.AddYears(-2)), // before the period
                elsewhere);
            await db.SaveChangesAsync();
        }

        var (from, to) = (now.AddYears(-1), now);
        var faults = await app.Services.GetRequiredService<OutageReports>().FaultsAsync(scope, from, to);
        var marks = FaultMarks.Create(engine.Model, faults, from, to);

        Assert.Equal((6, 1), (marks.Total, marks.Unplaced));
        Assert.Equal(["Z12-Z13", "Z14", "I12-I13"], marks.Places.Select(p => p.Element.Id));
        var worst = marks.Places[0];
        Assert.Equal((3, 3), (worst.Count, worst.Step));
        Assert.Equal(now.AddDays(-10), worst.Last.StartedAt);
        Assert.Equal(engine.Model.Map!.At(engine.Model, worst.Element), worst.At);
        Assert.Same(worst, marks.Of(ElementKind.Section, worst.Element.Index));
        Assert.Equal(ElementKind.Station, marks.Places[1].Element.Kind);
        Assert.Contains("3 kvara", MapView.FaultLabel(worst));

        // Three years hold the older one too.
        Assert.Equal(7, (await app.Services.GetRequiredService<OutageReports>().FaultsAsync(scope, now.AddYears(-3), now)).Count);
    }
}
