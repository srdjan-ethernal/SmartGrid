namespace SmartGrid.Core;

/// <summary>
/// Ageing of the paper insulation of an oil transformer by IEC 60076-7: from the temperature of the oil at the top and the
/// loading, the hottest spot of the winding, and from it how fast the insulation ages compared to 98 °C, where it ages at the
/// normal rate. Every 6 °C more doubles the rate. A cheap sensor on the tank shows about the temperature of the oil at the top.
/// </summary>
public static class TransformerAgeing
{
    /// <summary>Hot spot above the oil at the top at rated load, H·gr for a distribution transformer ONAN: an assumption.</summary>
    public const double HotSpotGradient = 25;
    public const double WindingExponent = 1.6;
    public const double NormalHotSpot = 98;
    public const double Doubling = 6;
    /// <summary>Less than a day of measuring says nothing yet.</summary>
    public const double LeastHours = 24;

    /// <param name="loading">Per unit of the rating; null when the rating is not known, and then the rated load is assumed.</param>
    /// <param name="data">The transformer, as its factory test report says; null for the usual values.</param>
    public static double HotSpot(double topOil, double? loading, TransformerThermal? data = null) =>
        topOil + (data ?? TransformerThermal.Distribution).HotSpotGradient * Math.Pow(Math.Max(0, loading ?? 1), (data ?? TransformerThermal.Distribution).WindingExponent);

    /// <summary>Relative ageing rate: 1 is normal, 2 twice as fast.</summary>
    public static double Rate(double hotSpot) => Math.Pow(2, (hotSpot - NormalHotSpot) / Doubling);

    /// <summary>Points the health index loses for faster ageing; nothing up to 20% above normal.</summary>
    public static int Points(double factor) => factor <= 1.2 ? 0 : (int)Math.Min(25, Math.Round((factor - 1) * 10, MidpointRounding.AwayFromZero));

    public static string Text(double factor) => $"×{factor:0.0#}";

    // ---- how much a transformer may carry ---------------------------------------------------------

    /// <summary>
    /// Oil of a power transformer ONAF, IEC 60076-7: rise of the oil at the top at rated load, ratio of load to no-load
    /// losses, exponent of the oil and its time constant. Assumptions until the factory test report is entered.
    /// </summary>
    public const double OilRise = 52, LossRatio = 6, OilExponent = 0.8, OilHours = 2.5;
    /// <summary>Limits of long-time emergency loading for a medium power transformer: hot spot, oil at the top, current.</summary>
    public const double EmergencyHotSpot = 140, EmergencyTopOil = 115, MostLoading = 1.5, LeastLoading = 0.5;

    /// <summary>Oil at the top at steady state for a loading per unit.</summary>
    public static double SteadyTopOil(double ambient, double loading, TransformerThermal? data = null)
    {
        var t = data ?? TransformerThermal.Power;
        return ambient + t.OilRise * Math.Pow((1 + t.LossRatio * loading * loading) / (1 + t.LossRatio), t.OilExponent);
    }

    /// <summary>The air around, from the oil at the top as if the loading had lasted for a while; nobody measures it in a substation.</summary>
    public static double Ambient(double topOil, double loading, TransformerThermal? data = null) => topOil - SteadyTopOil(0, loading, data);

    /// <summary>Oil at the top after some hours at a new loading, starting from what it is now.</summary>
    public static double TopOilAfter(double topOil, double ambient, double loading, double hours, TransformerThermal? data = null)
    {
        var ultimate = SteadyTopOil(ambient, loading, data);
        return ultimate + (topOil - ultimate) * Math.Exp(-hours / (data ?? TransformerThermal.Power).OilHours);
    }

    /// <summary>
    /// The highest loading per unit the transformer may carry for these hours, starting from the oil it has now, without the
    /// hot spot or the oil going past the limits of long-time emergency loading. The oil warms slowly, so a cool transformer
    /// may carry more for a few hours; a hot one may carry less than its rating.
    /// </summary>
    public static double Allowed(double topOil, double loadingNow, double hours, TransformerThermal? data = null)
    {
        var t = data ?? TransformerThermal.Power;
        var ambient = Ambient(topOil, Math.Max(0, loadingNow), t);
        bool Fits(double k)
        {
            // The oil moves steadily toward its new value, so the start and the end are the extremes.
            var oil = Math.Max(topOil, TopOilAfter(topOil, ambient, k, hours, t));
            return oil <= EmergencyTopOil && oil + t.HotSpotGradient * Math.Pow(k, t.WindingExponent) <= EmergencyHotSpot;
        }
        if (!Fits(LeastLoading)) return LeastLoading;
        double low = LeastLoading, high = MostLoading;
        if (Fits(high)) return high;
        for (var i = 0; i < 30; i++)
        {
            var mid = (low + high) / 2;
            if (Fits(mid)) low = mid; else high = mid;
        }
        return low;
    }
}

