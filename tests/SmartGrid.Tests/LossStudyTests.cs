using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Tests;

/// <summary>Other normally open points with lower losses: whether the savings are real and what the proposal must not spoil.</summary>
public class LossStudyTests
{
    private static readonly DateTime Noon = new(2026, 1, 15, 12, 0, 0);
    private static readonly CableType Cable = new("cable", 0.3, 0.1, 300);
    private static readonly LossOptions Any = new(LeastKwh: 1, MostChanges: 20, AllowManual: true);

    /// <summary>Two feeders that meet at E/F. The normally open point is at the far end of the first one, which carries nearly everything.</summary>
    private static GridModel Ring(bool remote = true, double km = 1, double ampacity = 300)
    {
        var cable = Cable with { AmpacityA = ampacity };
        return new GridBuilder(10).Source("S", "S", 0, 0, 40, 5).Source("T", "T", 0, 5, 40, 5)
            .Station("A", "A", 1, 1, 500, 100, LoadProfile.Residential).Station("B", "B", 2, 1, 700, 100, LoadProfile.Commercial)
            .Station("C", "C", 3, 1, 600, 100, LoadProfile.Industrial).Station("D", "D", 4, 1, 400, 100, LoadProfile.Residential)
            .Station("E", "E", 5, 1, 300, 100, LoadProfile.Residential)
            .Feeder("F1", "S", "A", km, cable, remoteTo: true).Section("A", "B", km, cable, remoteFrom: remote, remoteTo: remote).Section("B", "C", km, cable, remoteFrom: remote, remoteTo: remote)
            .Section("C", "D", km, cable, remoteFrom: remote, remoteTo: remote)
            .Feeder("F2", "T", "E", km, cable, remoteTo: true).Section("D", "E", km, cable, remoteFrom: remote, remoteTo: true, openTo: true).Build();
    }

    private static LossStudyResult Study(GridModel model, LossOptions? options = null) => new GridEngine(model, Noon, warmUp: false).StudyLosses(options ?? Any);

    /// <summary>Losses in a week, hour by hour, without anything from the study.</summary>
    private static double Week(GridModel model, bool[] closed)
    {
        var topology = Topology.Trace(model, closed);
        double sum = 0;
        for (var h = 0; h < 24; h++)
            sum += VoltageRegulator.SolveSettled(model, topology, Demand.ForecastPeak(model, Noon.Date.AddHours(h), TimeSpan.Zero), new int[model.Substations.Count]).LossesKw;
        return sum * 7; // without a forecast every day is the same
    }

    private static GridModel Scaled(GridModel m, Func<Bus, double> load) => new()
    {
        Name = m.Name, Diagram = m.Diagram, NominalKv = m.NominalKv, Buses = [.. m.Buses.Select(b => b with { PeakKw = b.PeakKw * load(b) })],
        Branches = m.Branches, Switches = m.Switches, Substations = m.Substations, Feeders = m.Feeders,
    };

    [Fact]
    public void Open_point_moves_to_the_best_of_all_places()
    {
        var model = Ring();
        var study = Study(model);
        var start = model.NormalState();
        var best = model.Switches.Where(s => s.NormallyClosed && model.FeederOfHead(s.Index) < 0).Select(s =>
        {
            var closed = (bool[])start.Clone();
            (closed[model.SwitchById("E/D").Index], closed[s.Index]) = (true, false);
            return Topology.Trace(model, closed).CustomersOut(model) > 0 ? double.PositiveInfinity : Week(model, closed);
        }).Min();

        var change = Assert.Single(study.Changes);
        Assert.Equal((model.SwitchById("E/D").Index, "F1", "F2"), (change.Close, change.From, change.To));
        Assert.True(study.Complete);
        Assert.Equal(Week(model, start), study.LossesKwh, 1e-3 * study.LossesKwh);
        Assert.Equal(best, study.LossesKwh - study.SavedKwh, 1e-3 * best);
        Assert.Equal(best, Week(model, LossStudy.Apply(model, study.Changes).NormalState()), 1e-3 * best);
        Assert.True(change.Loading < change.LoadingBefore);
        Assert.True(change.Voltage > change.VoltageBefore);
    }

    [Theory, InlineData(3), InlineData(5)]
    public void Sample_network_comes_close_to_the_best_of_all_radial_states(int seed)
    {
        // The sample has good open points already, so its demand is shuffled.
        var random = new Random(seed);
        var model = Scaled(SampleGrid.Create(), _ => 0.2 + random.NextDouble() * 0.9);
        var study = Study(model);
        var found = study.LossesKwh - study.SavedKwh;
        Assert.Equal(Week(model, LossStudy.Apply(model, study.Changes).NormalState()), found, 2e-3 * found);

        // It does not matter at which end a section is open, so one end of each is enough.
        var movable = model.Branches.Where(b => model.FeederOfHead(b.SwitchFrom) < 0 && model.FeederOfHead(b.SwitchTo) < 0).Select(b => b.SwitchFrom).ToArray();
        var all = model.Switches.Select(_ => true).ToArray();
        var open = model.Switches.Count(s => !s.NormallyClosed);
        var states = new List<bool[]>();
        Choose(0, open);
        var best = states.AsParallel().Min(s => Week(model, s));
        Assert.True(states.Count > 100);
        Assert.InRange(found, best * 0.999, best * 1.02);

        void Choose(int from, int left)
        {
            if (left == 0)
            {
                var topology = Topology.Trace(model, all);
                if (topology.IsRadial && topology.CustomersOut(model) == 0) states.Add((bool[])all.Clone());
                return;
            }
            for (var i = from; i <= movable.Length - left; i++)
            {
                all[movable[i]] = false;
                Choose(i + 1, left - 1);
                all[movable[i]] = true;
            }
        }
    }

