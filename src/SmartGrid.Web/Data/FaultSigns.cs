using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>Feeders whose short interruptions have become frequent, from the records of outages.</summary>
public static class FaultSigns
{
    private const int Years = 3;

    public static async Task<IReadOnlyList<FaultOmen>> FindAsync(DmsDb db, GridEngine engine)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddYears(-Years);
        // What others have done, or the utility itself, announces nothing.
        var rows = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.Origin == OutageOrigin.Trip && o.Feeder != "" && o.StartedAt >= since && o.StartedAt <= now
                && o.PlannedOrderId == null && o.Cause != OutageCause.Planned && o.Cause != OutageCause.ThirdParty && o.Cause != OutageCause.Upstream && o.Cause != OutageCause.HumanError)
            .Select(o => new { o.Feeder, o.StartedAt, o.EndedAt }).ToListAsync();
        if (rows.Count == 0) return [];
        var begun = await db.Outages.Where(o => o.Scope == scope).MinAsync(o => o.StartedAt);
        var known = engine.Model.Feeders.Select(f => f.Id).ToHashSet();
        return FaultOmens.Find([.. rows.Where(r => known.Contains(r.Feeder)).Select(r => new FeederTrip(r.Feeder, r.StartedAt, (r.EndedAt ?? now) - r.StartedAt <= GridEngine.SustainedInterruption))], known.Count, begun, now);
    }

    public static IReadOnlyList<string> Why(FaultOmen o)
    {
        List<string> why =
        [
            L($"Kratki prekidi u {o.Days.Count} različita dana za {FaultOmens.Window} dana: {string.Join(", ", o.Days.Select(d => ShowShort(DateOnly.FromDateTime(d))))}. Obično ih je {o.Usual:0.0}."),
        ];
        why.Add(o.Before == 0 ? L("U zapisima još nema ranijih ovakvih nizova, pa se ne zna koliko često se ovo obistini.")
            : L($"Ranijih ovakvih nizova je bilo {o.Before}, a posle {o.Followed} je u narednih {FaultOmens.Window} dana došao dug prekid na istom izvodu."));
        return why;
    }
}
