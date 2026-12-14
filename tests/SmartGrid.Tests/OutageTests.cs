using System.Text.Json;
using SmartGrid.Core;

namespace SmartGrid.Tests;

public class OutageTests
{
    private static readonly GridModel Model = SampleGrid.Create();
    private static readonly DateTime Evening = new(2026, 1, 15, 17, 0, 0);

    private static GridEngine Start() => new(SampleGrid.Create(), Evening, warmUp: false);
    private static int Sw(string id) => Model.SwitchById(id).Index;

    /// <summary>Plays the database: keeps the latest version of every outage.</summary>
    private sealed class Archive
    {
        public Dictionary<Guid, Outage> Outages { get; } = [];
        public EngineState Save(GridEngine engine)
        {
            var batch = engine.PrepareSave();
            foreach (var o in batch.Outages) Outages[o.Id] = o;
            engine.ConfirmSaved(batch);
            return batch.State;
        }
    }

    [Fact]
    public void A_fault_is_one_outage_from_the_trip_to_the_last_restored_station()
    {
        var engine = Start();
        var archive = new Archive();
        engine.InjectFault(Model.BranchById("Z12-Z13").Index, "test");
        var outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal((OutageOrigin.Trip, Evening), (outage.Origin, outage.StartedAt));
        Assert.Equal(engine.Snapshot.CustomersOut, outage.CustomersOut);
        Assert.NotEqual("", outage.Feeder);

        engine.Advance(TimeSpan.FromMinutes(50)); // remote restoration done, fault located
        outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal("Z12-Z13", outage.Section);
        Assert.Equal(655, outage.CustomersOut);
        Assert.Contains(outage.Stations, s => s.To is not null);

        Assert.True(engine.ApprovePlan(engine.Snapshot.Plan!.Id, "test").Ok);
        engine.Advance(TimeSpan.FromHours(1));
        outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal(outage.Stations.Max(s => s.To), outage.EndedAt);
        Assert.Null(outage.RepairedAt);

        engine.Advance(GridEngine.RepairTime);
        Assert.Empty(engine.Snapshot.Outages);
        archive.Save(engine);
        var kept = Assert.Single(archive.Outages.Values);
        Assert.Equal(outage.EndedAt, kept.EndedAt); // the repair does not move the end
        Assert.NotNull(kept.RepairedAt);
        Assert.True(kept.EnergyKwh > 0);
    }

    [Fact]
    public void Opening_a_switch_is_recorded_with_the_switch_that_caused_it()
    {
        var engine = Start();
        engine.Operate(Sw("Z13/Z16"), false, "test");
        var outage = Assert.Single(engine.Snapshot.Outages);
        Assert.Equal((OutageOrigin.Switching, "Z13/Z16", 0), (outage.Origin, outage.Device, outage.FaultId));
        engine.Advance(TimeSpan.FromMinutes(2));
        engine.Operate(Sw("Z13/Z16"), true, "test");
        Assert.Empty(engine.Snapshot.Outages);
        Assert.Equal(Evening.AddMinutes(2), Assert.Single(engine.PrepareSave().Outages).EndedAt);
    }

    /// <summary>Two independent ways of counting the same thing must agree, whatever happens in the grid.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public void Records_agree_with_the_engine_after_random_work(int seed)
    {
        var random = new Random(seed);
        var engine = Start();
        var archive = new Archive();
        for (var i = 0; i < 250; i++)
        {
            switch (random.Next(8))
            {
                case 0: engine.InjectFault(random.Next(Model.Branches.Count), "test"); break;
                case 1 or 2 or 3: engine.Operate(random.Next(Model.Switches.Count), random.Next(2) == 0, "test"); break;
                case 4 when engine.Snapshot.Plan is { Status: PlanStatus.Proposed } plan: engine.ApprovePlan(plan.Id, "test"); break;
                case 5:
                    var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(archive.Save(engine)))!;
                    engine = GridEngine.Restore(SampleGrid.Create(), state, engine.Snapshot.History, engine.Snapshot.Events);
                    break;
                default: engine.Advance(TimeSpan.FromMinutes(random.Next(1, 40))); break;
            }
            var s = engine.Snapshot;
            Assert.Equal(s.CustomersOut, s.Outages.Sum(o => o.CustomersOut));
            Assert.Equal(s.Outages.Count, s.Outages.DistinctBy(o => o.Id).Count());
        }
        archive.Save(engine);
        var snapshot = engine.Snapshot;
        foreach (var o in snapshot.Outages) archive.Outages[o.Id] = o;
        var outages = archive.Outages.Values;
        Assert.True(outages.Count > 5);
        Assert.Equal(snapshot.Outages.Count(o => o.EndedAt is null), outages.Count(o => o.EndedAt is null));

