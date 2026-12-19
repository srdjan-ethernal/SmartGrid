using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>
/// What happened in the control centre in a day or a shift, and what is left for the next one: outages, alarms, what
/// people did, orders and the handover. For the handover and for the management. Read from the journal and the records.
/// </summary>
public sealed record DailyReport(
    DateTime From, DateTime To, DateTime Made, string MadeBy, string Network, OperatingMode Mode,
    IReadOnlyList<OutageRow> Outages, double Saidi, double Saifi,
    IReadOnlyList<EventRow> Alarms, IReadOnlyList<EventRow> Actions, int AlarmsCut, int ActionsCut,
    IReadOnlyList<OrderRow> Opened, IReadOnlyList<OrderRow> Closed,
    IReadOnlyList<HandoverRow> Handovers, IReadOnlyList<string> Left)
{
    /// <summary>A day with a storm writes thousands of entries. The rest is in the journal.</summary>
    public const int MaxRows = 300;
    public const int MaxDays = 31;

    public bool Real => Mode == OperatingMode.Live;
    public string ModeName => ScadaAdministration.Name(Mode);
    public string Period => $"{ShowDayTime(From)} – {ShowDayTime(To)}";
    public int Started => Outages.Count(o => o.StartedAt >= From);
    public int Ended => Outages.Count(o => o.EndedAt is { } e && e < To);
    public int Critical => Alarms.Count(a => a.Severity == Severity.Critical);
    /// <summary>The report reaches the present, so what is open now is what the next shift takes over.</summary>
    public bool UpToNow => To >= Made.AddMinutes(-1);

    public string Summary =>
        L($"Prekida: {Outages.Count} (počelo {Started}, završeno {Ended}), SAIDI {Saidi:0.00} min, SAIFI {Saifi:0.000}. Alarma: {Alarms.Count + AlarmsCut} (kritičnih {Critical}). Radnji dispečera i ekipa: {Actions.Count + ActionsCut}. Naloga otvoreno {Opened.Count}, zatvoreno {Closed.Count}.");

    public static async Task<DailyReport> CreateAsync(GridEngine engine, OperatingMode mode, IDbContextFactory<DmsDb> factory,
        OutageReports outages, string madeBy, DateTime from, DateTime to)
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        if (to > now) to = now;
        var computed = await outages.ComputeAsync(scope, engine.Model.TotalCustomers, from, to, now);
        await using var db = await factory.CreateDbContextAsync();
        var overlapping = await db.Outages.AsNoTracking().Include(o => o.Stations)
            .Where(o => o.Scope == scope && o.StartedAt < to && (o.EndedAt == null || o.EndedAt >= from)).OrderBy(o => o.StartedAt).ToListAsync();

        var users = (await db.Users.AsNoTracking().Select(u => u.UserName).ToListAsync()).Where(n => n is not null).Select(n => n!).ToHashSet();
        var events = db.Events.AsNoTracking().Where(e => e.Mode == mode && e.Time >= from && e.Time < to);
        var alarms = events.Where(e => e.Source == "Alarm" && e.Severity != Severity.Info);
        var actions = events.Where(e => users.Contains(e.Source));
        var (alarmCount, actionCount) = (await alarms.CountAsync(), await actions.CountAsync());

        var opened = await db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope && o.CreatedAt >= from && o.CreatedAt < to).OrderBy(o => o.Id).Take(MaxRows).ToListAsync();
        var closed = await db.Orders.AsNoTracking().Include(o => o.Crew).Where(o => o.Scope == scope && o.FinishedAt >= from && o.FinishedAt < to).OrderBy(o => o.FinishedAt).Take(MaxRows).ToListAsync();
        var handovers = await db.Handovers.AsNoTracking().Where(h => h.WrittenAt >= from && h.WrittenAt < to).OrderBy(h => h.WrittenAt).ToListAsync();

        var left = new List<string>();
        if (to >= now.AddMinutes(-1))
        {
            foreach (var o in overlapping.Where(o => o.EndedAt is null))
                left.Add(L($"Prekid {o.Id} u toku od {o.StartedAt:HH:mm}{(o.Feeder == "" ? "" : L($", izvod {o.Feeder}"))}, {o.CustomersOut:N0} potrošača bez napona")
                    + (o.EstimatedAt is { } at ? L($", procena povratka {at:HH:mm}.") : L(", bez procene povratka.")));
            foreach (var a in engine.Snapshot.Alarms.Where(a => a.Active && a.Key.StartsWith(GridEngine.StuckPrefix, StringComparison.Ordinal)))
                left.Add(a.Text);
            var unseen = engine.Snapshot.Alarms.Count(a => !a.Acknowledged);
            if (unseen > 0) left.Add(L($"Nepotvrđenih alarma: {unseen}."));
            var active = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).ToListAsync();
            if (active.Count(o => o.CrewId == null) is var unassigned and > 0) left.Add(L($"Naloga bez ekipe: {unassigned}."));
            if (active.Count(o => o.IsLate(now)) is var late and > 0) left.Add(L($"Naloga koji kasne: {late}."));
            if (active.Count(o => o.Status == OrderStatus.Working) is var working and > 0) left.Add(L($"Ekipa koje rade na terenu: {working}."));
            var soon = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.NeedsIsolation && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled
                && o.PlannedFrom >= now && o.PlannedFrom < now.AddHours(24)).OrderBy(o => o.PlannedFrom).ToListAsync();
            foreach (var o in soon) left.Add(L($"Planirani rad {o.Id} ({o.Title}) počinje {ShowShortTime(o.PlannedFrom)}."));
            if (left.Count == 0) left.Add(L("Ništa nije ostalo otvoreno."));
        }

        return new(from, to, now, madeBy, SampleGrid.Shown(engine.Model.Name), mode, overlapping,
            computed.Outages.Sum(o => computed.Shares[o.Id].Figures.Saidi), computed.Outages.Sum(o => computed.Shares[o.Id].Figures.Saifi),
            await alarms.OrderBy(e => e.Time).Take(MaxRows).ToListAsync(), await actions.OrderBy(e => e.Time).Take(MaxRows).ToListAsync(),
            Math.Max(0, alarmCount - MaxRows), Math.Max(0, actionCount - MaxRows), opened, closed, handovers, left);
    }

    public static string Customers(OutageRow o) => o.Customers.ToString("N0");
    public static string Level(Severity s) => s == Severity.Critical ? L("Kritično") : L("Upozorenje");

    public string FileName => L($"Izveštaj centra {From:yyyy-MM-dd HHmm} do {To:yyyy-MM-dd HHmm}.docx");

    public byte[] Word()
    {
        var word = new WordDocument().Title(L("Izveštaj dispečerskog centra"), $"{Network}, {Period}");
        if (!Real) word.Paragraph(L($"{ModeName.ToUpperInvariant()}: izveštaj se ne odnosi na stvarnu mrežu."));
        word.Paragraph(Summary);
        if (UpToNow) word.Heading(L("Preuzima sledeća smena")).List(Left);
        word.Heading(L("Prekidi"));
        if (Outages.Count == 0) word.Paragraph(L("Nije bilo prekida."));
        else word.Table([L("Prekid"), L("Početak"), L("Kraj"), L("Izvod"), L("Uzrok"), L("Potrošača")],
            Outages.Select(o => new[] { o.Id.ToString(), $"{ShowShortTime(o.StartedAt)}", o.EndedAt is { } e ? $"{ShowShortTime(e)}" : L("u toku"), o.Feeder == "" ? "–" : o.Feeder, o.Cause.Text(), Customers(o) }), 1, 2, 2, 1, 2, 1);
        word.Heading(L("Alarmi"));
        if (Alarms.Count == 0) word.Paragraph(L("Nije bilo alarma."));
        else word.Table([L("Vreme"), L("Nivo"), L("Alarm")], Alarms.Select(a => new[] { $"{ShowShortTime(a.Time)}", Level(a.Severity), a.Text }), 2, 1, 6);
        if (AlarmsCut > 0) word.Paragraph(L($"I još {AlarmsCut} alarma, u dnevniku."));
        word.Heading(L("Radnje dispečera i ekipa"));
        if (Actions.Count == 0) word.Paragraph(L("Nije bilo radnji."));
        else word.Table([L("Vreme"), L("Ko"), L("Radnja")], Actions.Select(a => new[] { $"{ShowShortTime(a.Time)}", a.Source, a.Text }), 2, 2, 6);
        if (ActionsCut > 0) word.Paragraph(L($"I još {ActionsCut} radnji, u dnevniku."));
        word.Heading(L("Nalozi"));
        word.Table([L("Nalog"), L("Posao"), L("Mesto"), L("Ekipa"), L("Stanje")],
            Opened.Concat(Closed).DistinctBy(o => o.Id).OrderBy(o => o.Id).Select(o => new[] { o.Id.ToString(), o.Title, o.Element == "" ? "–" : o.Element, o.Crew?.Name ?? "–", o.Status.Text() }), 1, 4, 2, 2, 2);
        if (Handovers.Count > 0)
            word.Heading(L("Predaja smene")).Table([L("Vreme"), L("Predao"), L("Preuzeo"), L("Napomena")],
                Handovers.Select(h => new[] { $"{ShowShortTime(h.WrittenAt)}", h.FromUser, h.AcceptedBy == "" ? "–" : h.AcceptedBy, h.Note }), 2, 2, 2, 5);
        return word.Paragraph(L($"Napravio sistem Ethernal Smart Grid {ShowDayTime(Made)} ({MadeBy}). Alarmi su upozorenja i kritični alarmi iz dnevnika, radnje su upisi korisnika sistema. Pun tok je u dnevniku.")).Save();
    }
}
