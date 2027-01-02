using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Components.Grid;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>An order in the plan of the day.</summary>
/// <param name="Offered">The crew the system has chosen before anybody moved anything.</param>
/// <param name="Moved">The dispatcher has chosen the crew himself.</param>
public sealed record PlannedStop(OrderRow Order, DayStop Stop, int Offered, bool Moved)
{
    /// <summary>The crew has it already, so there is nothing to accept.</summary>
    public bool Given => Order.CrewId is not null;
    /// <summary>An order that has only made room for another one was not corrected by anybody.</summary>
    public bool Kept(int crew) => !Moved || Offered == crew;
}

/// <param name="Note">Where the crew starts from.</param>
public sealed record CrewDay(CrewRow Crew, DateTime Free, string Note, IReadOnlyList<PlannedStop> Stops)
{
    public double Km => Stops.Sum(s => s.Stop.Km ?? 0);
}

public sealed record DayPlanView(DateTime From, DateTime To, IReadOnlyList<CrewDay> Crews, IReadOnlyList<(OrderRow Order, string Why)> Left, IReadOnlyList<CrewRow> All, string Basis)
{
    public int Waiting => Crews.Sum(c => c.Stops.Count(s => !s.Given));
}

/// <summary>
/// Proposes who does what today: the orders that wait for a crew, shared among the crews by urgency, distance and the time such work
/// usually takes. The dispatcher moves what he knows better, and accepts. What he has moved is kept as an example.
/// </summary>
public sealed class DayPlanDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkOrders orders)
{
    public const int MostOrders = 200, HistoryDays = 365, LeastCases = 5;
    /// <summary>Instead of a crew: not today.</summary>
    public const int NotToday = 0;

    /// <summary>Our assumption for work of which there is too little history.</summary>
    internal static TimeSpan Usual(OrderKind kind) => TimeSpan.FromMinutes(kind switch { OrderKind.Repair or OrderKind.Maintenance => 120, OrderKind.Connection => 90, OrderKind.Inspection => 45, _ => 60 });

    /// <summary>The working day that begins now, to the next quarter of an hour.</summary>
    public (DateTime From, DateTime To) Today()
    {
        var now = engine.Snapshot.Time;
        var from = now.Date + TimeSpan.FromMinutes(Math.Ceiling(now.TimeOfDay.TotalMinutes / 15) * 15);
        return (from, from.AddHours(8));
    }

    /// <param name="moved">By order: the crew the dispatcher wants, or <see cref="NotToday"/>.</param>
    /// <returns>Null without the right to give out orders.</returns>
    public async Task<DayPlanView?> ViewAsync(DateTime from, DateTime to, IReadOnlyDictionary<int, int>? moved = null)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        var model = engine.Model;
        var (marks, speed, active) = await orders.CrewPictureAsync();
        var crews = (await orders.CrewsAsync()).Where(c => c.Active).ToList();
        Dictionary<OrderKind, (TimeSpan Length, int Cases)> usual;
        await using (var db = await factory.CreateDbContextAsync()) usual = await LengthsAsync(db, engine);
        TimeSpan LengthOf(OrderRow o) => o is { PlannedFrom: { } a, PlannedTo: { } b } && b > a && b - a <= TimeSpan.FromHours(12) ? b - a : usual.GetValueOrDefault(o.Kind).Length is { Ticks: > 0 } known ? known : Usual(o.Kind);
        DiagramPoint? PlaceOf(OrderRow o) => model.Map is { } map && GridElement.Find(model, o.Element) is { } e ? map.At(model, e) : null;

