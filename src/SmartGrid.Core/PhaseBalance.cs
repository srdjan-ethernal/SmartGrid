namespace SmartGrid.Core;

/// <summary>On which phase of the 0.4 kV network a metering point is connected; three-phase points load all three alike.</summary>
public enum MeterPhase { Unknown, L1, L2, L3, Three }

/// <summary>A metering point of a station with its use in the period.</summary>
public sealed record PhasePoint(string Number, string Feeder, MeterPhase Phase, double Kwh);

/// <summary>A single-phase point to connect to another phase.</summary>
public sealed record PhaseMove(string Number, string Feeder, MeterPhase From, MeterPhase To, double KwhPerDay);

/// <summary>The phases of one station's 0.4 kV network, by the energy of its meters.</summary>
/// <param name="KwhPerDay">Average use a day on L1, L2 and L3: single-phase points on it and a third of the three-phase ones.</param>
/// <param name="Unbalance">The largest departure of a phase from the average of the three, in percent.</param>
/// <param name="Known">Share of the station's points whose phase is known.</param>
/// <param name="After">The unbalance after the proposed moves.</param>
public sealed record PhaseStation(string Station, int Points, double Known, double[] KwhPerDay, double Unbalance, IReadOnlyList<PhaseMove> Moves, double After)
{
    public double TotalKwhPerDay => KwhPerDay.Sum();

    /// <summary>The phase with the most and the least load.</summary>
    public MeterPhase Heaviest => (MeterPhase)(1 + Array.IndexOf(KwhPerDay, KwhPerDay.Max()));
    public MeterPhase Lightest => (MeterPhase)(1 + Array.IndexOf(KwhPerDay, KwhPerDay.Min()));

    /// <summary>
    /// How much more current flows in the heaviest phase than if the load were even, which is what the transformer and the
    /// fuses feel: a phase carrying 30% more reaches its limit with 30% less load on the station.
    /// </summary>
    public double HeaviestOverAverage => KwhPerDay.Sum() > 0 ? KwhPerDay.Max() / (KwhPerDay.Sum() / 3) : 1;
}

/// <summary>
/// Uneven phases of 0.4 kV networks from the energy that smart meters measure: a station whose single-phase customers sit mostly
/// on one phase overloads that phase, its fuse and the transformer winding long before the station is full, and the current in
/// the neutral wire adds losses. For each such station a few points are proposed to move, the ones that even it out the most.
/// Energy over days says nothing of the moment of the peak; for that the phase currents of the station have to be measured.
/// </summary>
public static class PhaseBalance
{
    /// <summary>A station is shown above this unbalance, in percent; above <see cref="High"/> it is urgent.</summary>
    public const double Shown = 15, High = 30;
    /// <summary>With fewer points of known phase, or less of them known, nothing is said.</summary>
    public const int LeastPoints = 6;
    public const double LeastKnown = 0.7;
    public const int MaxMoves = 5;
    /// <summary>Moves stop when the unbalance falls below this, in percent; less than that is not worth a visit.</summary>
    public const double Enough = 5;
    /// <summary>A move must take the unbalance down by at least so many points, or it is not worth moving a customer.</summary>
    public const double WorthMoving = 3;

    public static MeterPhase Parse(string? text)
    {
        var t = (text ?? "").Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "");
        return t switch
        {
            "L1" or "1" or "R" or "A" or "F1" => MeterPhase.L1,
            "L2" or "2" or "S" or "B" or "F2" => MeterPhase.L2,
            "L3" or "3" or "T" or "C" or "F3" => MeterPhase.L3,
            "3F" or "3PH" or "L1L2L3" or "RST" or "ABC" or "TROFAZNO" or "TROFAZNI" or "THREE" or "THREEPHASE" => MeterPhase.Three,
            _ => MeterPhase.Unknown,
        };
    }

    /// <summary>As written in files and on pages.</summary>
    public static string Text(MeterPhase phase) => phase switch
    {
        MeterPhase.L1 => "L1", MeterPhase.L2 => "L2", MeterPhase.L3 => "L3", MeterPhase.Three => "3F", _ => "",
    };

    /// <summary>The largest departure from the average of the three phases, in percent.</summary>
    public static double UnbalanceOf(double[] phases)
    {
        var average = phases.Sum() / 3;
        return average <= 0 ? 0 : (phases.Max() - average) / average * 100;
    }

    /// <param name="days">The days the energy was measured in.</param>
    public static PhaseStation? Study(string station, IReadOnlyList<PhasePoint> points, int days)
    {
        if (days <= 0 || points.Count == 0) return null;
        var single = points.Where(p => p.Phase is MeterPhase.L1 or MeterPhase.L2 or MeterPhase.L3).ToList();
        var known = points.Count(p => p.Phase != MeterPhase.Unknown) / (double)points.Count;
        if (single.Count < LeastPoints || known < LeastKnown) return null;
        var phases = new double[3];
        foreach (var p in single) phases[(int)p.Phase - 1] += p.Kwh / days;
        var three = points.Where(p => p.Phase == MeterPhase.Three).Sum(p => p.Kwh) / days / 3;
        for (var i = 0; i < 3; i++) phases[i] += three;
        if (phases.Sum() <= 0) return null;
        var unbalance = UnbalanceOf(phases);

        // Each move takes from the heaviest phase to the lightest the point closest to half the difference, while that helps.
        var moves = new List<PhaseMove>();
        var after = (double[])phases.Clone();
        var left = single.Select(p => (Point: p, Phase: p.Phase)).ToList();
        while (moves.Count < MaxMoves && UnbalanceOf(after) > Enough)
        {
            var (heavy, light) = (Array.IndexOf(after, after.Max()), Array.IndexOf(after, after.Min()));
            var gap = after[heavy] - after[light];
            var best = left.Where(l => (int)l.Phase - 1 == heavy && l.Point.Kwh / days > 0 && l.Point.Kwh / days < gap)
                .OrderBy(l => Math.Abs(l.Point.Kwh / days - gap / 2)).Select(l => (Found: true, l.Point)).FirstOrDefault();
            if (!best.Found) break;
            var perDay = best.Point.Kwh / days;
            var tried = (double[])after.Clone();
            (tried[heavy], tried[light]) = (tried[heavy] - perDay, tried[light] + perDay);
            if (UnbalanceOf(tried) > UnbalanceOf(after) - WorthMoving) break;
            after = tried;
            var to = (MeterPhase)(light + 1);
            moves.Add(new(best.Point.Number, best.Point.Feeder, best.Point.Phase, to, perDay));
            left.RemoveAll(l => l.Point.Number == best.Point.Number);
        }
        return new(station, points.Count, known, phases, unbalance, moves, UnbalanceOf(after));
    }
}