/// <summary>
/// The thermal data of one transformer (IEC 60076-7): rise of the oil at the top at rated load (K), ratio of load to no-load
/// losses, oil and winding exponents, hot spot above the oil at rated load (K) and the time constant of the oil (h).
/// From the heat run test of the factory report; the usual values otherwise.
/// </summary>
/// <param name="RatedKva">Null when not known.</param>
/// <param name="Known">From the factory report of this transformer, not the usual values.</param>
public sealed record TransformerThermal(double OilRise, double LossRatio, double OilExponent, double WindingExponent, double HotSpotGradient, double OilHours,
    double? RatedKva = null, bool Known = false)
{
    /// <summary>A medium power transformer ONAF in a supply substation.</summary>
    public static readonly TransformerThermal Power = new(TransformerAgeing.OilRise, TransformerAgeing.LossRatio, TransformerAgeing.OilExponent, 1.6, 25, TransformerAgeing.OilHours);
    /// <summary>A distribution transformer ONAN 10/0,4 kV (IEC 60076-7, table 5).</summary>
    public static readonly TransformerThermal Distribution = new(55, 5, 0.8, 1.6, TransformerAgeing.HotSpotGradient, 3);

    /// <summary>Why a value is outside of what a real transformer has, null when all are plausible.</summary>
    public string? Problem() =>
        OilRise is < 20 or > 80 ? L("porast ulja mora biti između 20 i 80 K")
        : LossRatio is < 1 or > 20 ? L("odnos gubitaka mora biti između 1 i 20")
        : OilExponent is < 0.5 or > 1.2 ? L("eksponent ulja mora biti između 0,5 i 1,2")
        : WindingExponent is < 1 or > 2.5 ? L("eksponent namotaja mora biti između 1 i 2,5")
        : HotSpotGradient is < 5 or > 50 ? L("gradijent najtoplije tačke mora biti između 5 i 50 K")
        : OilHours is < 0.3 or > 10 ? L("vremenska konstanta ulja mora biti između 0,3 i 10 h")
        : RatedKva is <= 0 or > 500_000 ? L("snaga nije ispravna") : null;
}

/// <summary>One hour of the outlook of a transformer.</summary>
public sealed record ThermalHour(DateTime At, double LoadingPercent, double TopOil, double HotSpot);

/// <summary>
/// How warm a transformer gets over the next day with the forecast demand, from the oil it has now (IEC 60076-7). Normal cyclic
/// loading may take the hot spot to 120 °C and the oil to 105 °C; past them the insulation ages fast, and past the limits of
/// long-time emergency loading it is in danger.
/// </summary>
/// <param name="Over">The first hour past the limits of normal cyclic loading, null when none is.</param>
public sealed record TransformerOutlook(int Substation, double TopOilNow, IReadOnlyList<ThermalHour> Hours, ThermalHour? Over, bool Emergency, DateTime At)
{
    public const double CyclicHotSpot = 120, CyclicTopOil = 105;
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(24);

    public ThermalHour Hottest => Hours.MaxBy(h => h.HotSpot)!;

    /// <param name="loadings">The loading in percent from now on, one value an hour; the first is the one now.</param>
    public static TransformerOutlook Study(int substation, double topOil, DateTime now, IReadOnlyList<double> loadings, TransformerThermal? data = null)
    {
        var t = data ?? TransformerThermal.Power;
        var ambient = TransformerAgeing.Ambient(topOil, Math.Max(0, loadings[0] / 100), t);
        var hours = new List<ThermalHour>();
        var oil = topOil;
        for (var i = 0; i < loadings.Count; i++)
        {
            var k = Math.Max(0, loadings[i] / 100);
            if (i > 0) oil = TransformerAgeing.TopOilAfter(oil, ambient, k, 1, t);
            hours.Add(new(now.AddHours(i), loadings[i], oil, oil + t.HotSpotGradient * Math.Pow(k, t.WindingExponent)));
        }
        var over = hours.FirstOrDefault(h => h.HotSpot > CyclicHotSpot || h.TopOil > CyclicTopOil);
        var emergency = hours.Any(h => h.HotSpot > TransformerAgeing.EmergencyHotSpot || h.TopOil > TransformerAgeing.EmergencyTopOil || h.LoadingPercent > TransformerAgeing.MostLoading * 100);
        return new(substation, topOil, hours, over, emergency, now);
    }
}
