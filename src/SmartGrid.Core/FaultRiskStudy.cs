namespace SmartGrid.Core;

/// <summary>Expected weather for a period, from a forecast. The worst of the period counts.</summary>
/// <param name="GustKmh">Strongest gusts of wind.</param>
/// <param name="IceMm">Ice on wires, radial thickness.</param>
/// <param name="SnowCm">Wet snow that sticks to wires and trees.</param>
/// <param name="CloudPercent">Part of the sky under clouds, on average; null when the forecast does not say.</param>
public sealed record WeatherWindow(DateTime From, DateTime To, double GustKmh = 0, double Celsius = 15, double IceMm = 0, double SnowCm = 0, bool Lightning = false,
    double? CloudPercent = null)
{
    public double Hours => (To - From).TotalHours;

    /// <summary>
    /// Of the sunlight under a clear sky, what reaches the ground under these clouds (Kasten and Czeplak). Thin clouds take little,
    /// an overcast sky about three quarters.
    /// </summary>
    public static double SkyFactor(double cloudPercent) => 1 - 0.75 * Math.Pow(Math.Clamp(cloudPercent, 0, 100) / 100, 3.4);

    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (GustKmh >= 50) parts.Add(L($"vetar do {GustKmh:0} km/h"));
            if (IceMm >= 5) parts.Add(L($"led {IceMm:0} mm"));
            if (SnowCm >= 10) parts.Add(L($"mokar sneg {SnowCm:0} cm"));
            if (Lightning) parts.Add(L("grmljavina"));
            if (Celsius >= RiskRules.HotCelsius) parts.Add(L($"vrućina {Celsius:0} °C"));
            if (Celsius <= RiskRules.ColdCelsius) parts.Add(L($"mraz {Celsius:0} °C"));
            return parts.Count == 0 ? L("mirno") : string.Join(", ", parts);
        }
    }
}

/// <summary>What is known of a section besides the network.</summary>
/// <param name="Health">See <see cref="AssetHealth"/>; null when not known.</param>
/// <param name="FaultsPerYear">Own faults a year from the recorded outages; null when there are none.</param>
public sealed record SectionFacts(bool Overhead, int? Health = null, double? FaultsPerYear = null);

/// <param name="CableFaultsPerKm">Usual faults a year on a km of cable, without history. An assumption that the utility should replace with its own.</param>
/// <param name="OverheadFaultsPerKm">The same for an overhead line.</param>
/// <param name="RepairHours">What one fault keeps a crew busy, travel included.</param>
public sealed record RiskOptions(double CableFaultsPerKm = 0.05, double OverheadFaultsPerKm = 0.2, double RepairHours = 4);

/// <param name="Crews">Crews that the expected faults of the period keep busy.</param>
public sealed record RiskWindow(DateTime From, DateTime To, string Weather, double ExpectedFaults, double Usual, int Crews);

/// <param name="Probability">That at least one fault happens in the whole period.</param>
/// <param name="CustomerInterruptions">Expected: a fault trips the head breaker of the feeder.</param>
public sealed record FeederRisk(string Feeder, int Customers, double OverheadKm, double ExpectedFaults, double Usual, double Probability, double CustomerInterruptions, string Why);

public sealed record SectionRisk(string Section, string Feeder, bool Overhead, int? Health, double ExpectedFaults, double Factor, string Why);

/// <param name="Usual">Faults expected in the same time without the weather.</param>
/// <param name="Storm">The expected faults are as many as storm mode is for.</param>
public sealed record RiskResult(DateTime From, DateTime To, RiskOptions Options, double ExpectedFaults, double Usual, IReadOnlyList<RiskWindow> Windows,
    IReadOnlyList<FeederRisk> Feeders, IReadOnlyList<SectionRisk> Sections, bool Storm, bool Forecast)
{
    public int MostCrews => Windows.Count == 0 ? 0 : Windows.Max(w => w.Crews);
    /// <summary>Of <see cref="ExpectedFaults"/>, those on overhead lines; the rest are on cables.</summary>
    public double OverheadFaults { get; init; }
    public double CableFaults => ExpectedFaults - OverheadFaults;
}

/// <summary>
/// The rules by which weather and condition change how often a section fails. They are assumptions from the experience of
/// utilities, in round figures: the order of the risk is what counts, not the number itself.
/// </summary>
public static class RiskRules
{
    public const double HotCelsius = 35, ColdCelsius = -10;
    /// <summary>The worst period is not counted more than this many times the usual.</summary>
    public const double MostFactor = 60;
    /// <summary>Expected faults in a day from which storm mode helps.</summary>
    public const double StormFaults = 3;

    public static double Condition(int? health) => health switch
    {
        null => 1,
        >= AssetHealth.Good => 1,
        >= AssetHealth.Fair => 1.5,
        >= AssetHealth.Poor => 2.5,
        _ => 4,
    };

    /// <summary>How many times more often than usual, and why.</summary>
    public static (double Factor, string Why) Weather(WeatherWindow w, bool overhead)
    {
        var (factor, why) = (1.0, new List<string>());
        void Times(double f, string text) { if (f > 1) { factor *= f; why.Add(text); } }
        if (overhead)
        {
            Times(w.GustKmh switch { >= 90 => 30, >= 70 => 10, >= 50 => 3, _ => 1 }, L($"vetar {w.GustKmh:0} km/h na nadzemnom vodu"));
            Times(w.IceMm switch { >= 15 => 25, >= 5 => 8, _ => 1 }, L($"led {w.IceMm:0} mm na provodnicima"));
            Times(w.SnowCm >= 10 ? 5 : 1, L($"mokar sneg {w.SnowCm:0} cm"));
            Times(w.Lightning ? 6 : 1, L("grmljavina na nadzemnom vodu"));
            Times(w.Celsius >= HotCelsius ? 1.5 : 1, L("vrućina"));
        }
        else
        {
            Times(w.Lightning ? 1.5 : 1, L("prenaponi od grmljavine"));
            Times(w.Celsius >= HotCelsius ? 1.5 : 1, L("vrućina, kabl se teže hladi"));
            Times(w.Celsius <= ColdCelsius ? 1.3 : 1, L("mraz, pomeranje tla"));
        }
        return (Math.Min(factor, MostFactor), string.Join(", ", why));
    }
}

