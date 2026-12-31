namespace SmartGrid.Core;

/// <param name="Why">The figures behind the points, so that the trainee and the instructor can check them.</param>
public sealed record TrainingMark(string Name, int Points, int Max, string Why)
{
    public TrainingSkill Skill { get; init; }
}

/// <param name="Points">Of 100, whatever the exercise has contained.</param>
public sealed record TrainingGrade(int Points, IReadOnlyList<TrainingMark> Marks, string? Note);

/// <summary>
/// Points for an exercise. People are compared with what the system would have done in the same exercise, with time
/// added for thinking. The weights are a proposal of this product, not a rule of any utility.
/// </summary>
public static class TrainingScore
{
    /// <summary>Decision time that costs no points, for every customer who lost supply in a fault.</summary>
    public const double ThinkingMinutes = 5;
    private const double QuickMinutes = 2, SlowMinutes = 10;
    private const double OverMinutes = 15;
    private static readonly TimeSpan SecuredWithin = TimeSpan.FromMinutes(10);

    public static TrainingGrade Grade(TrainingRecord r)
    {
        var marks = new List<TrainingMark>();
        var affected = r.Faults.Sum(f => (double)f.Customers);
        if (r.Reference is { } reference && (affected > 0 || r.Trainee.CustomerMinutes > 0))
        {
            var (mine, best) = (r.CustomerMinutes, reference.CustomerMinutes);
            var target = best + affected * ThinkingMinutes;
            // No points for whoever is three times slower, and none when it is as bad as if nobody had done anything.
            var idle = r.Faults.Sum(f => f.Customers * (r.PlannedEnd - f.At).TotalMinutes);
            var none = Math.Min(3 * target, Math.Max(target, idle * 0.99));
            // With nobody affected by a fault, every interruption was made by hand.
            var share = mine <= target ? 1 : none <= target ? 0 : 1 - (mine - target) / (none - target);
            marks.Add(Mark(TrainingSkill.Restore, L("Vraćanje napajanja"), 50, share,
                L($"Izgubljeno {mine:N0} potrošač-minuta, sistem bi sam izgubio {best:N0}. Pun broj poena je do {target:N0}, a nula od {none:N0}.")));
        }
        // Whoever has not touched anything could not make a mistake either, and that is no merit.
        var idleAll = r.Faults.Count > 0 && r.Faults.All(f => f.FirstAction is null);
        var Idle = L("Posle kvara nije bilo nijedne radnje, pa nema ni poena.");
        if (r.Faults.Count > 0)
        {
            var delays = r.Faults.Select(f => ((f.FirstAction ?? r.End) - f.At).TotalMinutes).ToList();
            marks.Add(Mark(TrainingSkill.React, L("Prva radnja posle kvara"), 10, 1 - (delays.Average() - QuickMinutes) / (SlowMinutes - QuickMinutes),
                L($"Prosečno {delays.Average():0.0} min{(r.Faults.Count(f => f.FirstAction is null) is > 0 and var without ? L($", bez radnje kvarova: {without}") : "")}. Pun broj poena je do {QuickMinutes:0} min, a nula od {SlowMinutes:0} min.")));
            marks.Add(Mark(TrainingSkill.Interlock, L("Bez pokušaja da se uključi na kvar"), 15, idleAll ? 0 : r.Mistakes.Count switch { 0 => 1, 1 => 1 / 3.0, _ => 0 },
                idleAll && r.Mistakes.Count == 0 ? Idle : r.Mistakes.Count == 0 ? L("Nije bilo pokušaja.") : L($"Pokušaja: {r.Mistakes.Count}. Brava je svaki sprečila.")));
        }
        if (r.Reference is { } automatic && (r.Faults.Count > 0 || r.Trainee.Over > TimeSpan.Zero))
        {
            var over = Math.Max(0, (r.Trainee.Over - automatic.Over).TotalMinutes);
            marks.Add(Mark(TrainingSkill.Limits, L("Opterećenje i napon u granicama"), 10, idleAll ? 0 : 1 - over / OverMinutes,
                idleAll ? Idle : L($"Preko kritične granice {r.Trainee.Over.TotalMinutes:0} min, kod sistema {automatic.Over.TotalMinutes:0} min. Nula poena je od {OverMinutes:0} min razlike.")));
        }
        if (r.Faults.Where(f => f.Repaired >= SecuredWithin || f.Secured).ToList() is { Count: > 0 } repaired)
            marks.Add(Mark(TrainingSkill.Bans, L("Zabrane oko mesta rada"), 10, repaired.Count(f => f.Secured) / (double)repaired.Count,
                L($"Popravki: {repaired.Count}, a zabrane na svim aparatima oko kvara postavljene kod {repaired.Count(f => f.Secured)}.")));
        if (r.Calls.Count > 0)
            marks.Add(Mark(TrainingSkill.Calls, L("Prijave potrošača"), 5, r.Calls.Count(c => c.IsRight) / (double)r.Calls.Count,
                L($"Tačno {r.Calls.Count(c => c.IsRight)} od {r.Calls.Count}, bez odgovora {r.Calls.Count(c => c.Answer is null)}.")));

        var points = marks.Count == 0 ? 0 : 100.0 * marks.Sum(m => m.Points) / marks.Sum(m => m.Max);
        // An exercise that was left before everything happened does not show what it was made for.
        var seen = r.Happened.Count(h => h.Planned);
        if (seen >= r.PlannedEvents) return new((int)Math.Round(points), marks, r.Rest > TimeSpan.Zero && r.Trainee.OutAtEnd > 0
            ? L($"Vežba je završena {r.Rest.TotalMinutes:0} min pre planiranog kraja, dok je bez napona bilo {r.Trainee.OutAtEnd:N0} potrošača. Računa se kao da su ostali bez napona do tog kraja.") : null);
        return new((int)Math.Round(points * seen / r.PlannedEvents), marks, L($"Vežba je završena pre kraja. Desilo se {seen} od {r.PlannedEvents} događaja, pa je toliki i deo poena."));
    }

    private static TrainingMark Mark(TrainingSkill skill, string name, int max, double share, string why) => new(name, (int)Math.Round(max * Math.Clamp(share, 0, 1)), max, why) { Skill = skill };
}
