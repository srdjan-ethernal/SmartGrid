namespace SmartGrid.Core;

/// <summary>What an exercise asks of the dispatcher. The same everywhere, whatever language the marks are written in.</summary>
public enum TrainingSkill { Restore, React, Interlock, Limits, Bans, Calls }

/// <param name="Share">Points won of those possible, on average.</param>
/// <param name="Runs">Exercises it was seen in.</param>
public sealed record TrainingNeed(TrainingSkill Skill, double Share, int Runs);

/// <summary>What somebody should practise next, from the points of the last exercises.</summary>
public static class TrainingNeeds
{
    public const int LastRuns = 5, LeastRuns = 2;
    /// <summary>Above this nothing is worth a special exercise.</summary>
    public const double Enough = 0.7;

    public static string Text(TrainingSkill skill) => skill switch
    {
        TrainingSkill.Restore => L("brže vraćanje napajanja"), TrainingSkill.React => L("brza prva radnja posle kvara"), TrainingSkill.Interlock => L("ne uključiti na kvar"),
        TrainingSkill.Limits => L("opterećenje i napon u granicama"), TrainingSkill.Bans => L("zabrane oko mesta rada"), _ => L("procena prijava potrošača"),
    };

    /// <param name="grades">Of one person, the newest first.</param>
    /// <returns>The weakest first; empty when everything goes well or too little is known.</returns>
    public static IReadOnlyList<TrainingNeed> Find(IEnumerable<TrainingGrade> grades) =>
        [.. grades.Take(LastRuns).SelectMany(g => g.Marks.Where(m => m.Max > 0)).GroupBy(m => m.Skill)
            .Select(g => new TrainingNeed(g.Key, g.Average(m => (double)m.Points / m.Max), g.Count())).Where(n => n.Runs >= LeastRuns && n.Share < Enough).OrderBy(n => n.Share).ThenBy(n => n.Skill)];
}