        // Where every crew will be, and when it is free of what it does now.
        List<(DayCrew Day, CrewRow Row, string Note)> free = [];
        foreach (var crew in crews)
        {
            var busy = active.Where(o => o.CrewId == crew.Id && o.Status is OrderStatus.Working or OrderStatus.EnRoute && o.CrewId == crew.Id).MaxBy(o => o.Status);
            if (busy is not null)
            {
                var end = busy.PlannedTo is { } planned && planned > from ? planned : (busy.StartedAt ?? from) + LengthOf(busy);
                if (end < from) end = from;
                free.Add((new(crew.Id, end, PlaceOf(busy)), crew, L($"Radi po nalogu {busy.Id}, slobodna oko {end:HH:mm}.")));
            }
            else if (marks.Crews.FirstOrDefault(m => m.Crew.Id == crew.Id) is { At: { } at, Element: { } element })
                free.Add((new(crew.Id, from, at), crew, L($"Polazi od: {element.Name}.")));
            else free.Add((new(crew.Id, from, null), crew, L("Mesto nije poznato, za prvi put se računa 20 minuta.")));
        }

        // Nobody is sent to one more job after a long day, if it can be helped.
        foreach (var t in await orders.TiredAsync())
            if (free.FindIndex(f => f.Row.Id == t.Crew.Id) is >= 0 and var at)
            {
                var until = from.AddHours(Math.Max(0, CrewHours.Most - t.Hours));
                free[at] = (free[at].Day with { Until = until }, free[at].Row, $"{free[at].Note} {(until > from ? L($"Na poslu je već {t.Hours:0.0} h, pa nov posao dobija samo do {until:HH:mm}.") : L($"Na poslu je već {t.Hours:0.0} h, pa ne dobija nov posao."))}");
            }

        List<DayJob> jobs = [];
        List<(OrderRow, string)> left = [];
        var rows = active.Where(o => o.Status is OrderStatus.Open or OrderStatus.Assigned).ToDictionary(o => o.Id);
        foreach (var o in rows.Values)
        {
            // Work agreed for another day waits for its day, and is not worth a word here.
            if (o.PlannedFrom >= to && moved?.ContainsKey(o.Id) != true) continue;
            if (moved?.GetValueOrDefault(o.Id, -1) == NotToday) { left.Add((o, L("Sklonjeno iz plana za danas."))); continue; }
            var agreed = o.PlannedFrom >= from ? o.PlannedFrom : null;
            if (o is { NeedsIsolation: true, OutageId: null } && agreed is null)
            {
                left.Add((o, L("Traži isključenje. Prvo izaberi termin i napravi program isključenja.")));
                continue;
            }
            if (jobs.Count >= MostOrders) { left.Add((o, L("Ima previše naloga za jedan plan."))); continue; }
            jobs.Add(new(o.Id, (int)o.Priority, PlaceOf(o), LengthOf(o), agreed, o.PlannedTo, moved is not null && moved.TryGetValue(o.Id, out var wanted) ? wanted : o.CrewId));
        }

