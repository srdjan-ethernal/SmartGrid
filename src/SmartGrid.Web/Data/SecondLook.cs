using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <param name="Grave">People may be hurt.</param>
public sealed record LookFinding(string Kind, string Text, bool Grave);

/// <summary>
/// A second pair of eyes before a command: what people have written down that the calculation cannot know. A wire reported on the ground
/// where the voltage is about to return, a crew at work, somebody on a medical device. It never stops the command, it only says so.
/// </summary>
public sealed class SecondLook(IDbContextFactory<DmsDb> factory, ModelBook book)
{
    public const int Shown = 6, TripHours = 24, RepairDays = 60;

    public async Task<IReadOnlyList<LookFinding>> FindAsync(GridEngine engine, int sw, bool close)
    {
        var (model, s) = (engine.Model, engine.Snapshot);
        if (model.IsSupplySwitch(sw)) return [];
        var after = s.Closed.ToArray();
        after[sw] = close;
        var (was, will) = (Topology.Trace(model, s.Closed), Topology.Trace(model, after));
        var gained = model.Buses.Where(b => !was.IsLive(b.Index) && will.IsLive(b.Index)).Select(b => b.Id).ToHashSet();
        var lost = model.Buses.Where(b => was.IsLive(b.Index) && !will.IsLive(b.Index)).Select(b => b.Id).ToHashSet();
        var sections = model.Branches.Where(b => !was.IsLive(model.BranchNode(b.Index)) && will.IsLive(model.BranchNode(b.Index))).Select(b => b.Id).ToHashSet();
        List<LookFinding> found = [];
        var (scope, now) = (engine.Scope, s.Time);
        await using var db = await factory.CreateDbContextAsync();

        if (gained.Count > 0 || lost.Count > 0)
        {
            var calls = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ClosedAt == null).OrderByDescending(c => c.Id).Take(500).ToListAsync();
            foreach (var c in calls)
            {
                var (back, gone) = (gained.Contains(c.Station), lost.Contains(c.Station));
                if (!back && !gone) continue;
                var said = c.Note == "" || !book.Shown(LanguageTasks.Name) ? null : LanguageRules.Call(c.Note);
                if (back && (c.Kind == CallKind.Danger || said is { Danger: true }))
                    found.Add(new("danger", L($"Kod {c.Station} je prijavljena opasnost: „{OutageDesk.Clip(c.Note, 120)}“. Ova komanda tamo vraća napon."), true));
                else if (gone && said is { Medical: true })
                    found.Add(new("medical", L($"Kod {c.Station} neko zavisi od medicinskog uređaja: „{OutageDesk.Clip(c.Note, 120)}“."), true));
            }
        }
        if (gained.Count > 0 || sections.Count > 0)
        {
            var working = await db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope && o.Status == OrderStatus.Working).ToListAsync();
            found.AddRange(working.Where(o => gained.Contains(o.Element) || sections.Contains(o.Element))
                .Select(o => new LookFinding("crew", L($"{o.Crew?.Name ?? L("Ekipa")} radi kod {o.Element} po nalogu {o.Id}. Ova komanda tamo vraća napon."), true)));
            if (sections.Count > 0 && book.Shown(LanguageTasks.Name))
            {
                var since = now.AddDays(-RepairDays);
                var names = sections.ToList();
                var repairs = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.Result != "" && o.FinishedAt >= since && names.Contains(o.Element)).ToListAsync())
                    .GroupBy(o => o.Element).Select(g => g.MaxBy(o => o.Id)!).Where(o => LanguageRules.Note(o.Result).State != "fixed");
                found.AddRange(repairs.Select(o => new LookFinding("repair", L($"Na {o.Element} je popravka samo privremena ili nije završena (nalog {o.Id}): „{OutageDesk.Clip(o.Result, 120)}“."), false)));
            }
        }
        if (lost.Count > 0)
        {
            var names = lost.ToList();
            var key = await db.KeyCustomers.AsNoTracking().Where(k => names.Contains(k.Station)).OrderBy(k => k.Name).ToListAsync();
            if (key.Count > 0) found.Add(new("key", L($"Bez napona ostaju i važni potrošači: {string.Join(", ", key.Take(4).Select(k => $"{k.Name} ({k.Station})"))}{(key.Count > 4 ? L($" i još {key.Count - 4}") : "")}."), false));
        }
        if (close)
        {
            var (name, since) = (model.Switches[sw].Id, now.AddHours(-TripHours));
            var trips = await db.Outages.AsNoTracking().CountAsync(o => o.Scope == scope && o.Origin == OutageOrigin.Trip && o.Device == name && o.StartedAt >= since);
            if (trips >= 2) found.Add(new("trips", L($"{name} je ispao {trips} puta za {TripHours} sata. Kvar verovatno još postoji."), false));
        }
        return [.. found.OrderByDescending(f => f.Grave).Take(Shown)];
    }

    /// <summary>What the dispatcher did after he had been told, as an example for later.</summary>
    public async Task KeepAsync(GridEngine engine, string user, int sw, bool close, IReadOnlyList<LookFinding> found, bool went)
    {
        var name = engine.Model.Switches[sw].Id;
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user, "look", $"look:{name}", $"{(close ? "close" : "open")} {name}", string.Join("\n", found.Select(f => f.Text)), new { kinds = found.Select(f => f.Kind).Distinct() }, !went, null, "went_on"));
        await db.SaveChangesAsync();
    }
}
