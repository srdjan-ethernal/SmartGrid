namespace SmartGrid.Core;

/// <summary>Daily demand shapes and a clear-sky solar model used by the process simulation.</summary>
public static class Demand
{
    private const double LatitudeDeg = 44.8;
    internal const double SolarNoonHour = 11.7; // CET at about 20.5° E

    private static readonly double[] Residential =
        [.42, .36, .33, .32, .33, .40, .55, .68, .66, .60, .57, .58, .62, .63, .62, .64, .72, .85, .96, 1.0, .97, .88, .72, .55];
    private static readonly double[] Commercial =
        [.28, .27, .26, .26, .28, .34, .48, .68, .85, .95, .99, 1.0, .98, .96, .95, .93, .90, .86, .78, .66, .52, .42, .35, .30];
    private static readonly double[] Industrial =
        [.55, .54, .53, .53, .55, .65, .85, .97, 1.0, 1.0, .99, .95, .92, .97, .98, .93, .84, .78, .74, .72, .70, .66, .60, .57];

    /// <summary>Fraction of the station's peak demand at the given time.</summary>
    public static double Factor(LoadProfile profile, DateTime time)
    {
        var curve = profile switch
        {
            LoadProfile.Commercial => Commercial,
            LoadProfile.Industrial => Industrial,
            _ => Residential,
        };
        var hour = time.TimeOfDay.TotalHours;
        var i = (int)hour;
        var f = hour - i;
        return curve[i] * (1 - f) + curve[(i + 1) % 24] * f;
    }

    /// <summary>Clear-sky output as a fraction of installed PV power.</summary>
    public static double SolarFactor(DateTime time)
    {
        var declination = 23.45 * Math.PI / 180 * Math.Sin(2 * Math.PI * (284 + time.DayOfYear) / 365);
        var latitude = LatitudeDeg * Math.PI / 180;
        var hourAngle = (time.TimeOfDay.TotalHours - SolarNoonHour) * Math.PI / 12;
        var sinElevation = Math.Sin(latitude) * Math.Sin(declination)
            + Math.Cos(latitude) * Math.Cos(declination) * Math.Cos(hourAngle);
        return sinElevation <= 0 ? 0 : 0.85 * Math.Pow(sinElevation, 1.15);
    }

    /// <summary>
    /// Highest demand expected within the horizon. PV is left out on purpose: inverters trip on an
    /// outage and cannot be counted on when a restoration path is being checked.
    /// </summary>
    public static BusLoads ForecastPeak(GridModel model, DateTime from, TimeSpan horizon)
    {
        var kw = new double[model.Buses.Count];
        var kvar = new double[model.Buses.Count];
        var peaks = new Dictionary<LoadProfile, double>();
        foreach (var b in model.Buses)
        {
            if (!peaks.TryGetValue(b.Profile, out var peak))
            {
                for (var t = TimeSpan.Zero; t <= horizon; t += TimeSpan.FromMinutes(15))
                    peak = Math.Max(peak, Factor(b.Profile, from + t));
                peaks[b.Profile] = peak;
            }
            kw[b.Index] = b.PeakKw * peak;
            kvar[b.Index] = kw[b.Index] * Math.Tan(Math.Acos(b.PowerFactor));
        }
        return new BusLoads(kw, kvar);
    }
}
