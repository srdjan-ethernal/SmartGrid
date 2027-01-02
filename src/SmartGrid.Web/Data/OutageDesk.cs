using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed class CallInput
{
    public CallKind Kind { get; set; }
    /// <summary>Finds the station and the 0.4 kV feeder by itself.</summary>
    public string MeteringPoint { get; set; } = "";
    /// <summary>Needed only when the metering point is not given or not on the list.</summary>
    public string Station { get; set; } = "";
    public string Caller { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Address { get; set; } = "";
    public string Note { get; set; } = "";
}

public static class CallRows
{
    /// <summary>Somebody who calls three times is one customer without supply, not three. Whoever is not known counts alone.</summary>
    public static IEnumerable<CallRow> OnePerCustomer(this IEnumerable<CallRow> calls) =>
        calls.DistinctBy(c => ReturningCalls.Who(c.MeteringPoint, c.Phone, c.Address) is { Length: > 0 } who ? $"{c.Station}|{who}" : $"#{c.Id}");
}

/// <param name="Text">What the operator should tell the customer.</param>
public sealed record CallAnswer(bool Ok, string Text, CallRow? Call = null)
{
    /// <summary>What the customer may be told.</summary>
    public CallReply? Reply { get; init; }
    /// <summary>The same customer has reported the same before, and it was closed. Null when not.</summary>
    public ReturningCall? Again { get; init; }
    /// <summary>Whether the fault is in the network or in the home; null when nothing tells.</summary>
    public CallSide? Side { get; init; }
}

/// <summary>Where a customer is, as far as it is known.</summary>
/// <param name="Known">The metering point is on the list from the billing system.</param>
/// <param name="X">Place of the connection on the map, when the list of metering points has it.</param>
public sealed record CustomerPlace(string MeteringPoint, string Station, string LowFeeder, bool Known, double? X = null, double? Y = null);

/// <summary>What people add to outages, and calls from customers. Every change checks the role.</summary>
public sealed class OutageDesk(AccessGuard guard, GridHost host, GridEngine engine, WorkFeed feed, IDbContextFactory<DmsDb> factory)
{
    public static CommandResult Denied => new(false, L("Nemaš pravo na ovu izmenu ili je prijava istekla"));
    public static CommandResult Replaced => new(false, L("Mreža je upravo zamenjena. Ponovo učitaj stranicu."));
    private static CommandResult Gone => new(false, L("Zapis ne postoji"));

    // ---- outages -----------------------------------------------------------------------------

    public async Task<CommandResult> DescribeAsync(int id, OutageCause cause, bool forceMajeure, DateTime? estimated, string note, string? offered = null)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        if (forceMajeure && cause is (OutageCause.Planned or OutageCause.Unknown))
            return new(false, L("Viša sila traži utvrđen uzrok koji nije planirani rad."));
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope) is not { } outage) return Gone;
        if (estimated != outage.EstimatedAt && estimated <= engine.Snapshot.Time) return new(false, L("Očekivani povratak mora da bude u budućnosti."));
        if (cause != outage.Cause) host.Audit(user, L($"Prekid {id}, uzrok: {cause.Text()}"));
        if (estimated != outage.EstimatedAt)
            host.Audit(user, estimated is null ? L($"Prekid {id}: procena povratka je povučena") : L($"Prekid {id}, očekivan povratak napajanja: {Labels.Time(estimated)}"));
        (outage.Cause, outage.ForceMajeure, outage.EstimatedAt, outage.Note) = (cause, forceMajeure, estimated, Clip(note, 1000));
        if (offered is { Length: > 0 }) db.Proposals.Add(Proposals.Kept(engine, user, "story", $"story:{id}", L($"Prekid {id}"), Clip(note, 1000), new { offered }, offered.Trim() == note.Trim()));
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, L("Podaci o prekidu su sačuvani"));
    }

    public async Task<IReadOnlyList<KeyCustomerInOutage>> KeyCustomersAsync(OutageRow outage)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await KeyContacts.OfAsync(db, outage);
    }

    /// <summary>The dispatcher has called an important customer. Nothing is sent from here.</summary>
    public async Task<CommandResult> TellAsync(int id, string station, string name, ContactKind kind, string note)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.AsNoTracking().Include(o => o.Stations).FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope) is not { } outage) return Gone;
        if ((await KeyContacts.OfAsync(db, outage)).FirstOrDefault(c => c.Customer.Station == station && c.Customer.Name == name) is not { } customer)
            return new(false, L("Ovaj potrošač nije na spisku važnih potrošača ovog prekida."));
        if (kind == ContactKind.Restored && customer.Dark) return new(false, L("Njegova stanica je još bez napona."));
        db.KeyContacts.Add(new() { OutageId = id, Station = station, Name = name, Kind = kind, At = engine.Snapshot.Time, By = user, Note = Clip(note.Trim(), KeyContacts.MaxNote) });
        await db.SaveChangesAsync();
        host.Audit(user, L($"Prekid {id}: {name} {KeyContacts.Text(kind)}"));
        feed.Notify();
        return new(true, L($"Upisano: {name} {KeyContacts.Text(kind)}."));
    }

    /// <summary>Records an outage in the low-voltage network, which the system cannot see.</summary>
    /// <param name="lowFeeder">Only this 0.4 kV feeder of the station, or empty for all of them.</param>
    public async Task<CommandResult> ReportLocalAsync(string station, int customers, DateTime from, string note, string lowFeeder = "")
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        // Two dispatchers may answer the same alert at once.
        await feed.Gate.WaitAsync();
        try { return await RecordLocalAsync(user, station, customers, from, note, lowFeeder); }
        finally { feed.Gate.Release(); }
    }

    private async Task<CommandResult> RecordLocalAsync(string user, string station, int customers, DateTime from, string note, string lowFeeder)
    {
        var (now, scope, topology) = (engine.Snapshot.Time, engine.Scope, engine.Snapshot.Topology);
        if (Station(station) is not { } bus) return new(false, L($"Stanica „{station}“ ne postoji u mreži."));
        if (customers < 1 || customers > bus.Customers) return new(false, L($"Broj potrošača mora da bude od 1 do {bus.Customers}."));
        if (from > now) return new(false, L("Početak ne može da bude u budućnosti."));
        if (from < now.AddDays(-7)) return new(false, L("Početak ne može da bude stariji od sedam dana."));
        if (!topology.IsLive(bus.Index)) return new(false, L($"Cela stanica {bus.Id} je bez napona, i taj prekid je već zabeležen."));
        await using var db = await factory.CreateDbContextAsync();
        if (lowFeeder.Trim() is not "" and var wanted)
        {
            if ((await Integration.LowFeedersAsync(db, engine.Model, scope, bus.Id)).FirstOrDefault(f => f.Id != "" && string.Equals(f.Id, wanted, StringComparison.OrdinalIgnoreCase)) is not { } known)
                return new(false, L($"Stanica {bus.Id} nema izvod 0,4 kV „{wanted}“."));
            if (known.Customers > 0 && customers > known.Customers) return new(false, L($"Izvod {known.Id} stanice {bus.Id} ima {known.Customers} mernih mesta, pa toliko potrošača može najviše da bude bez napona."));
            lowFeeder = known.Id;
        }
        else lowFeeder = "";
        // The same customer must not be in two open outages of the low-voltage network.
        var open = (await Integration.OpenLowAsync(db, scope, [bus.Id]))[bus.Id].ToList();
        if (open.FirstOrDefault(o => o.LowFeeder == "" || o.LowFeeder == lowFeeder) is { } other)
            return new(false, L($"Za {bus.Id}{LowFeederText(other.LowFeeder)} već postoji otvoren prekid u niskonaponskoj mreži ({other.Id})."));
        if (open.Count > 0 && lowFeeder == "")
            return new(false, L($"U stanici {bus.Id} već postoje prekidi na pojedinim izvodima 0,4 kV ({string.Join(", ", open.Select(o => o.LowFeeder))}). Izaberi izvod."));
        if (open.Sum(o => o.CustomersOut) + customers > bus.Customers)
            return new(false, L($"Stanica {bus.Id} ima {bus.Customers} potrošača, a {open.Sum(o => o.CustomersOut)} ih je već bez napona na drugim izvodima 0,4 kV."));
        var feeder = topology.NodeFeeder[bus.Index];
        var outage = new OutageRow
        {
            Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Reported, Device = bus.Id, LowFeeder = lowFeeder, Feeder = feeder < 0 ? "" : engine.Model.Feeders[feeder].Id,
            StartedAt = from, Note = Clip(note, 1000), Stations = [new() { Station = bus.Id, Name = bus.Name, Customers = customers, From = from }],
        };
        db.Outages.Add(outage);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        await db.Calls.Where(c => c.Scope == scope && c.Station == bus.Id && c.Kind == CallKind.NoSupply && c.ClosedAt == null && c.OutageId == null
                && (lowFeeder == "" || c.LowFeeder == lowFeeder))
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.OutageId, outage.Id));
        await transaction.CommitAsync();
        host.Audit(user, L($"Prekid {outage.Id}: kvar u niskonaponskoj mreži {bus.Id}{LowFeederText(lowFeeder)}, {customers} potrošača"));
        feed.Notify();
        return new(true, L($"Prekid {outage.Id} je zabeležen"));
    }

    /// <summary>Writes down an outage that is over, from what the meters have reported. Only the customers whose meters reported it are counted.</summary>
    public async Task<CommandResult> RecordPastAsync(UnseenOutage u)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        var (now, scope) = (engine.Snapshot.Time, engine.Scope);
        if (Station(u.Station) is not { } bus) return new(false, L($"Stanica „{u.Station}“ ne postoji u mreži."));
        if (u.To <= u.From || u.To > now) return new(false, L("Kraj mora da bude posle početka, a ne u budućnosti."));
        await feed.Gate.WaitAsync();
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            var (from, to) = (u.From.AddMinutes(-10), u.To.AddMinutes(10));
            var there = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && (o.LowFeeder == "" || u.LowFeeder == "" || o.LowFeeder == u.LowFeeder)
                && o.Stations.Any(s => s.Station == bus.Id && s.From <= to && (s.To == null || s.To >= from))).Select(o => (int?)o.Id).FirstOrDefaultAsync();
            if (there is { } other) return new(false, L($"Za to vreme već postoji prekid {other}."));
            var feeder = engine.Snapshot.Topology.NodeFeeder[bus.Index];
            var outage = new OutageRow
            {
                Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Reported, Device = bus.Id, LowFeeder = u.LowFeeder, Feeder = feeder < 0 ? "" : engine.Model.Feeders[feeder].Id, StartedAt = u.From, EndedAt = u.To,
                Note = L($"Upisano naknadno, po brojilima ({u.Meters} od {u.Known})."), Stations = [new() { Station = bus.Id, Name = bus.Name, Customers = Math.Clamp(u.Meters, 1, Math.Max(1, bus.Customers)), From = u.From, To = u.To }],
            };
            db.Outages.Add(outage);
            await db.SaveChangesAsync();
            host.Audit(user, L($"Prekid {outage.Id} je upisan naknadno po brojilima: {bus.Id}{LowFeederText(u.LowFeeder)}, od {Labels.Time(u.From)} do {Labels.Time(u.To)}"));
            feed.Notify();
            return new(true, L($"Prekid {outage.Id} je upisan. Ako znaš uzrok, dopuni ga."));
        }
        finally { feed.Gate.Release(); }
    }

    /// <summary>Only for an outage entered by people. The others end when the supply returns.</summary>
    public async Task<CommandResult> EndLocalAsync(int id, DateTime at)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.Include(o => o.Stations).FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope) is not { } outage) return Gone;
        if (outage.Origin != OutageOrigin.Reported) return new(false, L("Ovaj prekid se završava sam kada se vrati napon."));
        if (outage.EndedAt is not null) return new(false, L("Prekid je već završen."));
        if (at <= outage.StartedAt || at > engine.Snapshot.Time) return new(false, L("Kraj mora da bude posle početka, a ne u budućnosti."));
        outage.EndedAt = at;
        foreach (var s in outage.Stations) s.To = at;
        await db.SaveChangesAsync();
        host.Audit(user, L($"Prekid {id} u niskonaponskoj mreži {outage.Device}{LowFeederText(outage.LowFeeder)} je završen"));
        feed.Notify();
        return new(true, L("Prekid je završen"));
    }

    /// <summary>Writes the times of the meters over those that people entered.</summary>
    public async Task<CommandResult> CorrectTimesAsync(ClockFix fix)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        if (fix.RealTo <= fix.RealFrom || fix.RealTo > engine.Snapshot.Time) return new(false, L("Kraj mora da bude posle početka, a ne u budućnosti."));
        await feed.Gate.WaitAsync();
        try
        {
            var scope = engine.Scope;
            await using var db = await factory.CreateDbContextAsync();
            if (await db.Outages.Include(o => o.Stations).FirstOrDefaultAsync(o => o.Id == fix.Outage && o.Scope == scope) is not { } outage) return Gone;
            if (outage.Origin != OutageOrigin.Reported || outage.StartedAt != fix.From || outage.EndedAt != fix.To) return new(false, L("Prekid je u međuvremenu izmenjen. Pogledaj ponovo."));
            // The same customers must not be without supply twice at one time.
            var (id, feeder, from, to) = (outage.Id, outage.LowFeeder, fix.RealFrom, fix.RealTo);
            var other = await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.Id != id && (o.LowFeeder == "" || feeder == "" || o.LowFeeder == feeder)
                && o.Stations.Any(s => s.Station == fix.Station && s.From < to && (s.To == null || s.To > from))).Select(o => (int?)o.Id).FirstOrDefaultAsync();
            if (other is { } there) return new(false, L($"Za to vreme već postoji prekid {there}."));
            (outage.StartedAt, outage.EndedAt) = (from, to);
            foreach (var s in outage.Stations) (s.From, s.To) = (from, to);
            await db.SaveChangesAsync();
            host.Audit(user, L($"Prekid {id}: vreme ispravljeno po brojilima, od {Labels.Time(from)} do {Labels.Time(to)}. Ranije je pisalo od {Labels.Time(fix.From)} do {Labels.Time(fix.To)}"));
            feed.Notify();
            return new(true, L($"Vreme prekida {id} je ispravljeno."));
        }
        finally { feed.Gate.Release(); }
    }

    private static string LowFeederText(string feeder) => feeder == "" ? "" : L($", izvod 0,4 kV {feeder}");

    // ---- calls -------------------------------------------------------------------------------

    /// <summary>Open calls, dangerous ones first, or the latest closed ones. Personal data is given only to operators.</summary>
    public async Task<IReadOnlyList<CallRow>> CallsAsync(bool closed, int? outage = null, int? order = null)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return [];
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var query = db.Calls.AsNoTracking().Where(c => c.Scope == scope && (c.ClosedAt != null) == closed);
        if (outage is not null) query = query.Where(c => c.OutageId == outage);
        if (order is not null) query = query.Where(c => c.OrderId == order);
        var calls = await query.OrderByDescending(c => !closed && c.Kind == CallKind.Danger).ThenByDescending(c => c.Id).Take(500).ToListAsync();
        if (!Roles.Operators.Contains(user.Role))
            foreach (var c in calls) (c.Caller, c.Phone, c.Address, c.Note, c.MeteringPoint, c.MapX, c.MapY) = ("", "", "", "", "", null, null);
        return calls;
    }

    public async Task<CallAnswer> ReceiveAsync(CallInput input)
    {
        if (await AllowedAsync() is not { } user) return new(false, Denied.Message);
        return await RecordCallAsync(user, input);
    }

    /// <summary>Where the customer with this metering point is. Null when the number is not on the list.</summary>
    public async Task<CustomerPlace?> FindPointAsync(string number) =>
        await AllowedAsync() is not null && await PlaceAsync(number, "") is { Known: true } place ? place : null;

    /// <summary>A metering point wins over a station, because the billing system knows where it is.</summary>
    internal async Task<CustomerPlace> PlaceAsync(string? number, string? station)
    {
        var point = Clip(number, 40);
        if (point == "") return new("", station?.Trim() ?? "", "", false);
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.MeteringPoints.AsNoTracking().FirstOrDefaultAsync(p => p.Number == point);
        return row is null ? new(point, station?.Trim() ?? "", "", false) : new(point, row.Station, row.LowFeeder, true, row.MapX, row.MapY);
    }

    /// <summary>Also for calls that another system passes on. The caller checks who may do it.</summary>
    internal async Task<CallAnswer> RecordCallAsync(string user, CallInput input)
    {
        if (engine != host.Current) return new(false, Replaced.Message);
        var place = await PlaceAsync(input.MeteringPoint, input.Station);
        if (place.Station == "") return new(false, place.MeteringPoint == "" ? L("Upiši merno mesto ili stanicu.") : L($"Merno mesto {place.MeteringPoint} nije u spisku iz obračuna. Upiši stanicu."));
        if (Station(place.Station) is not { } bus) return new(false, L($"Stanica „{place.Station}“ ne postoji u mreži."));
        await using var db = await factory.CreateDbContextAsync();
        var live = engine.Snapshot.Topology.IsLive(bus.Index);
        var (outage, elsewhere) = input.Kind == CallKind.NoSupply ? await OutageOfAsync(db, bus, place.LowFeeder, live) : (null, []);
        var call = new CallRow
        {
            Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = user, Kind = input.Kind, Station = bus.Id, OutageId = outage?.Id,
            MeteringPoint = place.MeteringPoint, LowFeeder = place.LowFeeder, MapX = place.X, MapY = place.Y,
            Caller = Clip(input.Caller, 100), Phone = Clip(input.Phone, 40), Address = Clip(input.Address, 200), Note = Clip(input.Note, 500),
        };
        db.Calls.Add(call);
        await db.SaveChangesAsync();
        if (call.Kind == CallKind.Danger) host.Audit(user, L($"Prijava opasnosti kod {bus.Id}, prijava {call.Id}"));
        feed.Notify();
        var unlisted = place is { MeteringPoint: not "", Known: false } ? L($" Merno mesto {place.MeteringPoint} nije u spisku iz obračuna.") : "";
        var estimate = outage is { EstimatedAt: null } ? await new OutageReports(factory).EstimateAsync(engine.Scope, outage, engine.Snapshot.Time) : null;
        var crew = outage is null ? null : await db.Orders.AsNoTracking().Where(o => o.OutageId == outage.Id && o.Status != OrderStatus.Cancelled && o.Status != OrderStatus.Done).MaxAsync(o => (OrderStatus?)o.Status);
        var medical = LanguageRules.Call(call.Note).Medical;
        var side = call.Kind == CallKind.NoSupply && live && outage is null && elsewhere.Count == 0 ? await CallSides.FindAsync(db, call, medical) : null;
        // What the signs say is told below, and there must not be two different answers.
        var text = side is null ? Answer(call, bus, live, outage, elsewhere, estimate) : L($"Stanica {bus.Id} ima napon.");
        return new(true, text + unlisted, call)
        {
            Side = side,
            Again = call.OutageId is null ? (await CallReturns.FindAsync(db, call.Scope, call.ReceivedAt, call.Station)).FirstOrDefault(r => r.Calls[^1].Id == call.Id) : null,
            Reply = new(call.Kind, engine.Snapshot.Time, outage?.StartedAt, live, elsewhere.Count > 0, outage?.EstimatedAt, estimate, crew, medical) { Language = SpokenLanguage.Guess(call.Note), InNetwork = side?.Facts.Side == FaultSide.Network },
        };
    }

    /// <param name="elsewhere">Feeders of the station that have an outage, when it is not known which one the customer is on.</param>
    private static string Answer(CallRow call, Bus bus, bool live, OutageRow? outage, IReadOnlyList<string> elsewhere, RestorationEstimate? estimate) => call.Kind switch
    {
        CallKind.Danger => L("Reci ljudima da se udalje i da ništa ne diraju. Zatim odmah otvori hitan nalog."),
        CallKind.NoSupply when outage is not null => L($"Prekid {outage.Id} kod stanice {bus.Id}{LowFeederText(outage.LowFeeder)} traje od {outage.StartedAt:HH:mm}. ")
            + (outage.EstimatedAt is { } at ? L($"Povratak napajanja očekuje se {Labels.Time(at)}.")
                : estimate is { } e ? L($"Dispečer još nije procenio povratak. Po ranijim sličnim prekidima, napajanje se vraća {e.Text}.")
                : L("Vreme povratka još nije procenjeno.")),
        CallKind.NoSupply when !live => L($"Stanica {bus.Id} je bez napona, prekid se upravo beleži."),
        CallKind.NoSupply when elsewhere.Count > 0 => L($"Stanica {bus.Id} ima napon, ali bez napona je deo njene niskonaponske mreže (izvod 0,4 kV {string.Join(", ", elsewhere)}). Broj mernog mesta sa računa pokazuje da li je potrošač na njemu."),
        CallKind.NoSupply => L($"Stanica {bus.Id} ima napon, pa je kvar verovatno {(call.LowFeeder == "" ? L("u niskom naponu") : L($"na izvodu 0,4 kV {call.LowFeeder}"))} ili kod potrošača. Zamoli ga da proveri svoje osigurače."),
        _ => L("Prijava je zabeležena."),
    };

    /// <summary>The dispatcher puts an open call where the customer is, or takes it off the map with null.</summary>
    public async Task<CommandResult> PlaceCallAsync(int id, DiagramPoint? place)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (place is { } p && !double.IsFinite(p.X + p.Y)) return new(false, L("Mesto nije na mapi."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Calls.FirstOrDefaultAsync(c => c.Id == id && c.Scope == engine.Scope) is not { } call) return new(false, L($"Prijava {id} ne postoji."));
        if (call.ClosedAt is not null) return new(false, L($"Prijava {id} je zatvorena."));
        (call.MapX, call.MapY) = (place?.X, place?.Y);
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, place is null ? L($"Prijava {id} više nema mesto na mapi.") : L($"Mesto prijave {id} je sačuvano."));
    }

    public async Task<CommandResult> CloseCallsAsync(IReadOnlyCollection<int> ids, string resolution)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        resolution = Clip(resolution, 500);
        if (resolution == "") return new(false, L("Upiši kako je prijava rešena."));
        var (now, scope) = ((DateTime?)engine.Snapshot.Time, engine.Scope);
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.Calls.Where(c => c.Scope == scope && ids.Contains(c.Id) && c.ClosedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ClosedAt, now).SetProperty(c => c.ClosedBy, user).SetProperty(c => c.Resolution, resolution));
        feed.Notify();
        return new(true, L($"Zatvoreno prijava: {count}"));
    }

    /// <summary>Calls without a known outage that may have the same reason.</summary>
    public IReadOnlyList<CallCluster> Suspect(IEnumerable<CallRow> open)
    {
        var counts = open.Where(c => c is { Kind: CallKind.NoSupply, OutageId: null, OrderId: null, ClosedAt: null })
            .OnePerCustomer().Select(c => Station(c.Station)?.Index ?? -1).Where(b => b >= 0).GroupBy(b => b).ToDictionary(g => g.Key, g => g.Count());
        return CallAnalysis.Suspect(engine.Model, engine.Snapshot.Topology, counts);
    }

    /// <summary>The outage that a customer of the station is in now, if any.</summary>
    internal async Task<(OutageRow? Outage, IReadOnlyList<string> Elsewhere)> OutageAtAsync(Bus bus, string lowFeeder)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await OutageOfAsync(db, bus, lowFeeder, engine.Snapshot.Topology.IsLive(bus.Index));
    }

    /// <summary>
    /// With voltage in the station only an outage in the low-voltage network can be the reason, and only on the feeder
    /// of the customer. When that feeder is not known, the feeders without supply are returned instead.
    /// </summary>
    private async Task<(OutageRow? Outage, IReadOnlyList<string> Elsewhere)> OutageOfAsync(DmsDb db, Bus bus, string lowFeeder, bool live)
    {
        var scope = engine.Scope;
        if (!live)
            return (await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.EndedAt == null && o.Origin != OutageOrigin.Reported
                && o.Stations.Any(s => s.Station == bus.Id && s.To == null)).OrderByDescending(o => o.Id).FirstOrDefaultAsync(), []);
        var open = (await Integration.OpenLowAsync(db, scope, [bus.Id]))[bus.Id].ToList();
        var mine = open.LastOrDefault(o => o.LowFeeder == "" || o.LowFeeder == lowFeeder);
        return (mine, mine is null && lowFeeder == "" ? [.. open.Select(o => o.LowFeeder)] : []);
    }

    internal Bus? Station(string id) =>
        engine.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task<string?> AllowedAsync() => (await guard.RequireAsync(Roles.Operators))?.UserName;

    internal static string Clip(string? text, int length) => text?.Trim() is not { } t ? "" : t.Length > length ? t[..length] : t;
}
