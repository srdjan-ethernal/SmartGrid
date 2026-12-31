using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Tests;

/// <summary>The small networks and everything around the language model that does not need it.</summary>
public class ModelTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static double Normal(Random r) => Math.Sqrt(-2 * Math.Log(1 - r.NextDouble())) * Math.Cos(2 * Math.PI * r.NextDouble());

    [Fact]
    public void Slopes_agree_with_measured_ones()
    {
        var net = NeuralNet.Create([new("conv", 2, 3, 3), new("pool", 3, 6), new("dense", 6, 4), new("dense", 4, 3)], 1);
        var random = new Random(2);
        float[] input = [.. Enumerable.Range(0, 24).Select(_ => (float)Normal(random))];
        double Loss() { var p = NeuralNet.Shares(net.Run(input)); return -Math.Log(p[1]); }
        var before = Loss();
        // A few steps on one example must make exactly its loss smaller.
        Trainer.Classify(net, [new(input, 1), new(input, 1)], 30, 0.01, 3);
        Assert.True(Loss() < before * 0.5, $"{before} -> {Loss()}");
    }

    [Fact]
    public void Saved_network_answers_the_same_and_a_damaged_one_is_refused()
    {
        var net = NeuralNet.Shipped(WaveModel.Name);
        var again = NeuralNet.Load(net.Save());
        var input = WaveModel.Input(WaveSimulator.Make(WaveKind.TreeContact, new Random(4)))!;
        Assert.Equal(WaveModel.Ask(net, input).Kind, WaveModel.Ask(again, input).Kind);
        Assert.Equal(net.Info.Version, again.Info.Version);
        Assert.Throws<FormatException>(() => NeuralNet.Load(net.Save()[..50]));
    }

    [Theory]
    [InlineData(WaveModel.Name, 0.95)]
    [InlineData(MeterModel.Name, 0.84)]
    public void Shipped_networks_know_examples_they_have_never_seen(string name, double least)
    {
        var net = NeuralNet.Shipped(name);
        var examples = name == WaveModel.Name ? WaveSimulator.Examples(600, 990_001, true) : MeterSimulator.Examples(1500, 990_002, true);
        var accuracy = Trainer.Accuracy(Trainer.Score(net, examples));
        output.WriteLine($"{name}: {accuracy:0.000}");
        Assert.InRange(accuracy, least, 1);
    }

    [Fact]
    public void Phases_may_be_wired_in_another_order()
    {
        var net = NeuralNet.Shipped(WaveModel.Name);
        var random = new Random(8);
        foreach (var kind in new[] { WaveKind.ShortCircuit, WaveKind.SelfClearing, WaveKind.BrokenConductor })
        {
            var w = WaveSimulator.Make(kind, random);
            Assert.Equal(kind, WaveModel.Ask(net, w)!.Kind);
            Assert.Equal(kind, WaveModel.Ask(net, w with { Ia = w.Ib, Ib = w.Ic, Ic = w.Ia, V = w.V is { } v ? [v[1], v[2], v[0]] : null })!.Kind);
        }
    }

    // ---- forecast ---------------------------------------------------------------------------------------

    /// <summary>People heat with electricity only in the evening, which one number for the whole day cannot say.</summary>
    private static (string Feeder, List<LoadDay> Days, Dictionary<DateOnly, double> Celsius) Evening(string id, double level, int seed, int count = 150)
    {
        var random = new Random(seed);
        var start = new DateOnly(2026, 8, 1);
        double T(DateOnly d) => 16 - 0.11 * (d.DayNumber - start.DayNumber) + 5 * Math.Sin(d.DayNumber * 0.9) + 2 * Math.Sin(d.DayNumber * 2.3);
        var days = Enumerable.Range(0, count).Select(i => start.AddDays(i)).Select(d => new LoadDay(d, [.. Enumerable.Range(0, 24).Select(h =>
        {
            var shape = 0.5 + 0.5 * Math.Sin(Math.PI * Math.Clamp(h - 4, 0, 20) / 20);
            var kind = WorkCalendar.KindOf(d) == DayKind.Working ? 1 : 0.7;
            var heat = h is >= 17 and <= 22 ? 0.07 * Math.Max(0, 14 - T(d)) : 0;
            return (double?)(level * shape * kind * (1 + heat) * (1 + 0.02 * Normal(random)));
        })])).ToList();
        return (id, days, Enumerable.Range(0, count + 8).Select(i => start.AddDays(i)).ToDictionary(d => d, T));
    }

    [Fact]
    public void Network_is_used_where_it_is_better_and_its_range_holds()
    {
        List<(string Feeder, List<LoadDay> Days, Dictionary<DateOnly, double> Celsius)> feeders = [Evening("A", 1200, 1), Evening("B", 2600, 2), Evening("C", 700, 3)];
        var rows = feeders.SelectMany(f => f.Days.Select(d => (f.Feeder, d))).ToList();
        var simple = LoadForecast.Learn(rows, feeders[0].Celsius)!;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var learned = ForecastNetwork.Learn(simple, rows, true);
        output.WriteLine($"{watch.Elapsed.TotalSeconds:0.0} s");
        foreach (var (id, f) in learned.Feeders)
            output.WriteLine($"{id}: simple {f.SimpleCheck?.Error ?? f.Check!.Error:0.0000}, network {f.NetworkCheck?.Error:0.0000}, inside {f.NetworkCheck?.Inside:0.00}, used {f.UsesNetwork}");
        Assert.All(learned.Feeders.Values, f => Assert.True(f.UsesNetwork));
        Assert.All(learned.Feeders.Values, f => Assert.True(f.NetworkCheck!.Error < f.SimpleCheck!.Error));
        Assert.InRange(learned.Feeders.Values.Average(f => f.NetworkCheck!.Inside), 0.7, 0.92);
        // Told to stay silent, it is only compared.
        Assert.All(ForecastNetwork.Learn(simple, rows, false).Feeders.Values, f => { Assert.False(f.UsesNetwork); Assert.NotNull(f.NetworkCheck); });
    }

    [Fact]
    public void Too_few_days_leave_the_simple_forecast()
    {
        var f = Evening("A", 1000, 5, ForecastNetwork.MinDays - 5);
        var rows = f.Days.Select(d => (f.Feeder, d)).ToList();
        var simple = LoadForecast.Learn(rows, f.Celsius)!;
        Assert.All(ForecastNetwork.Learn(simple, rows, true).Feeders.Values, x => Assert.False(x.UsesNetwork));
    }

    // ---- language ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Nema struje i na ulici visi žica kod broja 14", "danger", "wire_down")]
    [InlineData("Нема струје а жица лежи на путу", "danger", "wire_down")]
    [InlineData("Trafo se puši i varniči", "danger", "sparks")]
    [InlineData("There is no power and a wire is on the ground", "danger", "wire_down")]
    [InlineData("Majka je na kiseoniku, nestalo struje", "no_supply", "medical")]
    [InlineData("Svetlo treperi celo veče", "bad_voltage", "flicker")]
    [InlineData("Kada će biti očitavanje brojila?", "other", null)]
    public void Danger_is_noticed_by_words_alone(string text, string kind, string? sign)
    {
        var read = LanguageRules.Call(text);
        Assert.Equal(kind, read.Kind);
        if (sign is null) Assert.Empty(read.Signs); else Assert.Contains(sign, read.Signs);
    }

    [Fact]
    public void Danger_seen_by_either_counts()
    {
        var joined = LanguageRules.Join(new("no_supply", ["bang"]), LanguageRules.Call("prasak, a stub se nakrivio"));
        Assert.True(joined.Danger);
        Assert.Equal(["bang", "pole"], joined.Signs);
        Assert.Equal("no_supply", LanguageRules.Join(new("no_supply", []), LanguageRules.Call("treperi")).Kind);
    }

    [Theory]
    [InlineData("{\"do\":\"load\",\"place\":\"Z1\",\"when\":\"now\"}", "load", "Z1")]
    [InlineData("{\"do\":\"load\",\"place\":\"Z9\",\"when\":\"\"}", "load", "")] // nobody has written Z9
    [InlineData("{\"do\":\"delete\",\"place\":\"\",\"when\":\"\"}", null, null)]
    [InlineData("nešto drugo", null, null)]
    [InlineData("{\"do\":\"load\"}", null, null)]
    public void Answers_of_another_shape_are_refused(string json, string? what, string? place)
    {
        var read = LanguageTasks.ParseAsk(json, "Koliko sada vuče Z1?");
        Assert.Equal(what, read?.Do);
        Assert.Equal(place, read?.Place);
    }

    [Fact]
    public void Places_are_found_the_way_people_name_them()
    {
        var model = SampleGrid.Create();
        var bus = model.Buses.First(b => !b.IsSource && b.Name.Length > 6 && !b.Name.Any(char.IsDigit) && model.Buses.Count(x => x.Name == b.Name) == 1);
        Assert.Equal(bus.Id, PlaceFinder.Find(model, bus.Id.ToLowerInvariant())!.Id);
        Assert.Equal(bus.Id, PlaceFinder.Find(model, "stanica " + bus.Name.ToUpperInvariant())!.Id);
        Assert.Equal(bus.Id, PlaceFinder.Find(model, bus.Name[..^1] + "i")!.Id);
        Assert.Equal(model.Feeders[0].Id, PlaceFinder.Find(model, "izvod " + model.Feeders[0].Id)!.Feeder!.Id);
        Assert.Null(PlaceFinder.Find(model, "Beograd na vodi"));
        Assert.Null(PlaceFinder.Find(model, ""));
        // An identifier with one wrong digit is another place, not a mistake to correct.
        Assert.Null(PlaceFinder.Find(model, "TS9999"));
    }

    [Theory]
    [InlineData("last_month", "2026-11-01", "2026-12-01")]
    [InlineData("yesterday", "2026-12-30", "2026-12-31")]
    [InlineData("last_year", "2025-01-01", "2026-01-01")]
    public void Periods(string when, string from, string to)
    {
        var p = LanguageTasks.Period(when, new(2026, 12, 31, 10, 0, 0), "today");
        Assert.Equal((DateTime.Parse(from), DateTime.Parse(to)), (p.From, p.To));
    }
}
