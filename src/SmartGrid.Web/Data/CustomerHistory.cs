using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record CustomerLoss(int Outage, DateTime From, DateTime? To, OutageCause Cause, bool Planned);

/// <summary>Everything that is written down about the supply of one customer in a period, and the answer to a complaint made of it.</summary>
/// <param name="Point">The number of the metering point, empty when only the station is known.</param>
/// <param name="Losses">Longer than three minutes, and the one that still lasts.</param>
/// <param name="Short">Up to three minutes.</param>
/// <param name="Unsure">Outages of a part of the station, where it is not known whether the customer was on that part.</param>
/// <param name="MeterOnly">When the meter of the customer reported a loss that is not in the records.</param>
/// <param name="Works">When repairs and maintenance at the station and the sections around it were finished.</param>
/// <param name="Next">Planned work that has been announced.</param>
public sealed record CustomerPast(DateTime From, DateTime To, string Point, string Station, IReadOnlyList<CustomerLoss> Losses, int Short, int Unsure, IReadOnlyList<DateTime> MeterOnly,
    IReadOnlyList<DateTime> Works, (DateTime From, DateTime To)? Next)
{
    /// <summary>In the language of the customer. Without the names of stations and numbers of outages, which mean nothing to people.</summary>
    public string Text(string code) => Lang.In(code, () => string.Join(" ", Lines()));

    private IEnumerable<string> Lines()
    {
        yield return Point == "" ? L($"Proverili smo šta je zabeleženo u Vašem delu mreže od {ShowDay(From)} do {ShowDay(To)}.") : L($"Proverili smo šta je zabeleženo na Vašem mernom mestu od {ShowDay(From)} do {ShowDay(To)}.");
        var ended = Losses.Where(l => l.To is not null).ToList();
        if (Losses.Count == 0)
        {
            yield return L("U tom periodu nije zabeležen nijedan prekid duži od tri minuta.");
            yield return L("Ako ste ipak ostajali bez struje, pošaljite nam dan i približno vreme, pa ćemo proveriti brojilo i priključak.");
        }
        if (ended.Count > 0)
        {
            var longest = ended.MaxBy(l => l.To!.Value - l.From)!;
            yield return L($"Broj prekida dužih od tri minuta: {ended.Count}. Zajedno su trajali {OutageStory.OutageLength(Sum(ended))}.");
            if (ended.Count > 1) yield return L($"Najduži je bio {ShowDay(longest.From)} i trajao je {OutageStory.OutageLength(longest.To!.Value - longest.From)}.");
            if (ended.Count(l => l.Planned) is var planned and > 0) yield return L($"Od toga zbog planiranih radova: {planned}.");
            var causes = ended.Where(l => !l.Planned && l.Cause != OutageCause.Unknown).GroupBy(l => l.Cause).OrderByDescending(g => g.Count()).Select(g => $"{g.Key.Text()} ({g.Count()})").ToList();
            if (causes.Count > 0) yield return L($"Utvrđeni uzroci kvarova: {string.Join(", ", causes)}.");
        }
        if (Losses.Any(l => l.To is null)) yield return L("Jedan prekid još traje i na njemu se radi.");
        if (Short > 0) yield return L($"Broj kratkih prekida, do tri minuta: {Short}.");
        if (Works.Count > 0) yield return L($"Broj završenih radova na mreži oko Vas: {Works.Count}, poslednji {ShowDay(Works.Max())}.");
        if (Next is { } next) yield return L($"Sledeći planirani radovi su {ShowDay(next.From)} od {next.From:HH:mm} do {next.To:HH:mm}.");
        if (Losses.Count > 0) yield return L("Žao nam je zbog neprijatnosti.");
    }

    /// <summary>Two outages at the same time are one time without supply.</summary>
    internal static TimeSpan Sum(IEnumerable<CustomerLoss> losses)
    {
        var (total, until) = (TimeSpan.Zero, DateTime.MinValue);
        foreach (var l in losses.Where(l => l.To is not null).OrderBy(l => l.From))
        {
            var from = l.From > until ? l.From : until;
            if (l.To!.Value <= from) continue;
            total += l.To.Value - from;
            until = l.To.Value;
        }
        return total;
    }
}

