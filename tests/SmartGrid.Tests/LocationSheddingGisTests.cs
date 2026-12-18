using System.Globalization;
using System.Text;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Tests;

public class FaultLocatorTests
{
    private static readonly GridModel Model = SampleGrid.CreateWithProtection();

    [Theory, InlineData(FaultType.ThreePhase), InlineData(FaultType.TwoPhase)]
    public void Current_of_a_fault_in_the_middle_of_a_section_finds_that_place(FaultType type)
    {
        var topology = Topology.Trace(Model, Model.NormalState());
        var sources = FaultLocator.Sources(Model);
        var sections = Model.Branches.Where(b => !b.Coupler && topology.NodeFeeder[Model.BranchNode(b.Index)] >= 0).ToList();
        Assert.NotEmpty(sections);
        foreach (var b in sections)
        {
            var feeder = topology.NodeFeeder[Model.BranchNode(b.Index)];
            var amps = FaultLocator.Current(Model, topology, sources, b.Index, type)!.Value;
            var found = FaultLocator.Locate(Model, topology, sources, feeder, amps, type, new HashSet<int>())!;
            var spot = Assert.Single(found.Spots, s => s.Branch == b.Index);
            Assert.True(spot.Exact);
            Assert.Equal(b.LengthKm / 2, spot.AlongKm, 6);
            Assert.InRange(amps, found.EndA, found.HeadA);
            // The part isolated by the system comes first.
            var isolated = FaultLocator.Locate(Model, topology, sources, feeder, amps, type, new HashSet<int> { Model.BranchNode(b.Index) })!;
            Assert.Equal(b.Index, isolated.Spots[0].Branch);
        }
    }

    [Fact]
    public void Current_that_no_place_of_the_feeder_gives_finds_nothing()
    {
        var topology = Topology.Trace(Model, Model.NormalState());
        var sources = FaultLocator.Sources(Model);
        var found = FaultLocator.Locate(Model, topology, sources, 0, 1e7, FaultType.ThreePhase, new HashSet<int>())!;
        Assert.Empty(found.Spots);
        Assert.Null(FaultLocator.Locate(Model, topology, sources, 0, 0, FaultType.ThreePhase, new HashSet<int>()));
    }
}

public class LoadSheddingTests
{
    private static readonly GridModel Model = SampleGrid.Create();

    private static (Topology Topology, double[] Kw) State()
    {
        var engine = new GridEngine(Model, DateTime.Today.AddHours(19));
        return (engine.Snapshot.Topology, engine.Snapshot.Flow.FeederKw);
    }

    [Fact]
    public void Blocks_each_give_the_asked_power_take_turns_and_never_hold_an_important_customer()
    {
        var (topology, kw) = State();
        var key = Model.Buses.First(b => !b.IsSource && topology.NodeFeeder[b.Index] >= 0);
        var kept = topology.NodeFeeder[key.Index];
        var total = Model.Feeders.Where(f => f.Index != kept).Sum(f => kw[f.Index]);
        var wanted = total / 3;
        var from = new DateTime(2026, 12, 18, 18, 0, 0);
        var plan = LoadShedding.Plan(Model, topology, kw, wanted, new HashSet<string> { key.Id }, new HashSet<int>(), from, 4, 60, _ => true);

        Assert.Null(plan.Shortfall);
        Assert.True(plan.Blocks.Count >= 2);
        Assert.All(plan.Blocks, b => Assert.True(b.Kw >= wanted));
        var feeders = plan.Blocks.SelectMany(b => b.Feeders).Select(f => f.Feeder).ToList();
        Assert.Equal(feeders.Count, feeders.Distinct().Count());
        Assert.DoesNotContain(kept, feeders);
        Assert.Contains(plan.Protected, f => f.Feeder == kept && f.KeyStations.Contains(key.Id));
        Assert.Equal(4, plan.Slots.Count);
        Assert.Equal(from, plan.Slots[0].From);
        Assert.Equal([.. Enumerable.Range(0, 4).Select(i => i % plan.Blocks.Count + 1)], plan.Slots.Select(s => s.Block));
    }

