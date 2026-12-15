using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed class CallInput
{
    public CallKind Kind { get; set; }
    public string Station { get; set; } = "";
    public string Caller { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Address { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <param name="Text">What the operator should tell the customer.</param>
public sealed record CallAnswer(bool Ok, string Text, CallRow? Call = null);

/// <summary>What people add to outages, and calls from customers. Every change checks the role.</summary>
public sealed class OutageDesk(AccessGuard guard, GridHost host, GridEngine engine, WorkFeed feed, IDbContextFactory<DmsDb> factory)
{
    public static readonly CommandResult Denied = new(false, "Nemaš pravo na ovu izmenu ili je prijava istekla");
    public static readonly CommandResult Replaced = new(false, "Mreža je upravo zamenjena. Ponovo učitaj stranicu.");
    private static readonly CommandResult Gone = new(false, "Zapis ne postoji");

    // ---- outages -----------------------------------------------------------------------------

    public async Task<CommandResult> DescribeAsync(int id, OutageCause cause, bool forceMajeure, DateTime? estimated, string note)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        if (forceMajeure && cause is (OutageCause.Planned or OutageCause.Unknown))
            return new(false, "Viša sila traži utvrđen uzrok koji nije planirani rad.");
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope) is not { } outage) return Gone;
        if (estimated != outage.EstimatedAt && estimated <= engine.Snapshot.Time) return new(false, "Očekivani povratak mora da bude u budućnosti.");
        if (cause != outage.Cause) host.Audit(user, $"Prekid {id}, uzrok: {cause.Text()}");
        if (estimated != outage.EstimatedAt)
            host.Audit(user, estimated is null ? $"Prekid {id}: procena povratka je povučena" : $"Prekid {id}, očekivan povratak napajanja: {Labels.Time(estimated)}");
        (outage.Cause, outage.ForceMajeure, outage.EstimatedAt, outage.Note) = (cause, forceMajeure, estimated, Clip(note, 1000));
        await db.SaveChangesAsync();
        feed.Notify();
        return new(true, "Podaci o prekidu su sačuvani");
    }

    /// <summary>Records an outage in the low-voltage network, which the system cannot see.</summary>
    public async Task<CommandResult> ReportLocalAsync(string station, int customers, DateTime from, string note)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        var (now, scope, topology) = (engine.Snapshot.Time, engine.Scope, engine.Snapshot.Topology);
        if (Station(station) is not { } bus) return new(false, $"Stanica „{station}“ ne postoji u mreži.");
        if (customers < 1 || customers > bus.Customers) return new(false, $"Broj potrošača mora da bude od 1 do {bus.Customers}.");
        if (from > now) return new(false, "Početak ne može da bude u budućnosti.");
        if (from < now.AddDays(-7)) return new(false, "Početak ne može da bude stariji od sedam dana.");
        if (!topology.IsLive(bus.Index)) return new(false, $"Cela stanica {bus.Id} je bez napona, i taj prekid je već zabeležen.");
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.AnyAsync(o => o.Scope == scope && o.Origin == OutageOrigin.Reported && o.EndedAt == null && o.Device == bus.Id))
            return new(false, $"Za {bus.Id} već postoji otvoren prekid u niskonaponskoj mreži.");
        var feeder = topology.NodeFeeder[bus.Index];
        var outage = new OutageRow
        {
            Key = Guid.NewGuid(), Scope = scope, Origin = OutageOrigin.Reported, Device = bus.Id, Feeder = feeder < 0 ? "" : engine.Model.Feeders[feeder].Id,
            StartedAt = from, Note = Clip(note, 1000), Stations = [new() { Station = bus.Id, Name = bus.Name, Customers = customers, From = from }],
        };
        db.Outages.Add(outage);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        await db.Calls.Where(c => c.Scope == scope && c.Station == bus.Id && c.Kind == CallKind.NoSupply && c.ClosedAt == null && c.OutageId == null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.OutageId, outage.Id));
        await transaction.CommitAsync();
        host.Audit(user, $"Prekid {outage.Id}: kvar u niskonaponskoj mreži {bus.Id}, {customers} potrošača");
        feed.Notify();
        return new(true, $"Prekid {outage.Id} je zabeležen");
    }

    /// <summary>Only for an outage entered by people. The others end when the supply returns.</summary>
    public async Task<CommandResult> EndLocalAsync(int id, DateTime at)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.Include(o => o.Stations).FirstOrDefaultAsync(o => o.Id == id && o.Scope == scope) is not { } outage) return Gone;
        if (outage.Origin != OutageOrigin.Reported) return new(false, "Ovaj prekid se završava sam kada se vrati napon.");
        if (outage.EndedAt is not null) return new(false, "Prekid je već završen.");
        if (at <= outage.StartedAt || at > engine.Snapshot.Time) return new(false, "Kraj mora da bude posle početka, a ne u budućnosti.");
        outage.EndedAt = at;
        foreach (var s in outage.Stations) s.To = at;
        await db.SaveChangesAsync();
        host.Audit(user, $"Prekid {id} u niskonaponskoj mreži {outage.Device} je završen");
        feed.Notify();
        return new(true, "Prekid je završen");
    }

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
        if (!Roles.Operators.Contains(user.Role)) foreach (var c in calls) c.Caller = c.Phone = c.Address = c.Note = "";
        return calls;
    }

    public async Task<CallAnswer> ReceiveAsync(CallInput input)
    {
        if (await AllowedAsync() is not { } user) return new(false, Denied.Message);
        return await RecordCallAsync(user, input);
    }

    /// <summary>Also for calls that another system passes on. The caller checks who may do it.</summary>
    internal async Task<CallAnswer> RecordCallAsync(string user, CallInput input)
    {
        if (engine != host.Current) return new(false, Replaced.Message);
        if (Station(input.Station) is not { } bus) return new(false, $"Stanica „{input.Station}“ ne postoji u mreži.");
        await using var db = await factory.CreateDbContextAsync();
        var live = engine.Snapshot.Topology.IsLive(bus.Index);
        var outage = input.Kind == CallKind.NoSupply ? await OutageOfAsync(db, bus, live) : null;
        var call = new CallRow
        {
            Scope = engine.Scope, ReceivedAt = engine.Snapshot.Time, ReceivedBy = user, Kind = input.Kind, Station = bus.Id, OutageId = outage?.Id,
            Caller = Clip(input.Caller, 100), Phone = Clip(input.Phone, 40), Address = Clip(input.Address, 200), Note = Clip(input.Note, 500),
        };
        db.Calls.Add(call);
        await db.SaveChangesAsync();
        if (call.Kind == CallKind.Danger) host.Audit(user, $"Prijava opasnosti kod {bus.Id}, prijava {call.Id}");
        feed.Notify();
        return new(true, Answer(call.Kind, bus, live, outage), call);
    }

    private static string Answer(CallKind kind, Bus bus, bool live, OutageRow? outage) => kind switch
    {
        CallKind.Danger => "Reci ljudima da se udalje i da ništa ne diraju. Zatim odmah otvori hitan nalog.",
        CallKind.NoSupply when outage is not null => $"Prekid {outage.Id} kod stanice {bus.Id} traje od {outage.StartedAt:HH:mm}. "
            + (outage.EstimatedAt is { } at ? $"Povratak napajanja očekuje se {Labels.Time(at)}." : "Vreme povratka još nije procenjeno."),
        CallKind.NoSupply when !live => $"Stanica {bus.Id} je bez napona, prekid se upravo beleži.",
        CallKind.NoSupply => $"Stanica {bus.Id} ima napon, pa je kvar verovatno u niskom naponu ili kod potrošača. Zamoli ga da proveri svoje osigurače.",
        _ => "Prijava je zabeležena.",
    };

    public async Task<CommandResult> CloseCallsAsync(IReadOnlyCollection<int> ids, string resolution)
    {
        if (await AllowedAsync() is not { } user) return Denied;
        if (engine != host.Current) return Replaced;
        resolution = Clip(resolution, 500);
        if (resolution == "") return new(false, "Upiši kako je prijava rešena.");
        var (now, scope) = ((DateTime?)engine.Snapshot.Time, engine.Scope);
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.Calls.Where(c => c.Scope == scope && ids.Contains(c.Id) && c.ClosedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ClosedAt, now).SetProperty(c => c.ClosedBy, user).SetProperty(c => c.Resolution, resolution));
        feed.Notify();
        return new(true, $"Zatvoreno prijava: {count}");
    }

    /// <summary>Calls without a known outage that may have the same reason.</summary>
    public IReadOnlyList<CallCluster> Suspect(IEnumerable<CallRow> open)
    {
        var counts = open.Where(c => c is { Kind: CallKind.NoSupply, OutageId: null, OrderId: null, ClosedAt: null })
            .Select(c => Station(c.Station)?.Index ?? -1).Where(b => b >= 0).GroupBy(b => b).ToDictionary(g => g.Key, g => g.Count());
        return CallAnalysis.Suspect(engine.Model, engine.Snapshot.Topology, counts);
    }

    /// <summary>The outage that a customer of the station is in now, if any.</summary>
    internal async Task<OutageRow?> OutageAtAsync(Bus bus)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await OutageOfAsync(db, bus, engine.Snapshot.Topology.IsLive(bus.Index));
    }

    /// <summary>With voltage in the station only an outage in the low-voltage network can be the reason.</summary>
    private async Task<OutageRow?> OutageOfAsync(DmsDb db, Bus bus, bool live)
    {
        var scope = engine.Scope;
        return await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.EndedAt == null && (o.Origin == OutageOrigin.Reported) == live
            && o.Stations.Any(s => s.Station == bus.Id && s.To == null)).OrderByDescending(o => o.Id).FirstOrDefaultAsync();
    }

    internal Bus? Station(string id) =>
        engine.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task<string?> AllowedAsync() => (await guard.RequireAsync(Roles.Operators))?.UserName;

    internal static string Clip(string? text, int length) => text?.Trim() is not { } t ? "" : t.Length > length ? t[..length] : t;
}
