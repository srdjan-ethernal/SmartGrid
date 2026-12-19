using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public class FaultLearningTests
{
    private static readonly GridModel Model = SampleGrid.Create();

    /// <summary>A finding on a section, the fault being <paramref name="ratio"/> times as far from the substation as calculated.</summary>
    private static FoundFault Found(string section, double computedKm, double ratio)
    {
        var branch = Model.Branches.First(b => b.Id == section);
        var from = Model.Buses[branch.From].Id;
        var km = FaultLearning.DistanceFromSubstation(Model, Topology.Trace(Model, Model.NormalState()))[branch.From];
        return new(section, from, computedKm, (km + computedKm) * ratio - km);
    }

    [Fact]
    public void Findings_on_a_feeder_correct_it_and_a_section_far_off_is_suspected()
    {
        var learned = FaultLearning.Learn(Model,
        [
            Found("Z11-Z12", 0.2, 1.1), Found("Z12-Z13", 0.1, 1.1), Found("Z13-Z14", 0.2, 1.1), Found("Z14-Z15", 0.1, 1.1),
            // This one twice, much farther than the rest of the feeder: its length in GIS is probably wrong.
            Found("Z16-Z17", 0.1, 1.5), Found("Z16-Z17", 0.2, 1.5),
        ]);
        var feeder = Model.Branches.First(b => b.Id == "Z11-Z12");
        var z1 = Topology.Trace(Model, Model.NormalState()).NodeFeeder[Model.BranchNode(feeder.Index)];
        Assert.Equal(6, learned.Used);
        Assert.Equal(1.1, learned.Factors[z1], 3);
        var suspect = Assert.Single(learned.Suspects);
        Assert.Equal("Z16-Z17", suspect.Section);
        Assert.True(suspect.ErrorPercent > 20);
        Assert.Contains("dalje", suspect.Text);
        // The other feeder has no findings of its own, so it takes the correction of the whole network.
        Assert.All(learned.Factors, f => Assert.True(f.Value > 1));
    }

    [Fact]
    public void Too_few_findings_change_nothing_and_a_correction_is_limited()
    {
        Assert.All(FaultLearning.Learn(Model, [Found("Z11-Z12", 0.2, 1.2), Found("Z12-Z13", 0.1, 1.2)]).Factors, f => Assert.Equal(1, f.Value));
        var wild = FaultLearning.Learn(Model, [Found("Z11-Z12", 0.2, 3), Found("Z12-Z13", 0.1, 3), Found("Z13-Z14", 0.2, 3)]);
        Assert.All(wild.Factors, f => Assert.Equal(1 + FaultLearning.MostCorrection, f.Value, 6));
    }

    [Fact]
    public void A_corrected_feeder_puts_the_fault_farther_for_the_same_current()
    {
        var engine = new GridEngine(Model, new DateTime(2026, 12, 19, 10, 0, 0), warmUp: false);
        var feeder = Topology.Trace(Model, Model.NormalState()).NodeFeeder[Model.BranchNode(Model.Branches.First(b => b.Id == "Z11-Z12").Index)];
        Assert.True(engine.InjectFault(Model.Branches.First(b => b.Id == "Z13-Z14").Index, "test").Ok);
        var amps = engine.SimulatedFaultCurrent(Assert.Single(engine.Snapshot.Faults), FaultType.ThreePhase)!.Value;
        var before = engine.LocateFault(feeder, amps, FaultType.ThreePhase);
        engine.SetLocationFactors(new Dictionary<int, double> { [feeder] = 1.2 });
        var after = engine.LocateFault(feeder, amps, FaultType.ThreePhase);
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.NotEmpty(before.Spots);
        Assert.True(after.Spots.Max(s => s.DistanceKm) > before.Spots.Max(s => s.DistanceKm));
        Assert.Equal(1.2, engine.LocationFactor(feeder));
    }
}

public class TransformerDataTests : AppTest
{
    [Fact]
    public void A_transformer_with_a_smaller_rise_of_the_oil_carries_more()
    {
        var usual = TransformerAgeing.Allowed(70, 0.8, 2);
        var cool = TransformerAgeing.Allowed(70, 0.8, 2, TransformerThermal.Power with { OilRise = 40, HotSpotGradient = 18, Known = true });
        Assert.True(cool > usual);
        Assert.True(TransformerAgeing.HotSpot(80, 1, TransformerThermal.Distribution with { HotSpotGradient = 15 }) < TransformerAgeing.HotSpot(80, 1));
        Assert.Null(TransformerThermal.Distribution.Problem());
        Assert.NotNull((TransformerThermal.Distribution with { OilRise = 150 }).Problem());
    }

