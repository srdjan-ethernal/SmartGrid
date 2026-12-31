using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>
/// Writes a first version of the note for the next shift, from what is written down anyway. The dispatcher reads it, corrects it and
/// adds what only a person knows. The draft is kept beside the final note, as an example of what was missing.
/// </summary>
public sealed class HandoverWriter(AccessGuard guard, DutyRoster roster, GridEngine engine, IDbContextFactory<DmsDb> factory, OutageReports outages, ProposalDesk proposals, ModelBook book)
{
    /// <summary>No longer than the note itself may be.</summary>
    public const int MaxLength = 4000;
    private const int Most = 8;

    /// <returns>Null without the right to write a handover.</returns>
    public async Task<string?> DraftAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return null;
        var s = engine.Snapshot;
        var (scope, now) = (engine.Scope, s.Time);
        // The grid may have its own time, so the length of the shift counts, not the hour at which it began.
        var length = roster.State.OnDuty.FirstOrDefault(d => d.UserName == user.UserName) is { } duty ? GridStore.Now - duty.From : TimeSpan.FromHours(8);
        var from = now - TimeSpan.FromHours(Math.Clamp(length.TotalHours, 1, 24));

        await using var db = await factory.CreateDbContextAsync();
        var running = await outages.RunningAsync(scope);
        var estimates = await outages.EstimatesAsync(scope, now);
        var active = await db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).ToListAsync();
        List<string> text = [];
        void Section(string title, IEnumerable<string> lines)
        {
            var all = lines.ToList();
            if (all.Count == 0) return;
            if (text.Count > 0) text.Add("");
            text.Add(title);
            text.AddRange(all.Take(Most).Select(l => "– " + l));
            if (all.Count > Most) text.Add("– " + L($"i još {all.Count - Most}"));
        }

        var dark = running.Sum(o => o.CustomersOut);
        if (running.Count == 0) text.Add(L("Nema prekida u toku."));
        Section(L($"Prekida u toku: {running.Count}, bez napona {dark:N0} potrošača."), running.OrderByDescending(o => o.CustomersOut).Select(o =>
        {
            var order = active.Where(x => x.OutageId == o.Id).MaxBy(x => x.Status);
            var work = order is null ? L("nalog nije otvoren") : order.Crew is null ? L($"nalog {order.Id} nema ekipu") : L($"nalog {order.Id}, {order.Crew.Name}: {order.Status.Text().ToLowerInvariant()}");
            var back = o.EstimatedAt is { } at ? L($"povratak oko {at:HH:mm} (dispečer)") : estimates.GetValueOrDefault(o.Id) is { } e ? L($"povratak oko {e.Expected:HH:mm} (procena sistema)") : L("bez procene povratka");
            return L($"Prekid {o.Id}, {(o.Feeder == "" ? o.Device : o.Feeder)}, od {ShowShortTime(o.StartedAt)}: {o.CustomersOut:N0} potrošača bez napona; {work}; {back}.");
        }));
        Section(L("Zapelo je:"), s.Alarms.Where(a => a.Active && a.Key.StartsWith(GridEngine.StuckPrefix, StringComparison.Ordinal)).OrderByDescending(a => a.Severity).Select(a => a.Text));

        var ended = await db.Outages.AsNoTracking().CountAsync(o => o.Scope == scope && o.EndedAt >= from);
        var opened = await db.Orders.AsNoTracking().CountAsync(o => o.Scope == scope && o.CreatedAt >= from);
        var closed = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= from).Select(o => new { o.Id, o.Element, o.Result }).ToListAsync();
        Section(L("U ovoj smeni:"), [L($"Završeno prekida: {ended}. Otvoreno naloga: {opened}, završeno: {closed.Count}.")]);
        if (closed.Count > 0 && book.Shown(LanguageTasks.Name))
        {
            var read = await book.OfAsync(scope, "note", [.. closed.Select(o => o.Id.ToString())]);
            Section(L("Popravljeno samo privremeno ili nije završeno:"), closed.Where(o => ModelBook.Note(read.GetValueOrDefault(o.Id.ToString())) is { } n && (n.State != "fixed" || n.Follow))
                .Select(o => L($"Nalog {o.Id}{(o.Element == "" ? "" : ", " + o.Element)}: {OutageDesk.Clip(o.Result, 160)}")));
        }

        var until = now.AddHours(12);
        Section(L("U narednih 12 sati:"), active.Where(o => o.NeedsIsolation && o.PlannedFrom >= now && o.PlannedFrom < until).OrderBy(o => o.PlannedFrom)
            .Select(o => L($"Planirani rad {o.Id} ({o.Title}) počinje {ShowShortTime(o.PlannedFrom)}."))
            .Concat(s.Expected.OrderBy(x => x.At).Select(x => L($"Oko {ShowShortTime(x.At)} se očekuje {x.Text}."))));

        if (await proposals.ViewAsync() is { } view)
            Section(L("Uradi prvo:"), view.Items.Where(p => p.Level < ProposalLevel.Week && p.Kind != "overload").Take(5).Select(p => p.Title + "."));
        return OutageDesk.Clip(string.Join("\n", text), MaxLength);
    }
}
