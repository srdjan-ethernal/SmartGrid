using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Since">When it was last moved according to the journal, null when that is not known.</param>
/// <param name="Words">What the journal says about it.</param>
public sealed record MovedSwitch(Switch Switch, bool Closed, DateTime? Since, string Words);

/// <summary>Switches that were moved for a reason that is over, and nobody has put them back.</summary>
public static class ForgottenState
{
    public const int AfterHours = 24;
    private const int EventsRead = 20;

    /// <summary>Empty while anything still explains the state: a fault, a plan, planned work, or a ban.</summary>
    public static async Task<IReadOnlyList<MovedSwitch>> FindAsync(DmsDb db, GridEngine engine, OperatingMode mode)
    {
        var s = engine.Snapshot;
        if (s.IsNormalState || s.Faults.Count > 0 || s.Plans.Any(p => p.IsActive) || s.Training is not null) return [];
        var (scope, now) = (engine.Scope, s.Time);
        var works = (await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.Status == WorkPlanStatus.Active).Select(p => p.Switches).ToListAsync()).SelectMany(x => x).ToHashSet();
        if (await db.Outages.AnyAsync(o => o.Scope == scope && o.EndedAt == null && o.Origin != OutageOrigin.Reported)) return [];
        List<MovedSwitch> found = [];
        foreach (var x in engine.Model.Switches.Where(x => s.Closed[x.Index] != x.NormallyClosed))
        {
            if (works.Contains(x.Id) || s.Tags[x.Index] is not null) continue;
            // Every entry about a move begins with the name of the switch; what only mentions it somewhere does not tell when it was moved.
            var events = await db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Time <= now && e.Text.StartsWith(x.Id)).OrderByDescending(e => e.Id).Take(EventsRead).Select(e => new { e.Time, e.Text, e.Severity, e.Source }).ToListAsync();
            var last = events.FirstOrDefault(e => e.Severity != Severity.Critical && (e.Text.Length == x.Id.Length || !char.IsLetterOrDigit(e.Text[x.Id.Length]) && e.Text[x.Id.Length] is not ('-' or '/' or ':')));
            found.Add(new(x, s.Closed[x.Index], last?.Time, last is null ? "" : $"{last.Text} ({last.Source})"));
        }
        // While somebody is still switching nothing has been forgotten.
        return found.Any(f => f.Since is { } t && now - t < TimeSpan.FromHours(AfterHours)) || found.All(f => f.Since is null) ? [] : [.. found.OrderBy(f => f.Since ?? DateTime.MaxValue)];
    }

    public static IReadOnlyList<string> Why(IReadOnlyList<MovedSwitch> moved, DateTime now)
    {
        List<string> why = [.. moved.Take(6).Select(m => m.Since is { } since ? L($"{Labels.Time(since)}, u dnevniku: {m.Words}.") : L($"{m.Switch.Id}: u dnevniku nema zapisa kada je pomeren."))];
        if (moved.Count > 6) why.Add(L($"I još aparata: {moved.Count - 6}."));
        why.Add(L("Nema kvara, plana, radova ni zabrane koji bi to objasnili."));
        return why;
    }
}

/// <summary>Remote switches that may not obey when they are needed.</summary>
public static class RemoteTrust
{
    public const int Years = 2, Shown = 15;
    /// <summary>The engine writes this as the source of everything the equipment has reported.</summary>
    private const string Equipment = "Oprema";