    [Fact]
    public void The_data_go_through_Excel_and_wrong_values_are_refused()
    {
        var file = ExcelTransformers.Export([new(0, "Z12", 400, 50, 6.5, 0.8, 1.6, 21, 2.8, "IZV-17/2019")]);
        var (lines, messages) = ExcelTransformers.Import(new MemoryStream(file));
        Assert.Empty(messages);
        var line = Assert.Single(lines!);
        Assert.Equal(("Z12", 400.0, 50.0, 21.0, "IZV-17/2019"), (line.Station, line.RatedKva!.Value, line.OilRise, line.HotSpotGradient, line.Report));

        using var book = new XLWorkbook(new MemoryStream(file));
        book.Worksheet("Transformatori").Cell(2, 3).Value = Blank.Value;
        using var broken = new MemoryStream();
        book.SaveAs(broken);
        broken.Position = 0;
        var (none, errors) = ExcelTransformers.Import(broken);
        Assert.Null(none);
        Assert.Contains(errors, e => e.Text.Contains("nedostaje"));
    }

    [Fact]
    public async Task Saved_data_reach_the_engine_and_change_the_outlook()
    {
        var app = Start();
        var guard = await WebTests.SignInAsync(app, "ana", Web.Security.Roles.Dispatcher);
        var host = app.Services.GetRequiredService<GridHost>();
        var factory = app.Services.GetRequiredService<IDbContextFactory<DmsDb>>();
        var desk = new TransformerDesk(guard, host, factory);
        Assert.False((await desk.SaveAsync(new(0, "NEMA", null, 50, 6, 0.8, 1.6, 22, 2.5))).Ok);
        Assert.False((await desk.SaveAsync(new(0, "Z12", null, 50, 6, 0.8, 9, 22, 2.5))).Ok);
        Assert.True((await desk.SaveAsync(new(0, "Z12", 250, 45, 6, 0.8, 1.6, 18, 2.5, "IZV-1"))).Ok);
        Assert.True((await desk.SaveAsync(new(0, "Z12", 250, 46, 6, 0.8, 1.6, 18, 2.5, "IZV-1"))).Ok);
        var view = await desk.ViewAsync();
        var row = Assert.Single(view!.Rows);
        Assert.Equal(46, row.OilRise);

        await using var db = await factory.CreateDbContextAsync();
        var data = await TransformerDesk.ThermalAsync(db, host.Current.Model, host.Current.Scope);
        var z12 = host.Current.Model.Buses.First(b => b.Id == "Z12").Index;
        Assert.True(data[z12].Known);
        host.Current.SetTransformerData(data);
        Assert.Equal(46, host.Current.ThermalOf(z12, TransformerThermal.Distribution).OilRise);

        Assert.True((await desk.RemoveAsync(row.Id)).Ok);
        Assert.Empty((await desk.ViewAsync())!.Rows);
    }
}

public class StationTransformerTests
{
    [Fact]
    public void A_hot_station_transformer_is_warned_of_once_for_all_and_the_rating_is_estimated_when_unknown()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new DateTime(2026, 12, 18, 15, 0, 0), warmUp: false);
        var stations = model.Buses.Where(b => !b.IsSource && b.PeakKw > 0 && !model.Substations.Any(s => s.Bus == b.Index)).Take(3).ToList();
        Assert.Equal(3, stations.Count);
        var kva = TransformerDesk.EstimateKva(stations[0]);
        Assert.Contains(kva, TransformerDesk.UsualKva);
        Assert.True(kva * 0.8 * stations[0].PowerFactor >= stations[0].PeakKw || kva == TransformerDesk.UsualKva[^1]);

        // Two hot ones on a small transformer, one cool.
        engine.SetStationTransformers(new Dictionary<int, StationTransformer>
        {
            [stations[0].Index] = new(104, stations[0].PeakKw / stations[0].PowerFactor * 0.9, true),
            [stations[1].Index] = new(104, stations[1].PeakKw / stations[1].PowerFactor * 0.9, false),
            [stations[2].Index] = new(30, 2500, false),
        });
        Assert.Equal(3, engine.StationOutlooks.Count);
        Assert.NotNull(engine.StationOutlooks[0].Outlook.Over);
        Assert.Null(engine.StationOutlooks[^1].Outlook.Over);
        var alarm = Assert.Single(engine.Snapshot.Alarms, a => a.Active && a.Text.StartsWith("Transformatori u trafostanicama"));
        Assert.Contains("2 po prognozi", alarm.Text);

        engine.SetStationTransformers(new Dictionary<int, StationTransformer> { [stations[2].Index] = new(30, 2500, false) });
        Assert.DoesNotContain(engine.Snapshot.Alarms, a => a.Active && a.Text.StartsWith("Transformatori u trafostanicama"));
    }
}
