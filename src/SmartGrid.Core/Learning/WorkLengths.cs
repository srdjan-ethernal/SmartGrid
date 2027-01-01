namespace SmartGrid.Core.Learning;

/// <summary>A finished planned interruption: how long it was announced for, and how long after the announced start the supply came back.</summary>
public sealed record DoneInterruption(TimeSpan Announced, TimeSpan Real);

/// <param name="Cases">Earlier works it is calculated from.</param>
/// <param name="Late">So many of them ended after the announced time.</param>
/// <param name="Advised">In so long four of five would have ended.</param>
public sealed record LengthAdvice(int Cases, int Late, TimeSpan Announced, TimeSpan Advised);

/// <summary>Customers believe the announced time. Compares it with how long earlier works have really lasted.</summary>
public static class WorkLengths
{
    public const int Least = 8;
    private const double Enough = 0.8;
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(15);

    /// <returns>Null when too little is known, or when the announced time is right.</returns>
    public static LengthAdvice? Of(IReadOnlyList<DoneInterruption> done, TimeSpan announced)
    {
        if (announced <= TimeSpan.Zero) return null;
        // What took a few minutes or several times as long was called off or moved to another day, and not badly judged.
        var all = done.Where(d => d.Announced > TimeSpan.Zero && d.Real / d.Announced is > 0.1 and < 4).ToList();
        var near = all.Where(d => d.Announced >= announced / 2 && d.Announced <= announced * 2).ToList();
        if (near.Count >= Least) all = near;
        if (all.Count < Least) return null;
        var ratios = all.Select(d => d.Real / d.Announced).Order().ToList();
        var ratio = Math.Min(ratios[(int)Math.Ceiling(Enough * ratios.Count) - 1], 2);
        var advised = Step * Math.Ceiling(Math.Round(announced * ratio / Step, 6));
        // A quarter of an hour is not worth a correction, and a shorter time is proposed only when much would be gained.
        if (advised - announced < Step && ratio > 0.75 || advised == announced || advised - announced >= Step && ratio < 1.05) return null;
        return new(all.Count, all.Count(d => d.Real > d.Announced + TimeSpan.FromMinutes(5)), announced, advised);
    }
}