public sealed class CustomerHistoryDesk(AccessGuard guard, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MaxLength = 2000;
    public static readonly IReadOnlyList<int> Months = [3, 6, 12, 36];

    /// <param name="point">From the bill. When it is not on the list, the station counts.</param>
    public async Task<(CustomerPast? Past, string Problem)> FindAsync(string point, string station, int months)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return (null, OutageDesk.Denied.Message);
        if (!Months.Contains(months)) months = 12;
        point = point.Trim();
        await using var db = await factory.CreateDbContextAsync();
        var known = point == "" ? null : await db.MeteringPoints.AsNoTracking().FirstOrDefaultAsync(p => p.Number == point);
        if (known is null && station.Trim() == "") return (null, point == "" ? L("Upiši merno mesto ili stanicu.") : L("Ovog mernog mesta nema u spisku iz obračuna. Upiši stanicu."));
        var wanted = known?.Station ?? station.Trim();
        if (engine.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, wanted, StringComparison.OrdinalIgnoreCase)) is not { } bus) return (null, L($"Stanica „{wanted}“ ne postoji u mreži."));
        var (scope, now, low, id) = (engine.Scope, engine.Snapshot.Time, known?.LowFeeder ?? "", bus.Id);
        var since = now.Date.AddMonths(-months);

        var rows = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && (o.EndedAt == null || o.EndedAt >= since) && o.StartedAt <= now).SelectMany(o => o.Stations, (o, s) => new { o.Id, o.Origin, o.LowFeeder, o.Cause, o.PlannedOrderId, s.Station, s.From, s.To })
            .Where(x => x.Station == id && (x.To == null || x.To >= since)).OrderBy(x => x.From).ToListAsync();
        // A fault in the low-voltage network takes only a part of the customers of the station.
        bool Mine(OutageOrigin origin, string feeder) => origin != OutageOrigin.Reported || feeder != "" && feeder == low;
        var sure = rows.Where(r => Mine(r.Origin, r.LowFeeder)).ToList();
        var unsure = rows.Count(r => !Mine(r.Origin, r.LowFeeder) && (r.LowFeeder == "" || low == ""));
        var all = sure.Select(r => new CustomerLoss(r.Id, r.From, r.To, r.Cause, r.Cause == OutageCause.Planned || r.PlannedOrderId is not null)).ToList();
        var lasting = all.Where(l => (l.To ?? now) - l.From > GridEngine.SustainedInterruption || l.To is null).ToList();

        List<DateTime> own = [];
        if (known is not null)
        {
            var off = await db.MeterEvents.AsNoTracking().Where(e => e.Number == point && e.Signal == MeterSignal.PowerOff && e.At >= since && e.At <= now).OrderBy(e => e.At).Select(e => e.At).Take(1000).ToListAsync();
            own = [.. off.Where(t => !rows.Any(r => t >= r.From.AddMinutes(-10) && t <= (r.To ?? now).AddMinutes(10)))];
        }
        var model = engine.Model;
        List<string> around = [id, .. model.Branches.Where(b => b.From == bus.Index || b.To == bus.Index).Select(b => b.Id)];
        var works = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && (o.Kind == OrderKind.Repair || o.Kind == OrderKind.Maintenance) && o.FinishedAt >= since && around.Contains(o.Element)).Select(o => o.FinishedAt!.Value).ToListAsync();
        // Only what has already been announced to everybody may be promised here.
        var plans = await db.WorkPlans.AsNoTracking().Where(p => p.Scope == scope && p.NoticeAt != null && p.Status == WorkPlanStatus.Approved).ToListAsync();
        var next = plans.Select(p => p.Program).OfType<WorkProgram>().Where(p => p.From > now && p.Dark.Any(d => d.Id == id)).OrderBy(p => p.From).FirstOrDefault();
        return (new(since, now, known is null ? "" : point, id, lasting, all.Count - lasting.Count, unsure, own, works, next is null ? null : (next.From, next.To)), "");
    }

    /// <summary>The answer as it was sent, next to what the system has written. An example without the number of the metering point.</summary>
    public async Task<CommandResult> KeepAsync(CustomerPast past, string code, string text)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return OutageDesk.Denied;
        if (text.Trim() == "") return new(false, L("Odgovor je prazan."));
        var offered = past.Text(code);
        var final = OutageDesk.Clip(text.Trim(), MaxLength);
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "reply", $"reply:{past.Station}:{engine.Snapshot.Time:yyyyMMddHHmmss}", L($"Odgovor na prigovor, {past.Station}"), final,
            new { language = code, offered, losses = past.Losses.Count, shorts = past.Short, meter_only = past.MeterOnly.Count }, final == offered.Trim()));
        await db.SaveChangesAsync();
        return new(true, L("Odgovor je sačuvan. Sistem ga ne šalje sam, pošalji ga potrošaču kako inače šalješ."));
    }
}