    public static async Task<IReadOnlyList<SwitchDoubt>> FindAsync(DmsDb db, GridEngine engine, OperatingMode mode)
    {
        var (now, model) = (engine.Snapshot.Time, engine.Model);
        var since = now.AddYears(-Years);
        var commands = await db.Commands.AsNoTracking().Where(c => c.Mode == mode && c.Time >= since && c.Time <= now && c.EndedAt != null).OrderBy(c => c.Id).Select(c => new { c.Switch, c.Time }).ToListAsync();
        if (commands.Count == 0) return [];
        // Commands do not keep their outcome. The journal does, in the same hour and with the name of the switch.
        var failures = (await db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Source == Equipment && e.Severity == Severity.Critical && e.Time >= since && e.Time <= now).Select(e => new { e.Time, e.Text }).ToListAsync())
            .SelectMany(e => e.Text.Split([' ', ',', ':', ';', '(', ')', '。', ',', ':'], StringSplitOptions.RemoveEmptyEntries).Select(w => (Word: w.TrimEnd('.'), e.Time))).ToLookup(x => x.Word, x => x.Time, StringComparer.OrdinalIgnoreCase);
        List<SwitchTry> tries = [];
        foreach (var own in commands.GroupBy(c => c.Switch, StringComparer.OrdinalIgnoreCase))
        {
            var times = own.Select(c => c.Time).ToList();
            for (var i = 0; i < times.Count; i++)
            {
                var until = i + 1 < times.Count && times[i + 1] < times[i].AddHours(1) ? times[i + 1] : times[i].AddHours(1);
                tries.Add(new(own.Key, times[i], failures[own.Key].Any(t => t >= times[i] && t < until)));
            }
        }
        return SwitchTrust.Find(tries, [.. model.Switches.Where(x => x.Remote && x.IsOperable).Select(x => x.Id)], commands.Min(c => c.Time), now);
    }

    public static IReadOnlyList<string> Why(SwitchDoubt d)
    {
        return [L($"Nije izvršio {d.Failed} od {d.Tries} komandi, a kod ostalih ne uspe {d.Usual:0%}."), L($"Poslednja komanda je bila {ShowDay(d.Last!.Value)}.")];
    }

    /// <summary>Those nobody has tried for long, all together: one round of commands from the centre tries them all.</summary>
    public static IReadOnlyList<string> Why(IReadOnlyList<SwitchDoubt> unused, GridModel model)
    {
        // A switch that is normally open is closed only when supply has to come from the other side.
        var ties = unused.Where(d => model.FindSwitch(d.Switch) is >= 0 and var i && !model.Switches[i].NormallyClosed).ToList();
        string Names(IReadOnlyList<SwitchDoubt> some) => string.Join(", ", some.Take(Shown).Select(d => d.Switch)) + (some.Count > Shown ? "…" : "");
        List<string> why = [];
        if (ties.Count > 0) why.Add(L($"Prvo ovi, preko njih dolazi rezervno napajanje: {Names(ties)}."));
        if (unused.Except(ties).ToList() is { Count: > 0 } rest) why.Add(L($"Zatim: {Names(rest)}."));
        why.Add(L($"Bez ijedne komande otkad se vodi evidencija: {unused.Count(d => d.Last is null)}."));
        return why;
    }

    public static OrderInput Draft(SwitchDoubt d) => new()
    {
        Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = d.Switch, Title = L($"Provera daljinskog upravljanja {d.Switch}"),
        Description = string.Join(" ", Why(d)) + " " + L("Proveri pogon, napajanje pogona, pomoćne kontakte i vezu, pa probaj komandu iz centra."),
    };
}

/// <param name="Usual">In the middle, the time without supply of faults at that time.</param>
public sealed record BusyTime(FaultTime Time, TimeSpan? Usual);

/// <param name="Others">The same for all faults together.</param>
public sealed record BusyTimes(IReadOnlyList<BusyTime> Times, int Faults, TimeSpan? Others, bool Months);

/// <summary>When crews are needed the most, from the faults of the last years.</summary>
public static class FaultHours
{
    public const int Years = 3;

    public static async Task<BusyTimes> FindAsync(DmsDb db, string scope, DateTime now)
    {
        var since = now.AddYears(-Years);
        var rows = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.StartedAt >= since && o.StartedAt <= now && o.PlannedOrderId == null && o.Cause != OutageCause.Planned && o.Origin != OutageOrigin.Switching)
            .Select(o => new { o.StartedAt, o.EndedAt }).ToListAsync();
        if (rows.Count == 0) return new([], 0, null, false);
        var begun = rows.Min(r => r.StartedAt);
        var found = FaultTimes.Find([.. rows.Select(r => r.StartedAt)], begun, now);
        TimeSpan? Middle(Func<DateTime, bool> which)
        {
            var lengths = rows.Where(r => which(r.StartedAt) && r.EndedAt - r.StartedAt > GridEngine.SustainedInterruption).Select(r => r.EndedAt!.Value - r.StartedAt).Order().ToList();
            return lengths.Count < 5 ? null : lengths[lengths.Count / 2];
        }
        bool In(FaultTime t, DateTime at) => t.Month is { } month ? at.Month == month : at.Hour / FaultTimes.PartHours * FaultTimes.PartHours == t.Hour && at.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday == t.Weekend;
        return new([.. found.Select(t => new BusyTime(t, Middle(at => In(t, at))))], rows.Count, Middle(_ => true), (now - begun).TotalDays >= FaultTimes.DaysForMonths);
    }

    public static string Name(FaultTime t) => t.Month is { } month ? L($"Mesec: {System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(month)}")
        : t.Weekend ? L($"Vikend, {t.Hour}–{t.Hour + FaultTimes.PartHours} h") : L($"Radni dan, {t.Hour}–{t.Hour + FaultTimes.PartHours} h");
}
