using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>
/// How the estimates would have turned out: for each of the last outages the estimate is made again from what was known when it began, and
/// then compared with how long it really lasted. When the estimates were far off, the same outages say how to correct them.
/// </summary>
/// <param name="Inside">Ended within the range they would have been given; half of them should.</param>
/// <param name="Low">A quarter of them lasted less than so many times the estimate.</param>
/// <param name="Middle">Half of them.</param>
/// <param name="High">Three quarters.</param>
public sealed record EstimateCheck(int Cases, int Inside, double Low, double Middle, double High)
{
    public const int Least = 10, ToCorrect = 20, Most = 100;
    /// <summary>Beyond this the estimates are corrected.</summary>
    private const double PoorShare = 0.35, FarOff = 1.25;

    public bool Corrects => Cases >= ToCorrect && (Inside < PoorShare * Cases || Middle is > FarOff or < 1 / FarOff);

    public string Text => L($"Provera na {Cases} ranijih prekida: {Inside} se završilo u rasponu koji bi sistem tada dao.")
        + (Corrects ? " " + L($"Trajali su {Middle:0.0} puta koliko je bilo procenjeno, pa je ova procena toliko popravljena.") : "");

    /// <summary>Null when there are too few past outages to say anything.</summary>
    public static EstimateCheck? Of(IReadOnlyList<PastOutage> history)
    {
        var known = history.Where(h => h.StartedAt != default).OrderBy(h => h.StartedAt).ToList();
        var ratios = new List<double>();
        var inside = 0;
        foreach (var h in known.TakeLast(Most))
        {
            // Only what had already ended by then, or it would know the future.
            var before = known.Where(k => k.StartedAt + k.Duration <= h.StartedAt).ToList();
            var asked = new OutageRow { Origin = h.Origin, StartedAt = h.StartedAt };
            if (RestorationEstimate.Create(asked, null, before, h.StartedAt) is not { } e) continue;
            var ended = h.StartedAt + h.Duration;
            if (ended >= e.Early && ended <= e.Late) inside++;
            ratios.Add(h.Duration / (e.Expected - h.StartedAt));
        }
        if (ratios.Count < Least) return null;
        ratios.Sort();
        return new(ratios.Count, inside, At(0.25), At(0.5), At(0.75));

        double At(double q)
        {
            var at = q * (ratios.Count - 1);
            var (low, high) = ((int)Math.Floor(at), (int)Math.Ceiling(at));
            return ratios[low] + (ratios[high] - ratios[low]) * (at - low);
        }
    }
}

/// <summary>How the times that dispatchers wrote down have turned out.</summary>
/// <param name="Late">The supply came back so long after the written time, in half of the cases; negative when it was earlier.</param>
public sealed record WrittenEstimates(int Cases, TimeSpan Late)
{
    public const int Least = 8;

    public string Text => Math.Abs(Late.TotalMinutes) < 5 ? L($"Od {Cases} ranije upisanih procena, struja se obično vraćala u upisano vreme.")
        : Late > TimeSpan.Zero ? L($"Od {Cases} ranije upisanih procena, struja se obično vraćala {Late.TotalMinutes:0} min posle upisanog vremena.")
        : L($"Od {Cases} ranije upisanih procena, struja se obično vraćala {-Late.TotalMinutes:0} min pre upisanog vremena.");

    public static WrittenEstimates? Of(IEnumerable<(DateTime Said, DateTime Ended)> past)
    {
        var late = past.Select(p => p.Ended - p.Said).Order().ToList();
        return late.Count < Least ? null : new(late.Count, late.Count % 2 == 1 ? late[late.Count / 2] : (late[late.Count / 2 - 1] + late[late.Count / 2]) / 2);
    }
}