/// <summary>
/// Which feeders are likely to fail in the next day or two: the usual rate of each section, from its length and kind or its own
/// history, times its condition, times what the forecast weather does to its kind. A fault trips the whole feeder.
/// </summary>
public static class FaultRiskStudy
{
    public const int MostSections = 30;

    public static RiskResult Run(GridModel model, IReadOnlyDictionary<string, SectionFacts> facts, IReadOnlyList<WeatherWindow> windows, RiskOptions options,
        DateTime from, TimeSpan horizon)
    {
        var to = from + horizon;
        var forecast = windows.Any(w => w.To > from && w.From < to);
        // Periods without a forecast are calm; six hours each, so the page shows the day as it goes.
        var periods = new List<WeatherWindow>();
        for (var t = from; t < to; t = t.AddHours(6))
        {
            var end = t.AddHours(6) < to ? t.AddHours(6) : to;
            var known = windows.Where(w => w.From < end && w.To > t).ToList();
            periods.Add(known.Count == 0 ? new(t, end) : new(t, end, known.Max(w => w.GustKmh), known.MaxBy(w => Math.Abs(w.Celsius - 15))!.Celsius,
                known.Max(w => w.IceMm), known.Max(w => w.SnowCm), known.Any(w => w.Lightning)));
        }

        var topology = Topology.Trace(model, model.NormalState());
        var customers = model.Feeders.ToDictionary(f => f.Index, f => model.Buses.Where(b => !b.IsSource && topology.NodeFeeder[b.Index] == f.Index).Sum(b => b.Customers));
        var sections = new List<(Branch Branch, int Feeder, SectionFacts Facts, double Rate)>();
        foreach (var b in model.Branches.Where(b => !b.Coupler))
        {
            if (topology.NodeFeeder[model.BranchNode(b.Index)] is not (>= 0 and var feeder)) continue;
            var f = facts.GetValueOrDefault(b.Id) ?? new(false);
            var usual = b.LengthKm * (f.Overhead ? options.OverheadFaultsPerKm : options.CableFaultsPerKm);
            sections.Add((b, feeder, f, Math.Max(usual, f.FaultsPerYear ?? 0) * RiskRules.Condition(f.Health)));
        }

        var expected = new double[sections.Count];
        var worst = new (double Factor, string Why)[sections.Count];
        var result = new List<RiskWindow>();
        foreach (var w in periods)
        {
            var (faults, usual) = (0.0, 0.0);
            for (var i = 0; i < sections.Count; i++)
            {
                var (factor, why) = RiskRules.Weather(w, sections[i].Facts.Overhead);
                var calm = sections[i].Rate / 8760 * w.Hours;
                expected[i] += calm * factor;
                (faults, usual) = (faults + calm * factor, usual + calm);
                if (factor > worst[i].Factor) worst[i] = (factor, why);
            }
            result.Add(new(w.From, w.To, w.Text, faults, usual, faults < 0.1 ? 0 : (int)Math.Ceiling(faults * options.RepairHours / w.Hours)));
        }

        var feeders = new List<FeederRisk>();
        foreach (var g in Enumerable.Range(0, sections.Count).GroupBy(i => sections[i].Feeder))
        {
            var mu = g.Sum(i => expected[i]);
            var calm = g.Sum(i => sections[i].Rate) / 8760 * horizon.TotalHours;
            var why = g.Where(i => worst[i].Factor > 1).OrderByDescending(i => expected[i]).Select(i => worst[i].Why).FirstOrDefault()
                ?? g.Where(i => sections[i].Facts.Health < AssetHealth.Fair).Select(i => L($"oprema u lošem stanju ({sections[i].Branch.Id})")).FirstOrDefault()
                ?? "";
            feeders.Add(new(model.Feeders[g.Key].Id, customers[g.Key], g.Where(i => sections[i].Facts.Overhead).Sum(i => sections[i].Branch.LengthKm),
                mu, calm, 1 - Math.Exp(-mu), mu * customers[g.Key], why));
        }
        var top = Enumerable.Range(0, sections.Count).OrderByDescending(i => expected[i]).Take(MostSections)
            .Select(i => new SectionRisk(sections[i].Branch.Id, model.Feeders[sections[i].Feeder].Id, sections[i].Facts.Overhead, sections[i].Facts.Health,
                expected[i], worst[i].Factor, worst[i].Factor > 1 ? worst[i].Why : sections[i].Facts.Health < AssetHealth.Fair ? L("oprema u lošem stanju") : "")).ToList();
        var total = expected.Sum();
        var day = result.Count == 0 ? 0 : Enumerable.Range(0, result.Count).Max(i => result.Skip(i).Take(4).Sum(w => w.ExpectedFaults));
        return new(from, to, options, total, result.Sum(w => w.Usual), result, [.. feeders.OrderByDescending(f => f.ExpectedFaults)], top,
            day >= RiskRules.StormFaults, forecast) { OverheadFaults = Enumerable.Range(0, sections.Count).Where(i => sections[i].Facts.Overhead).Sum(i => expected[i]) };
    }
}
