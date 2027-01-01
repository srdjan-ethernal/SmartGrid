using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>What the past says about returning the supply before the fault has been found.</summary>
/// <param name="Danger">Stations of this outage from which danger has been reported. Then the figures do not matter.</param>
/// <param name="Lately">Trips of the same breaker in the last day, with this one.</param>
public sealed record ReturnAdvice(string Device, ReturnOdds Odds, IReadOnlyList<string> Danger, int Lately)
{
    public const int Years = 5, LatelyHours = 24;

    public bool Against => Danger.Count > 0 || Lately >= 3 || Odds.Share < 0.5;

    public string Verdict => Danger.Count > 0 ? L($"Ne vraćaj napon. Prijavljena je opasnost kod: {string.Join(", ", Danger)}. Prvo neka ekipa proveri.")
        : Lately >= 3 ? L("Kvar verovatno još postoji. Prvo nađi i odvoji deonicu u kvaru.")
        : Odds.Share < 0.5 ? L("Češće ponovo ispadne nego što ostane. Prvo nađi i odvoji deonicu u kvaru.")
        : L("Češće ostane nego što ponovo ispadne. Pre komande proveri prijave i da li neko radi na vodu.");

    public IReadOnlyList<string> Why
    {
        get
        {
            List<string> why = [];
            if (Odds.Tries > 0) why.Add(L($"{Device}: napon je vraćan bez popravke {Odds.Tries} puta, a ostao je {Odds.Stayed} puta."));
            if (!Odds.Own) why.Add(L("To je premalo za ocenu, pa se gledaju i ostali izvodi."));
            if (Odds.Others > 0) why.Add(L($"Na ostalim izvodima ostao je u {(double)Odds.OthersStayed / Odds.Others:0%} slučajeva, od {Odds.Others}."));
            if (Lately >= 2) why.Add(L($"Ispada za {LatelyHours} sata: {Lately}."));
            return why;
        }
    }

    /// <returns>Null once the place of the fault is known, or when it is not a trip, or when too little has happened before.</returns>
    public static async Task<ReturnAdvice?> FindAsync(DmsDb db, GridEngine engine, OutageRow outage)
    {
        if (outage is not { Origin: OutageOrigin.Trip, EndedAt: null, Section: null, RepairedAt: null, PlannedOrderId: null } || outage.Device == "") return null;
        var (scope, now, since, id) = (outage.Scope, engine.Snapshot.Time, outage.StartedAt.AddYears(-Years), outage.Id);
        var rows = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.Id != id && o.Origin == OutageOrigin.Trip && o.Device != "" && o.StartedAt >= since && o.StartedAt <= now)
            .Select(o => new { o.Id, o.Device, o.StartedAt, o.EndedAt, o.RepairedAt, o.Section, o.Note }).ToListAsync();
        // The end of these was not seen, so nobody knows what happened then. The text may be in any of the languages.
        var lost = Lang.All.Select(l => Lang.In(l.Code, () => L(" Praćenje je prestalo zbog promene mreže, pa stvarni kraj nije zabeležen.")).Trim()).ToList();
        // A command that closed the breaker and gave supply to nobody.
        var mode = scope == "live" ? OperatingMode.Live : OperatingMode.Simulation;
        var breakers = rows.Select(r => r.Device).Distinct().ToList();
        var commands = (await db.Commands.AsNoTracking().Where(c => c.Mode == mode && c.Close && c.Time >= since && c.Time <= now && c.EndedAt != null && breakers.Contains(c.Switch)).Select(c => new { c.Switch, c.Time }).ToListAsync())
            .ToLookup(c => c.Switch, c => c.Time, StringComparer.OrdinalIgnoreCase);
        List<PastTrip> trips = [];
        foreach (var r in rows)
        {
            var tried = commands[r.Device].Where(t => t > r.StartedAt && (r.EndedAt is not { } end || t < end.AddMinutes(-1))).ToList();
            if (tried.Count > 0)
            {
                var back = (await db.Outages.AsNoTracking().Where(o => o.Id == r.Id).SelectMany(o => o.Stations).Where(s => s.To != null).Select(s => s.To!.Value).ToListAsync());
                tried.RemoveAll(t => back.Any(b => b >= t.AddSeconds(-5) && b <= t.AddMinutes(1)));
            }
            // With the place known the supply came back around the fault, so that was not a try either.
            trips.Add(new(r.Device, r.StartedAt, lost.Any(r.Note.Contains) ? null : r.EndedAt, r.RepairedAt is not null || r.Section is not null, tried.Count));
        }
        // This one is a trip too: it may be what followed the last return.
        trips.Add(new(outage.Device, outage.StartedAt, null, false));
        if (ReturnTries.Of(trips, outage.Device) is not { } odds) return null;
        var stations = outage.Stations.Select(s => s.Station).Distinct().ToList();
        var danger = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ClosedAt == null && c.Kind == CallKind.Danger && stations.Contains(c.Station)).Select(c => c.Station).Distinct().OrderBy(x => x).ToListAsync();
        var lately = now.AddHours(-LatelyHours);
        return new(outage.Device, odds, danger, 1 + rows.Count(r => r.Device == outage.Device && r.StartedAt >= lately));
    }
}