    [Fact]
    public void Too_much_asked_or_nothing_remote_is_said_plainly()
    {
        var (topology, kw) = State();
        var from = DateTime.Today;
        var all = LoadShedding.Plan(Model, topology, kw, kw.Sum() * 10, new HashSet<string>(), new HashSet<int>(), from, 2, 60, _ => true);
        Assert.NotNull(all.Shortfall);
        Assert.Single(all.Blocks);
        var manual = LoadShedding.Plan(Model, topology, kw, 100, new HashSet<string>(), new HashSet<int>(), from, 2, 60, _ => false);
        Assert.Empty(manual.Blocks);
        Assert.Equal(Model.Feeders.Count, manual.Left.Count);
        var busy = LoadShedding.Plan(Model, topology, kw, 100, new HashSet<string>(), Model.Feeders.Select(f => f.Index).ToHashSet(), from, 2, 60, _ => true);
        Assert.Empty(busy.Blocks);
    }
}

public class GisReconciliationTests
{
    private static readonly GridModel Model = SampleGrid.Create();

    /// <summary>The network as a GIS would export it.</summary>
    private static string Export(GridModel model, Func<string, string?>? name = null, Func<Bus, DiagramPoint>? place = null, Func<Branch, double?>? length = null,
        Func<Branch, (string, string)>? ends = null, IEnumerable<string>? extra = null, Func<string, bool>? skip = null)
    {
        static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);
        var features = new List<string>();
        foreach (var b in model.Buses.Where(b => !b.IsSource && skip?.Invoke(b.Id) != true))
        {
            var p = place?.Invoke(b) ?? model.MapPlace(b)!.Value;
            features.Add($$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[{{{N(p.X)}}},{{{N(p.Y)}}}]},"properties":{"vrsta":"stanica","sifra":"{{{b.Id}}}","naziv":"{{{name?.Invoke(b.Id) ?? b.Name}}}""" + "\"}}");
        }
        foreach (var b in model.Branches.Where(b => !b.Coupler && skip?.Invoke(b.Id) != true))
        {
            var line = new[] { model.MapPlace(model.Buses[b.From])!.Value }.Concat(model.RouteOf(b.Index)).Append(model.MapPlace(model.Buses[b.To])!.Value);
            var (from, to) = ends?.Invoke(b) ?? (model.Buses[b.From].Id, model.Buses[b.To].Id);
            var km = length?.Invoke(b) ?? b.LengthKm;
            features.Add($$$"""{"type":"Feature","geometry":{"type":"LineString","coordinates":[{{{string.Join(",", line.Select(p => $"[{N(p.X)},{N(p.Y)}]"))}}}]},"properties":{"vrsta":"deonica","sifra":"{{{b.Id}}}","od":"{{{from}}}","do":"{{{to}}}","duzina_km":{{{N(km)}}}""" + "}}");
        }
        foreach (var id in extra ?? []) features.Add($$$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[20.4,44.8]},"properties":{"vrsta":"stanica","sifra":"{{{id}}}""" + "\"}}");
        features.Add("""{"type":"Feature","geometry":{"type":"Point","coordinates":[20.4,44.8]},"properties":{"vrsta":"stub","sifra":"S1"}}""");
        return $$$"""{"type":"FeatureCollection","features":[{{{string.Join(",", features)}}}]}""";
    }

    private static IReadOnlyList<GisFeature> Read(string json)
    {
        var (features, problems) = GisReconciliation.Read(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        Assert.Empty(problems);
        return features;
    }

    [Fact]
    public void The_network_exported_as_it_is_has_no_differences()
    {
        var (differences, note) = GisReconciliation.Compare(Model, Read(Export(Model)));
        Assert.Empty(differences);
        Assert.Null(note);
    }

    [Fact]
    public void Names_places_and_lengths_from_the_gis_are_found_and_taken_over_the_rest_only_reported()
    {
        var station = Model.Buses.First(b => !b.IsSource);
        var section = Model.Branches.First(b => !b.Coupler);
        var rewired = Model.Branches.Last(b => !b.Coupler);
        var moved = Model.MapPlace(station)!.Value with { X = Model.MapPlace(station)!.Value.X + 0.001 };
        var json = Export(Model, name: id => id == station.Id ? "Nova škola" : null, place: b => b.Index == station.Index ? moved : Model.MapPlace(b)!.Value,
            length: b => b.Index == section.Index ? section.LengthKm + 0.5 : null, ends: b => b.Index == rewired.Index ? ("X1", "X2") : (Model.Buses[b.From].Id, Model.Buses[b.To].Id),
            extra: ["NOVA-TS"]);
        var (differences, _) = GisReconciliation.Compare(Model, Read(json));

        (GisDifferenceKind, string)[] expected = [(GisDifferenceKind.Name, station.Id), (GisDifferenceKind.Position, station.Id), (GisDifferenceKind.Length, section.Id),
            (GisDifferenceKind.Ends, rewired.Id), (GisDifferenceKind.OnlyInGis, "NOVA-TS")];
        Assert.Equal(expected.Order(), differences.Select(d => (d.Kind, d.Element)).Order());
        Assert.Equal([false, false], differences.Where(d => d.Kind is GisDifferenceKind.Ends or GisDifferenceKind.OnlyInGis).Select(d => d.CanApply));

        var next = GisReconciliation.Apply(Model, differences);
        Assert.Equal("Nova škola", next.Buses[station.Index].Name);
        Assert.Equal(section.LengthKm + 0.5, next.Branches[section.Index].LengthKm, 9);
        Assert.True(GisReconciliation.Metres(next.MapPlace(next.Buses[station.Index])!.Value, moved, true) < 0.01);
        Assert.Equal(Model.Buses[rewired.From].Id, next.Buses[next.Branches[rewired.Index].From].Id);
        Assert.Empty(GisReconciliation.Compare(next, Read(Export(next, extra: [], ends: b => (next.Buses[b.From].Id, next.Buses[b.To].Id)))).Differences);
    }

    [Fact]
    public void An_export_of_one_area_does_not_report_the_rest_of_the_network_as_missing()
    {
        var keep = Model.Buses.Where(b => !b.IsSource).Take(2).Select(b => b.Id).ToHashSet();
        var (differences, note) = GisReconciliation.Compare(Model, Read(Export(Model, skip: id => !keep.Contains(id))));
        Assert.Empty(differences);
        Assert.NotNull(note);
        var whole = Model.Buses.First(b => !b.IsSource).Id;
        var (missing, _) = GisReconciliation.Compare(Model, Read(Export(Model, skip: id => id == whole)));
        Assert.Contains(missing, d => d.Kind == GisDifferenceKind.OnlyInNetwork && d.Element == whole);
    }

    [Fact]
    public void Broken_exports_are_explained()
    {
        Assert.Equal("Datoteka nije ispravan GeoJSON.", GisReconciliation.Read(new MemoryStream("{"u8.ToArray())).Problems.Single());
        var (features, problems) = GisReconciliation.Read(new MemoryStream("""{"features":[{"properties":{"vrsta":"stanica"},"geometry":{"type":"Point","coordinates":[1,2]}}]}"""u8.ToArray()));
        Assert.Empty(features);
        Assert.Contains("nema šifru", problems.Single());
    }
}

public class PartitionTests
{
    [Fact]
    public void Months_ahead_are_added_without_touching_existing_ones()
    {
        var statements = PartitionWatch.Statements("History", new DateTime(2026, 11, 20)).ToList();
        Assert.Equal(PartitionWatch.MonthsAhead + 1, statements.Count);
        Assert.Equal("CREATE TABLE IF NOT EXISTS \"History_2026_11\" PARTITION OF \"History\" FOR VALUES FROM ('2026-11-01') TO ('2026-12-01')", statements[0]);
        Assert.Contains("\"History_2027_02\"", statements[^1]);
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Data", "Partitions.sql")));
    }
}
