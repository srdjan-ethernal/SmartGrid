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
    public static double HotSpot(double topOil, double? loading) => topOil + HotSpotGradient * Math.Pow(Math.Max(0, loading ?? 1), WindingExponent);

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
    public static double SteadyTopOil(double ambient, double loading) =>
        ambient + OilRise * Math.Pow((1 + LossRatio * loading * loading) / (1 + LossRatio), OilExponent);

    /// <summary>The air around, from the oil at the top as if the loading had lasted for a while; nobody measures it in a substation.</summary>
    public static double Ambient(double topOil, double loading) => topOil - (SteadyTopOil(0, loading));

    /// <summary>Oil at the top after some hours at a new loading, starting from what it is now.</summary>
    public static double TopOilAfter(double topOil, double ambient, double loading, double hours)
    {
        var ultimate = SteadyTopOil(ambient, loading);
        return ultimate + (topOil - ultimate) * Math.Exp(-hours / OilHours);
    }

    /// <summary>
    /// The highest loading per unit the transformer may carry for these hours, starting from the oil it has now, without the
    /// hot spot or the oil going past the limits of long-time emergency loading. The oil warms slowly, so a cool transformer
    /// may carry more for a few hours; a hot one may carry less than its rating.
    /// </summary>
    public static double Allowed(double topOil, double loadingNow, double hours)
    {
        var ambient = Ambient(topOil, Math.Max(0, loadingNow));
        bool Fits(double k)
        {
            // The oil moves steadily toward its new value, so the start and the end are the extremes.
            var oil = Math.Max(topOil, TopOilAfter(topOil, ambient, k, hours));
            return oil <= EmergencyTopOil && oil + HotSpotGradient * Math.Pow(k, WindingExponent) <= EmergencyHotSpot;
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
    public static TransformerOutlook Study(int substation, double topOil, DateTime now, IReadOnlyList<double> loadings)
    {
        var ambient = TransformerAgeing.Ambient(topOil, Math.Max(0, loadings[0] / 100));
        var hours = new List<ThermalHour>();
        var oil = topOil;
        for (var i = 0; i < loadings.Count; i++)
        {
            var k = Math.Max(0, loadings[i] / 100);
            if (i > 0) oil = TransformerAgeing.TopOilAfter(oil, ambient, k, 1);
            hours.Add(new(now.AddHours(i), loadings[i], oil, oil + TransformerAgeing.HotSpotGradient * Math.Pow(k, TransformerAgeing.WindingExponent)));
        }
        var over = hours.FirstOrDefault(h => h.HotSpot > CyclicHotSpot || h.TopOil > CyclicTopOil);
        var emergency = hours.Any(h => h.HotSpot > TransformerAgeing.EmergencyHotSpot || h.TopOil > TransformerAgeing.EmergencyTopOil || h.LoadingPercent > TransformerAgeing.MostLoading * 100);
        return new(substation, topOil, hours, over, emergency, now);
    }
}