    [Fact]
    public void Remote_open_point_is_not_exchanged_for_a_manual_one_unless_allowed()
    {
        var model = Ring(remote: false);
        Assert.Empty(Study(model, Any with { AllowManual = false }).Changes);
        Assert.NotEmpty(Study(model).Changes);
    }

    [Fact]
    public void Small_savings_and_too_many_changes_are_left_out()
    {
        var model = Ring();
        var saved = Study(model).SavedKwh;
        Assert.Empty(Study(model, Any with { LeastKwh = saved + 1 }).Changes);
        var stopped = Study(model, Any with { MostChanges = 0 });
        Assert.Empty(stopped.Changes);
        Assert.False(stopped.Complete);
    }

    [Fact]
    public void Feeder_is_not_filled_for_the_sake_of_losses()
    {
        // The second feeder has much thicker cable that may carry little, so losses alone would send it nearly everything.
        GridModel Net(double ampacity)
        {
            var (thin, thick) = (Cable with { ROhmPerKm = 1 }, Cable with { Name = "thick", ROhmPerKm = 0.05, AmpacityA = ampacity });
            return new GridBuilder(10).Source("S", "S", 0, 0, 40, 5)
                .Station("A", "A", 1, 1, 800, 10, LoadProfile.Residential).Station("B", "B", 2, 1, 800, 10, LoadProfile.Residential)
                .Station("C", "C", 1, 2, 800, 10, LoadProfile.Residential)
                .Feeder("F1", "S", "A", 1, thin, remoteTo: true).Section("A", "B", 1, thick, remoteFrom: true, remoteTo: true)
                .Feeder("F2", "S", "C", 1, thick, remoteTo: true).Section("B", "C", 1, thick, remoteFrom: true, remoteTo: true, openFrom: true).Build();
        }
        Assert.Equal(2, Study(Net(300)).Changes.Single().Stations);
        var tight = Study(Net(135));
        Assert.Equal(1, tight.Changes.Single().Stations);
        Assert.InRange(tight.Changes[0].Loading, 50, LossStudy.MaxLoadingPercent);
        Assert.True(tight.Refused > 0);
    }

    [Theory, InlineData(2), InlineData(13)]
    public void Reserve_after_a_fault_is_what_the_engine_really_does(int seed)
    {
        var random = new Random(seed);
        var model = Scaled(SampleGrid.Create(), _ => 0.6 + random.NextDouble() * 0.9);
        foreach (var manual in new[] { false, true })
        {
            var change = Assert.Single(Study(model, Any with { AllowManual = manual }).Changes);
            var after = LossStudy.Apply(model, [change]);
            string[] feeders = [change.From, change.To];
            Assert.Equal((change.WaitingBefore, change.Waiting), (feeders.Max(f => Waiting(model, f)), feeders.Max(f => Waiting(after, f))));
            // A manual open point saves more, but somebody has to go there after a fault. That has to be seen before it is accepted.
            Assert.Equal(manual, change.Waiting > change.WaitingBefore);
        }

        static int Waiting(GridModel model, string feeder)
        {
            var engine = new GridEngine(model, Noon.Date.AddHours(16), warmUp: false);
            Assert.True(engine.InjectFault(model.Switches[model.Feeders.First(x => x.Id == feeder).HeadSwitch].Branch, "test").Ok);
            engine.Advance(TimeSpan.FromMinutes(5));
            return engine.Snapshot.CustomersOut;
        }
    }

    [Fact]
    public void Study_changes_nothing_and_its_network_goes_through_a_file()
    {
        var model = Ring();
        var engine = new GridEngine(model, Noon, warmUp: false);
        var study = engine.StudyLosses(Any);
        Assert.True(engine.Snapshot.IsNormalState);
        Assert.Empty(engine.Snapshot.Plans);

        var proposed = LossStudy.Apply(model, study.Changes);
        string Id(int sw) => model.Switches[sw].Id;
        var (close, open) = (Id(study.Changes[0].Close), Id(study.Changes[0].Open));
        Assert.Equal(proposed.NormalState(), LossStudy.Apply(model, [close], [open])!.NormalState());
        // The address of the file can be written by anybody.
        Assert.Null(LossStudy.Apply(model, [], []));
        Assert.Null(LossStudy.Apply(model, [close], []));
        Assert.Null(LossStudy.Apply(model, [close], ["unknown"]));
        Assert.Null(LossStudy.Apply(model, [close], [close]));
        Assert.Null(LossStudy.Apply(model, [Id(0)], [open]));

        var read = ExcelNetwork.Import(new MemoryStream(ExcelNetwork.Export(proposed)), "x").Model!;
        Assert.Equal(proposed.NormalState(), read.NormalState());
        Assert.NotEqual(model.NormalState(), proposed.NormalState());
        var comparison = NetworkComparison.Create(model, proposed);
        Assert.Equal(new[] { study.Changes[0].Close, study.Changes[0].Open }.Select(s => model.Switches[s].Id).Order(),
            comparison.Changes.Where(c => c.Id.Contains('/')).Select(c => c.Id).Order());
    }

    [Fact]
    public void Large_network_takes_seconds()
    {
        var model = LargeGrid.Create();
        var time = System.Diagnostics.Stopwatch.StartNew();
        var study = Study(model, new(LeastKwh: 10, MostChanges: 3));
        Assert.Equal(3, study.Changes.Count);
        var after = LossStudy.Apply(model, study.Changes);
        Assert.Equal(study.SavedKwh, Week(model, model.NormalState()) - Week(after, after.NormalState()), 0.02 * study.SavedKwh);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(60), $"{time.Elapsed}");
    }
}
