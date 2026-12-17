using System.Text.Json;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;

namespace SmartGrid.Tests;

/// <summary>Demand learned from measurements and what plans do with it.</summary>
[Collection(RealTime.Name)]
public class LoadForecastTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateOnly Start = new(2026, 9, 1);

    /// <summary>A day of a feeder whose rules are known: people rest at weekends and heat below 16 °C.</summary>
    private static double Truth(DateOnly day, int hour, double celsius, double level = 1000, double heating = 0.03)
    {
        var shape = 0.5 + 0.5 * Math.Sin(Math.PI * Math.Clamp(hour - 4, 0, 20) / 20);
        var kind = WorkCalendar.KindOf(day) switch { DayKind.Working => 1, DayKind.Saturday => 0.8, _ => 0.6 };
        return level * shape * kind * (1 + heating * Math.Max(0, 16 - celsius));
    }

    private static double Celsius(DateOnly day) => 18 - 0.15 * (day.DayNumber - Start.DayNumber) + 4 * Math.Sin(day.DayNumber * 1.7);

    internal static List<LoadDay> Days(int count, double level = 1000, double noise = 0.02, int seed = 1, DateOnly? from = null, double heating = 0.03)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(i => (from ?? Start).AddDays(i)).Select(d => new LoadDay(d,
            [.. Enumerable.Range(0, 24).Select(h => (double?)(Truth(d, h, Celsius(d), level, heating) * (1 + (random.NextDouble() - 0.5) * 2 * noise)))]))];
    }

    private static Dictionary<DateOnly, double> Temperatures(int count) => Enumerable.Range(0, count).Select(i => Start.AddDays(i)).ToDictionary(d => d, Celsius);

    [Theory]
    [InlineData("2026-12-16", DayKind.Working)]
    [InlineData("2026-12-19", DayKind.Saturday)]
    [InlineData("2026-12-20", DayKind.Holiday)]
    [InlineData("2027-01-01", DayKind.Holiday)]
    [InlineData("2027-01-02", DayKind.Holiday)] // a Saturday, but also New Year
    [InlineData("2027-01-07", DayKind.Holiday)]
    [InlineData("2026-02-17", DayKind.Holiday)] // 15 February 2026 was a Sunday
    [InlineData("2026-02-18", DayKind.Working)]
    [InlineData("2023-01-03", DayKind.Holiday)] // 1 January 2023 was a Sunday
    [InlineData("2024-01-08", DayKind.Working)] // Christmas 2024 was a Sunday, which changes nothing
    [InlineData("2026-04-10", DayKind.Holiday)] // Good Friday
    [InlineData("2026-04-13", DayKind.Holiday)] // Easter Monday
    [InlineData("2026-04-14", DayKind.Working)]
    [InlineData("2018-11-12", DayKind.Holiday)] // 11 November 2018 was a Sunday
    public void Holidays_follow_the_law(string day, DayKind kind) => Assert.Equal(kind, WorkCalendar.KindOf(DateOnly.Parse(day)));

    [Theory]
    [InlineData(2023, 4, 16)]
    [InlineData(2024, 5, 5)]
    [InlineData(2025, 4, 20)]
    [InlineData(2026, 4, 12)]
    [InlineData(2027, 5, 2)]
    public void Orthodox_Easter(int year, int month, int day) => Assert.Equal(new DateOnly(year, month, day), WorkCalendar.Easter(year));

    [Fact]
    public void Kinds_of_days_and_the_influence_of_cold_are_found()
    {
        var forecast = FeederForecast.Learn(Days(90), Temperatures(110))!;
        Assert.True(forecast.Usable);
        Assert.Equal(90, forecast.Days);
        Assert.InRange(forecast.Heating, 0.02, 0.04);
        Assert.Equal(0, forecast.Cooling); // there was no hot day to learn from
        Assert.InRange(forecast.Check!.Error, 0.001, 0.04);
        Assert.True(forecast.Check.LastWeek > forecast.Check.Error);

        var temperatures = Temperatures(110);
        for (var i = 90; i < 97; i++)
            for (var h = 0; h < 24; h++)
                Assert.InRange(forecast.HourKw(Start.AddDays(i), h, temperatures) / Truth(Start.AddDays(i), h, Celsius(Start.AddDays(i))), 0.93, 1.07);
        // Ten degrees less means more demand, also for a day nobody has measured.
        var day = Start.AddDays(92);
        Assert.True(forecast.HourKw(day, 18, new Dictionary<DateOnly, double> { [day] = -5 }) > 1.2 * forecast.HourKw(day, 18, new Dictionary<DateOnly, double> { [day] = 5 }));
    }

    [Fact]
    public void Without_temperatures_the_last_days_decide()
    {
        var forecast = FeederForecast.Learn(Days(60, heating: 0), new Dictionary<DateOnly, double>())!;
        Assert.Equal((0, 0), (forecast.Heating, forecast.Cooling));
        Assert.True(forecast.Usable);
        // A new customer moves the level, and the forecast follows within a few weeks.
        List<LoadDay> grown = [.. Days(60, heating: 0), .. Days(30, level: 1500, heating: 0, from: Start.AddDays(60))];
        var later = FeederForecast.Learn(grown, new Dictionary<DateOnly, double>())!;
        var monday = Start.AddDays(90);
        while (monday.DayOfWeek != DayOfWeek.Monday || WorkCalendar.KindOf(monday) != DayKind.Working) monday = monday.AddDays(1);
        Assert.InRange(later.HourKw(monday, 12, new Dictionary<DateOnly, double>()) / Truth(monday, 12, 20, 1500), 0.88, 1.02);
    }

    [Fact]
    public void Too_few_days_or_too_large_a_miss_are_not_used()
    {
        Assert.Null(FeederForecast.Learn([], Temperatures(1)));
        Assert.Null(FeederForecast.Learn([new(Start, [.. Enumerable.Range(0, 24).Select(h => h < 19 ? 100.0 : (double?)null)])], Temperatures(1)));
        Assert.False(FeederForecast.Learn(Days(13), Temperatures(30))!.Usable);
        Assert.False(FeederForecast.Learn(Days(20), Temperatures(30))!.Usable); // only 6 days could be checked
        Assert.True(FeederForecast.Learn(Days(21), Temperatures(30))!.Usable);
        var wild = FeederForecast.Learn(Days(60, noise: 0.9), Temperatures(70))!;
        Assert.True(wild.Check!.Error > FeederForecast.MaxError);
        Assert.False(wild.Usable);
        // A feeder that nobody uses has nothing to be compared with.
        Assert.False(FeederForecast.Learn(Days(60, level: 0), Temperatures(70))!.Usable);
    }

    [Fact]
    public void Missing_hours_and_days_do_not_spoil_it()
    {
        var days = Days(80);
        foreach (var d in days.Where((_, i) => i % 3 == 0)) (d.Kw[2], d.Kw[18]) = (null, null);
        days.RemoveRange(30, 9);
        var temperatures = Temperatures(100);
        foreach (var i in (int[])[5, 12, 47, 66]) temperatures.Remove(Start.AddDays(i));
        var forecast = FeederForecast.Learn(days, temperatures)!;
        Assert.True(forecast.Usable);
        Assert.InRange(forecast.Check!.Error, 0.001, 0.05);
    }

    /// <summary>Between two hours there is no jump, also over midnight and into a different kind of day.</summary>
    [Fact]
    public void Demand_changes_evenly()
    {
        var forecast = FeederForecast.Learn(Days(60), Temperatures(70))!;
        var (temperatures, time) = (Temperatures(70), Start.AddDays(60).ToDateTime(default));
        var last = forecast.Kw(time, temperatures);
        for (var i = 1; i < 72 * 12; i++)
        {
            var kw = forecast.Kw(time.AddMinutes(5 * i), temperatures);
            Assert.InRange(Math.Abs(kw - last), 0, 60);
            last = kw;
        }
        Assert.Equal(forecast.HourKw(Start.AddDays(60), 12, temperatures), forecast.Kw(time.AddHours(12.5), temperatures), 6);
    }

    // ---- recording -----------------------------------------------------------------------------

    private static IEnumerable<(string, LoadDay)> Recorded(GridModel model, IEnumerable<LoadHour> hours) =>
        hours.GroupBy(h => DateOnly.FromDateTime(h.Time)).SelectMany(g => model.Feeders.Select(f =>
        {
            var kw = new double?[24];
            foreach (var h in g) kw[h.Time.Hour] = h.Kw[f.Index];
            return (f.Id, new LoadDay(g.Key, kw));
        }));

    [Fact]
    public void Every_hour_of_a_feeder_is_written_down_once()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new(2026, 5, 14, 8, 0, 0), warmUp: false);
        engine.Advance(TimeSpan.FromMinutes(100));
        var first = engine.PrepareSave();
        Assert.Single(first.LoadHours);
        engine.ConfirmSaved(first);
        // The open hour survives a restart.
        var state = JsonSerializer.Deserialize<EngineState>(JsonSerializer.Serialize(first.State))!;
        engine = GridEngine.Restore(model, state, first.History, first.Events.Reverse());
        engine.Advance(TimeSpan.FromMinutes(130));
        var hours = engine.PrepareSave().LoadHours;
        Assert.Equal([9, 10], hours.Select(h => h.Time.Hour));
        foreach (var h in hours)
            foreach (var f in model.Feeders)
                Assert.InRange(h.Kw[f.Index]!.Value / engine.UsualKw(f.Index, [h.Time.AddMinutes(30)])[0], 0.9, 1.1);
    }

    [Fact]
    public void An_hour_with_a_part_without_supply_is_left_out()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new(2026, 5, 14, 8, 0, 0), warmUp: false);
        engine.SetAutoFlisr(false, "test");
        engine.InjectFault(model.BranchById("Z12-Z13").Index, "test");
        engine.Advance(TimeSpan.FromMinutes(70));
        var hour = engine.PrepareSave().LoadHours.Single();
        Assert.Contains(hour.Kw, kw => kw is null);
        Assert.Contains(hour.Kw, kw => kw is not null);
    }

    [Fact]
    public void With_equipment_only_what_is_measured_is_written_down()
    {
        var sample = SampleGrid.Create();
        var map = FieldMap.Create(ScadaConfig.Propose(sample), sample, trial: true).Map!;
        var engine = new GridEngine(map.Model, new(2026, 5, 14, 22, 0, 0), live: map.Setup); // by day the sun on the roofs is added
        engine.Receive([.. sample.Switches.Where(s => map.Setup.Telemetered[s.Index]).Select(s => new FieldValue(SignalKind.Position, s.Index, s.NormallyClosed ? 1 : 0, true))]);
        var head = sample.Switches[sample.Feeders[1].HeadSwitch].Branch;
        for (var i = 0; i < 70; i++)
        {
            engine.Receive([new(SignalKind.Current, head, 90, true)]);
            engine.Tick(TimeSpan.FromMinutes(1));
        }
        var hour = engine.PrepareSave().LoadHours.Single();
        Assert.Equal([1], Enumerable.Range(0, hour.Kw.Length).Where(f => hour.Kw[f] is not null));
        Assert.InRange(hour.Kw[1]!.Value, 1.2 * sample.NominalKv * 90, 1.9 * sample.NominalKv * 90); // about √3·U·I, without losses and reactive power
    }

    // ---- plans ---------------------------------------------------------------------------------

    private static LoadForecast For(GridModel model, double share, double noise = 0.02, Dictionary<DateOnly, double>? temperatures = null)
    {
        // The forecast of every feeder is this part of its usual peak on a working day at mild temperature.
        var normal = Topology.Trace(model, model.NormalState());
        return LoadForecast.Learn(model.Feeders.SelectMany(f => Days(90, share * model.Buses.Where(b => normal.NodeFeeder[b.Index] == f.Index).Sum(b => b.PeakKw), noise, f.Index)
            .Select(d => (f.Id, d))), temperatures ?? Temperatures(130));
    }

    private static WorkProgram Plan(GridEngine engine, DateTime from, double hours = 6)
    {
        var (program, problem) = engine.PlanWork(GridElement.Find(engine.Model, "Z13")!, from, from.AddHours(hours), []);
        Assert.True(program is not null, problem);
        return program;
    }

    [Fact]
    public void Planned_work_rests_on_the_forecast()
    {
        var model = SampleGrid.Create();
        var now = Start.AddDays(90).ToDateTime(new(8, 0)); // Monday, 30 November 2026
        var engine = new GridEngine(model, now, warmUp: false);
        var usual = Plan(engine, now.AddDays(2));
        Assert.Null(usual.Demand);

        engine.SetForecast(For(model, 0.5));
        var working = Plan(engine, now.AddDays(2));
        Assert.Equal(working.Demand!.Feeders, working.Demand.Forecast);
        Assert.True(working.MaxLoading < usual.MaxLoading);
        Assert.True(working.EnergyKwh < usual.EnergyKwh);
        var sunday = Plan(engine, now.AddDays(6));
        Assert.InRange(sunday.EnergyKwh / working.EnergyKwh, 0.5, 0.7);
        Assert.True(sunday.MaxLoading < working.MaxLoading);
        // A job over several days meets the heavier day, not only the first one.
        Assert.True(Plan(engine, now.AddDays(6), hours: 48).MaxLoading > 1.2 * sunday.MaxLoading);

        // A colder day takes more, and it is enough to enter the temperature.
        var cold = Temperatures(130);
        cold[DateOnly.FromDateTime(now.AddDays(2))] = -15;
        engine.SetForecast(For(model, 0.5, temperatures: cold));
        Assert.True(Plan(engine, now.AddDays(2)).EnergyKwh > 1.2 * working.EnergyKwh);

        // Too far ahead nobody can say, so the usual curves are back.
        Assert.Equal(usual.EnergyKwh, Plan(engine, now.AddDays(40)).EnergyKwh, 0.01 * usual.EnergyKwh);
        engine.SetForecast(null);
        Assert.Equal(usual.MaxLoading, Plan(engine, now.AddDays(2)).MaxLoading);
    }

    [Fact]
    public void A_plan_reckons_with_the_margin_and_with_what_is_measured_above_the_forecast()
    {
        var model = SampleGrid.Create();
        var now = Start.AddDays(90).ToDateTime(new(12, 0));
        // A little below what the simulation draws now: the present demand is above the forecast and the plan believes it.
        BusLoads Peak(double share, DateTime from)
        {
            double[] present = [.. model.Buses.Select(b => b.PeakKw * Demand.Factor(b.Profile, now))];
            return DemandOutlook.For(model, now, null, For(model, share), present).Peak(from, TimeSpan.FromHours(4));
        }
        var expected = For(model, 0.2).Feeders[model.Feeders[0].Id];
        Assert.InRange(expected.Check!.Margin, 0.05, 0.1);
        var (soon, later) = (Peak(0.2, now).Kw.Sum(), Peak(0.2, now.AddDays(1)).Kw.Sum());
        Assert.True(soon > 1.5 * later);
        // Tomorrow only the margin is added to the highest hour.
        var total = model.Feeders.Sum(f => For(model, 0.2).Feeders[f.Id] is var x ? Enumerable.Range(0, 9).Max(i => x.Kw(now.AddDays(1).AddMinutes(30 * i), Temperatures(130))) : 0);
        Assert.InRange(later / total, 1.04, 1.12);
    }

    [Fact]
    public void A_forecast_learned_from_the_simulation_agrees_with_it()
    {
        var model = SampleGrid.Create();
        var engine = new GridEngine(model, new(2026, 3, 2), warmUp: false);
        engine.Advance(TimeSpan.FromDays(24));
        var forecast = LoadForecast.Learn(Recorded(model, engine.PrepareSave().LoadHours), new Dictionary<DateOnly, double>());
        Assert.Equal(model.Feeders.Count, forecast.Feeders.Count);
        Assert.All(forecast.Feeders.Values, f => Assert.True(f.Usable));
        Assert.All(forecast.Feeders.Values, f => Assert.InRange(f.Check!.Error, 0, 0.05));
        engine.SetForecast(forecast);
        engine.InjectFault(model.BranchById("Z12-Z13").Index, "test");
        engine.Advance(TimeSpan.FromMinutes(5));
        var plan = engine.Snapshot.Plans.First();
        Assert.NotNull(plan.Demand);
        Assert.Equal(plan.Demand.Feeders, plan.Demand.Forecast);
    }

    /// <summary>A forecast must not slow the plans of a region down.</summary>
    [Fact]
    public void Demand_of_thousands_of_stations_is_there_at_once()
    {
        var model = NetworkBuilder.Build(LargeGrid.File(substations: 48), []).Model!;
        var noon = Start.AddDays(90).ToDateTime(new(12, 0));
        var outlook = DemandOutlook.For(model, noon, null, For(model, 0.4), [.. model.Buses.Select(b => b.PeakKw * 0.3)]);
        outlook.Peak(noon, TimeSpan.FromHours(1));
        double Milliseconds(double hours)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.True(outlook.Peak(noon, TimeSpan.FromHours(hours)).Kw.Sum() > 0);
            return watch.Elapsed.TotalMilliseconds;
        }
        var (plan, day, works) = (Milliseconds(4), Milliseconds(24), Milliseconds(24 * 14));
        output.WriteLine($"{model.Buses.Count} stations, {model.Feeders.Count} feeders: {plan:0} ms for 4 h, {day:0} ms for a day, {works:0} ms for two weeks");
        Assert.InRange(plan, 0, 1000);
        Assert.InRange(works, 0, 15_000);
    }

    /// <summary>A whole region has to be learned in the time between two looks at the screen.</summary>
    [Fact]
    public void Six_hundred_feeders_are_learned_in_seconds()
    {
        var days = Enumerable.Range(0, 600).SelectMany(f => Days(120, seed: f).Select(d => ($"F{f}", d))).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var forecast = LoadForecast.Learn(days, Temperatures(130));
        Assert.Equal(600, forecast.Feeders.Count);
        output.WriteLine($"600 feeders over 120 days: {watch.Elapsed.TotalSeconds:0.0} s");
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 20);
    }
}