        double Road(DiagramPoint a, DiagramPoint b) => model.Map!.Metres(a, b) * CrewAdvice.RoadFactor;
        var plan = DayPlan.Create(jobs, [.. free.Select(f => f.Day)], to, Road, speed.Kmh);
        // What the system would do alone, to know later what the dispatcher has changed.
        var alone = moved is null || moved.Count == 0 ? plan : DayPlan.Create([.. jobs.Select(j => j with { Crew = rows[j.Id].CrewId })], [.. free.Select(f => f.Day)], to, Road, speed.Kmh);
        var offered = alone.Routes.SelectMany(r => r.Stops.Select(s => (s.Job.Id, Crew: r.Crew.Id))).ToDictionary(x => x.Id, x => x.Crew);
        left.AddRange(plan.Left.Select(j => (rows[j.Id], crews.Count == 0 ? L("Nema nijedne ekipe koja radi.") : j.From is not null ? L("Nijedna ekipa ne može da stigne u dogovoreno vreme.") : L("Ne staje u ovaj radni dan."))));
        var kinds = jobs.Select(j => rows[j.Id].Kind).Distinct().Where(k => usual.ContainsKey(k)).Order().ToList();
        var basis = (speed.Samples >= CrewAdvice.MinSamples ? L($"Vožnja se računa sa {speed.Kmh:0} km/h, kao u ranijim polascima.") : L($"Vožnja se računa sa {CrewAdvice.DefaultSpeedKmh:0} km/h, jer nema dovoljno ranijih polazaka."))
            + " " + (kinds.Count == 0 ? L("Trajanje poslova je naša pretpostavka, jer još nema dovoljno završenih naloga.")
                : L($"Trajanje je iz ranijih naloga: {string.Join(", ", kinds.Select(k => $"{k.Text().ToLowerInvariant()} {usual[k].Length.TotalMinutes:0} min ({usual[k].Cases})"))}. Za ostalo je naša pretpostavka."));
        return new(from, to, [.. plan.Routes.Zip(free, (r, f) => new CrewDay(f.Row, f.Day.Free, f.Note, [.. r.Stops.Select(s => new PlannedStop(rows[s.Job.Id], s, offered.GetValueOrDefault(s.Job.Id), moved?.ContainsKey(s.Job.Id) == true))]))],
            [.. left.OrderByDescending(l => l.Item1.Priority)], crews, basis);
    }

    /// <summary>How long work of a kind has taken, half of the time.</summary>
    internal static async Task<Dictionary<OrderKind, (TimeSpan Length, int Cases)>> LengthsAsync(DmsDb db, GridEngine engine)
    {
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddDays(-HistoryDays));
        var done = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.StartedAt != null && o.FinishedAt >= since)
            .OrderByDescending(o => o.FinishedAt).Take(2000).Select(o => new { o.Kind, o.StartedAt, o.FinishedAt }).ToListAsync();
        return done.GroupBy(o => o.Kind).Where(g => g.Count() >= LeastCases).ToDictionary(g => g.Key, g =>
        {
            var minutes = g.Select(o => (o.FinishedAt!.Value - o.StartedAt!.Value).TotalMinutes).Order().ToList();
            return (TimeSpan.FromMinutes(Math.Clamp(minutes[minutes.Count / 2], 15, 480)), g.Count());
        });
    }

    /// <summary>Gives the orders to the crews as they stand in the plan.</summary>
    /// <param name="crew">Only for this crew, null for all.</param>
    public async Task<CommandResult> AcceptAsync(DayPlanView plan, int? crew = null)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return OutageDesk.Denied;
        if (engine != host.Current) return OutageDesk.Replaced;
        var (given, refused) = (0, new List<string>());
        List<ProposalRow> kept = [];
        foreach (var day in plan.Crews.Where(c => crew is null || c.Crew.Id == crew))
            foreach (var (s, i) in day.Stops.Select((s, i) => (s, i)))
            {
                if (s.Order.CrewId == day.Crew.Id) continue;
                var result = await orders.ScheduleAsync(s.Order.Id, s.Order.Version, day.Crew.Id, s.Stop.Start, s.Stop.End);
                if (!result.Ok) { refused.Add(L($"nalog {s.Order.Id}: {result.Message}")); continue; }
                given++;
                kept.Add(Proposals.Kept(engine, user.UserName!, "plan", $"plan:{s.Order.Id}", L($"Nalog {s.Order.Id}"), $"{s.Order.Kind}, {s.Order.Priority}, {s.Order.Title}",
                    new { offered = s.Offered, crew = day.Crew.Id, place = i + 1, km = s.Stop.Km is { } far ? Math.Round(far, 1) : (double?)null, start = s.Stop.Start, minutes = s.Stop.Job.Length.TotalMinutes }, s.Kept(day.Crew.Id), s.Order.Id));
            }
        if (kept.Count > 0)
        {
            await using var db = await factory.CreateDbContextAsync();
            db.Proposals.AddRange(kept);
            await db.SaveChangesAsync();
        }
        return refused.Count > 0 ? new(false, L($"Dodeljeno naloga: {given}. Nije dodeljeno: {string.Join("; ", refused)}"))
            : given == 0 ? new(false, L("Nema naloga koji čekaju ekipu.")) : new(true, L($"Dodeljeno naloga: {given}. Ekipe ih vide na telefonu."));
    }
}
