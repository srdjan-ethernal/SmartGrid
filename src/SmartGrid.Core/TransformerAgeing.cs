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
}