        var figures = OutageStatistics.Compute(outages.SelectMany(o => o.Stations), Model.TotalCustomers, snapshot.Time, outages.Sum(o => o.EnergyKwh));
        Assert.Equal(snapshot.Reliability.SustainedInterruptions, figures.SustainedInterruptions);
        Assert.Equal(snapshot.Reliability.MomentaryInterruptions, figures.MomentaryInterruptions);
        Assert.Equal(snapshot.Reliability.CustomerMinutes, figures.CustomerMinutes, 3);
        Assert.Equal(snapshot.Reliability.EnergyNotSuppliedKwh, figures.EnergyNotSuppliedKwh, 3);
    }

    [Fact]
    public void A_state_saved_before_outages_were_recorded_still_loads()
    {
        var engine = Start();
        engine.Operate(Sw("Z13/Z16"), false, "test");
        engine.Advance(TimeSpan.FromMinutes(10));
        var state = engine.PrepareSave().State with { Outages = null, TagOrders = null };
        var restored = GridEngine.Restore(SampleGrid.Create(), state, [], []);
        var outage = Assert.Single(restored.Snapshot.Outages);
        Assert.Equal(Evening, outage.StartedAt);
        Assert.Equal(engine.Snapshot.CustomersOut, outage.CustomersOut);
    }

    [Fact]
    public void A_corrected_network_continues_the_same_outage()
    {
        var engine = Start();
        engine.Operate(Sw("Z13/Z16"), false, "test");
        var before = Assert.Single(engine.Snapshot.Outages);
        engine.Retire();
        var next = JsonSerializer.Deserialize<GridModel>(JsonSerializer.Serialize(SampleGrid.Create()))!;
        next = new GridModel
        {
            Name = "Nova", NominalKv = next.NominalKv, Branches = next.Branches, Switches = next.Switches, Substations = next.Substations, Feeders = next.Feeders,
            Buses = [.. next.Buses.Select(b => b.Index == 5 ? b with { PeakKw = b.PeakKw + 10 } : b)],
        };
        var taken = engine.ContinueWith(next, "test");
        var after = Assert.Single(taken.Snapshot.Outages);
        Assert.Equal((before.Id, before.StartedAt, before.CustomersOut), (after.Id, after.StartedAt, after.CustomersOut));
        Assert.Equal("sim:Nova", taken.Scope);
    }

    // ---- calls -------------------------------------------------------------------------------

    private static IReadOnlyList<CallCluster> Suspect(params (string Station, int Calls)[] calls) =>
        CallAnalysis.Suspect(Model, Start().Snapshot.Topology, calls.ToDictionary(c => Model.Buses.Single(b => b.Id == c.Station).Index, c => c.Calls));

    [Fact]
    public void One_call_means_nothing_but_several_from_one_station_do()
    {
        Assert.Empty(Suspect(("Z14", 1)));
        var cluster = Assert.Single(Suspect(("Z14", 3)));
        Assert.Equal((-1, 1), (cluster.Switch, cluster.StationsBehind));
    }

    [Fact]
    public void Calls_from_two_stations_point_to_the_last_switch_they_share()
    {
        var topology = Start().Snapshot.Topology;
        var cluster = Assert.Single(Suspect(("Z13", 1), ("Z14", 1)));
        foreach (var station in cluster.Stations) Assert.Contains(cluster.Switch, topology.PathToSource(Model, station));
        var closed = Model.NormalState();
        closed[cluster.Switch] = false;
        var after = Topology.Trace(Model, closed);
        Assert.Equal(Model.Buses.Count(b => !after.IsLive(b.Index)), cluster.StationsBehind);
        Assert.Equal(after.CustomersOut(Model), cluster.CustomersBehind);
    }

    // ---- places of work ----------------------------------------------------------------------

    [Fact]
    public void Every_place_can_be_found_and_separated()
    {
        Assert.Null(GridElement.Find(Model, "nema"));
        Assert.Null(GridElement.Find(Model, " "));
        foreach (var id in Model.Branches.Select(b => b.Id).Concat(Model.Buses.Where(b => !b.IsSource).Select(b => b.Id)).Concat(Model.Switches.Where(s => s.IsOperable).Select(s => s.Id)))
        {
            var element = GridElement.Find(Model, id.ToLowerInvariant())!;
            Assert.Equal(id, element.Id);
            // With the boundary open nothing from outside reaches the place of work, however the rest is switched.
            var closed = Model.Switches.Select(s => true).ToArray();
            foreach (var sw in element.Boundary(Model)) closed[sw] = false;
            var reached = Topology.Flood(Model, closed, Model.Substations.Select(s => s.Bus));
            if (!element.Nodes(Model).Any(n => Model.Substations.Any(s => s.Bus == n))) Assert.False(reached.Overlaps(element.Nodes(Model)), id);
        }
    }

    [Fact]
    public void Work_begins_only_when_the_place_is_open_banned_and_dead()
    {
        var engine = Start();
        var element = GridElement.Find(Model, "Z13-Z14")!;
        var boundary = element.Boundary(Model);
        Assert.Contains("uključen", engine.WorkObstacle(element, 7));
        Assert.False(engine.Secure(boundary, 7, "Nalog 7", "test").Ok); // still closed
        Assert.All(engine.Snapshot.Tags, Assert.Null);

        foreach (var sw in boundary) engine.Operate(sw, false, "test");
        engine.Advance(TimeSpan.FromHours(1)); // a crew may have to do it by hand
        Assert.Contains("zabrana", engine.WorkObstacle(element, 7));
        Assert.True(engine.Secure(boundary, 7, "Nalog 7", "test").Ok);
        Assert.Null(engine.WorkObstacle(element, 7));
        Assert.NotNull(engine.WorkObstacle(element, 8)); // the ban protects only the crew it was made for
        Assert.False(engine.Secure(boundary, 8, "Nalog 8", "test").Ok);

        // Nobody can remove or pass the ban except the order.
        Assert.False(engine.SetTag(boundary[0], null, "test").Ok);
        Assert.False(engine.SetTag(boundary[0], "drugo", "test").Ok);
        Assert.False(engine.Operate(boundary[0], true, "test").Ok);
        var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(engine.PrepareSave().State))!;
        engine = GridEngine.Restore(SampleGrid.Create(), state, [], []);
        Assert.False(engine.SetTag(boundary[0], null, "test").Ok);
        engine.Release(8, "test");
        Assert.Null(engine.WorkObstacle(element, 7));

        Assert.True(engine.Release(7, "test").Ok);
        Assert.All(engine.Snapshot.Tags, Assert.Null);
        Assert.True(engine.Operate(boundary[0], true, "test").Ok);
    }

    [Fact]
    public void An_order_never_lifts_a_ban_made_by_a_dispatcher()
    {
        var engine = Start();
        engine.SetTag(Sw("Z13/Z14"), "Radovi", "test");
        Assert.False(engine.Release(0, "test").Ok);
        engine.Release(1, "test");
        Assert.Equal("Radovi", engine.Snapshot.Tags[Sw("Z13/Z14")]);
    }
}
