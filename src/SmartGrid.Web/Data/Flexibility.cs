using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum FlexKind { Charger, Battery }
public enum FlexRequestStatus { Active, Ended, Cancelled }

/// <summary>A charger for vehicles or a home or business battery whose power the utility may ask to change.</summary>
public sealed class FlexibleResourceRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public FlexKind Kind { get; set; }
    /// <summary>Highest power: of charging for a charger, of giving for a battery.</summary>
    public double Kw { get; set; }
    /// <summary>For a charger, the power it keeps when limited.</summary>
    public double MinKw { get; set; }
    /// <summary>Who takes the request: the owner or the aggregator, with a telephone or address.</summary>
    public string Contact { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>A request to a resource for a period of a critical hour. Rows are kept after the end.</summary>
public sealed class FlexRequestRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public int ResourceId { get; set; }
    /// <summary>Grid time.</summary>
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    /// <summary>Power less in the network: a charger draws this much less, a battery gives this much.</summary>
    public double ReliefKw { get; set; }
    public string Reason { get; set; } = "";
    public FlexRequestStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed record FlexStep(FlexibleResourceRow Resource, double ReliefKw);

/// <param name="NeedKw">Estimated power too much at the worst moment; null when it cannot be told (voltage).</param>
public sealed record FlexProposal(ExpectedOverload Overload, double? NeedKw, IReadOnlyList<FlexStep> Steps, DateTime From, DateTime To)
{
    public double ReliefKw => Steps.Sum(s => s.ReliefKw);
    public bool Enough => NeedKw is { } need ? ReliefKw >= need - 1e-6 : Steps.Count > 0;
}

public sealed record FlexView(IReadOnlyList<FlexibleResourceRow> Resources, IReadOnlyList<FlexProposal> Proposals, IReadOnlyList<(FlexRequestRow Request, FlexibleResourceRow? Resource)> Requests);

/// <summary>
/// Critical hours from the forecast of the load, and which chargers and batteries behind the overloaded element could
/// take it away. A request is recorded and given to the owner or aggregator; nothing here controls the devices.
/// </summary>
public sealed class Flexibility(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MaxText = 200;
    /// <summary>How long a critical hour is taken to last after the limit is passed. An assumption: an evening peak.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(2);
    /// <summary>The share of a charger's power it is taken to draw at the peak. An assumption, there are no data.</summary>
    public const double ChargerShare = 1.0;
    private const double PowerFactor = 0.95;

    public static string Text(FlexKind kind) => kind == FlexKind.Charger ? L("Punjač") : L("Baterija");

    public async Task<FlexView> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return new([], [], []);
        await using var db = await factory.CreateDbContextAsync();
        var resources = await db.Set<FlexibleResourceRow>().AsNoTracking().Where(r => r.Scope == engine.Scope).OrderBy(r => r.Station).ThenBy(r => r.Name).ToListAsync();
        var now = engine.Snapshot.Time;
        var requests = await db.Set<FlexRequestRow>().AsNoTracking().Where(r => r.Scope == engine.Scope && (r.Status == FlexRequestStatus.Active || r.To >= now.AddDays(-7)))
            .OrderByDescending(r => r.Id).Take(200).ToListAsync();
        var byId = resources.ToDictionary(r => r.Id);
        var busy = requests.Where(r => r.Status == FlexRequestStatus.Active && r.To > now).Select(r => r.ResourceId).ToHashSet();
        var snapshot = engine.Snapshot;
        return new(resources, Propose(engine.Model, snapshot.Topology, snapshot.Expected, resources.Where(r => !busy.Contains(r.Id)).ToList()),
            [.. requests.Select(r => (r, byId.GetValueOrDefault(r.ResourceId)))]);
    }

    /// <summary>For each expected overload, the resources behind it, the largest first, until the excess is covered.</summary>
    public static IReadOnlyList<FlexProposal> Propose(GridModel model, Topology topology, IReadOnlyList<ExpectedOverload> expected, IReadOnlyList<FlexibleResourceRow> resources)
    {
        var used = new HashSet<int>();
        var result = new List<FlexProposal>();
        foreach (var o in expected.OrderBy(e => e.At))
        {
            var behind = Behind(model, topology, o);
            if (behind.Count == 0) continue;
            var need = Need(model, o);
            var steps = new List<FlexStep>();
            foreach (var r in resources.Where(r => !used.Contains(r.Id) && behind.Contains(r.Station)).OrderByDescending(Relief))
            {
                if (need is { } n && steps.Sum(s => s.ReliefKw) >= n) break;
                if (Relief(r) <= 0) continue;
                steps.Add(new(r, Relief(r)));
                used.Add(r.Id);
            }
            result.Add(new(o, need, steps, o.At.AddMinutes(-15), o.At + Window));
        }
        return result;
    }

    public static double Relief(FlexibleResourceRow r) => r.Kind == FlexKind.Charger ? Math.Max(0, r.Kw * ChargerShare - r.MinKw) : r.Kw;

    /// <summary>The power above the limit at the worst moment, from the rating; null for voltage.</summary>
    public static double? Need(GridModel model, ExpectedOverload o)
    {
        if (!double.IsFinite(o.Value) || o.Value <= 100) return o.Kind == OverloadKind.Voltage || !double.IsFinite(o.Value) ? null : 0;
        var share = (o.Value - 100) / 100;
        return o.Kind switch
        {
            OverloadKind.Line when model.Branches.FirstOrDefault(b => b.Id == o.Element) is { } b =>
                Math.Sqrt(3) * model.NominalKv * b.Cable.AmpacityA * PowerFactor * share,
            OverloadKind.Transformer when model.Substations.FirstOrDefault(s => s.Name == o.Element) is { } s => s.RatedMva * 1000 * PowerFactor * share,
            _ => null,
        };
    }

    /// <summary>Stations whose load flows through the overloaded element now.</summary>
    public static HashSet<string> Behind(GridModel model, Topology topology, ExpectedOverload o)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<int> stations;
        if (o.Kind == OverloadKind.Transformer && model.Substations.FirstOrDefault(s => s.Name == o.Element) is { } sub)
            stations = model.Buses.Where(b => !b.IsSource && topology.NodeSubstation[b.Index] == sub.Index).Select(b => b.Index);
        else if (o.Kind == OverloadKind.Line && model.Branches.FirstOrDefault(b => b.Id == o.Element) is { } branch)
            stations = Below(model, topology, model.BranchNode(branch.Index));
        else if (model.Buses.FirstOrDefault(b => b.Id == o.Element) is { } bus && topology.NodeFeeder[bus.Index] >= 0)
            stations = model.Buses.Where(b => !b.IsSource && topology.NodeFeeder[b.Index] == topology.NodeFeeder[bus.Index]).Select(b => b.Index);
        else stations = [];
        foreach (var s in stations) ids.Add(model.Buses[s].Id);
        return ids;
    }

    /// <summary>Stations supplied through a node, the node itself included when it is a station.</summary>
    private static IEnumerable<int> Below(GridModel model, Topology topology, int node)
    {
        var parent = new Dictionary<int, int>();
        foreach (var n in topology.Order)
            if (topology.ParentSwitch[n] is >= 0 and var sw)
            {
                var s = model.Switches[sw];
                var branch = model.BranchNode(s.Branch);
                parent[n] = n == branch ? s.Bus : branch;
            }
        foreach (var n in topology.Order)
        {
            if (model.IsBranchNode(n) || model.Buses[n].IsSource) continue;
            for (var x = n; ; x = parent[x])
            {
                if (x == node) { yield return n; break; }
                if (!parent.ContainsKey(x)) break;
            }
        }
    }

    // ---- changes ------------------------------------------------------------------------------

    public async Task<CommandResult> AddAsync(string station, string name, FlexKind kind, double kw, double minKw, string contact)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Spisak menja dispečer ili administrator."));
        (station, name, contact) = (station.Trim(), name.Trim(), contact.Trim());
        if (name.Length is 0 or > MaxText || contact.Length > MaxText) return new(false, L("Upiši naziv; tekstovi su predugački."));
        if (kw is <= 0 or > 10_000 || minKw < 0 || minKw >= kw && kind == FlexKind.Charger) return new(false, L("Snaga nije ispravna (najmanja snaga punjača mora biti manja od najveće)."));
        if (engine.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, station, StringComparison.OrdinalIgnoreCase)) is not { } bus)
            return new(false, L($"U mreži nema trafostanice {station}."));
        await using var db = await factory.CreateDbContextAsync();
        db.Add(new FlexibleResourceRow
        {
            Scope = engine.Scope, Station = bus.Id, Name = name, Kind = kind, Kw = kw, MinKw = kind == FlexKind.Charger ? minKw : 0, Contact = contact,
            CreatedAt = DateTime.UtcNow, CreatedBy = user.UserName!,
        });
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Upravljiv uređaj upisan: {Text(kind).ToLowerInvariant()} {name}, {kw:N0} kW, TS {bus.Id}"));
        return new(true, L("Upisano."));
    }

    public async Task<CommandResult> RemoveAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Spisak menja dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Set<FlexibleResourceRow>().FirstOrDefaultAsync(r => r.Id == id && r.Scope == engine.Scope) is not { } row) return new(false, L("Nema tog uređaja."));
        if (await db.Set<FlexRequestRow>().AnyAsync(r => r.ResourceId == id && r.Status == FlexRequestStatus.Active)) return new(false, L("Uređaj ima zahtev koji važi. Prvo ga završi."));
        db.Remove(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Upravljiv uređaj obrisan: {row.Name}, TS {row.Station}"));
        return new(true, L("Obrisano."));
    }

    /// <summary>Records the requests of a proposal, as it is now.</summary>
    public async Task<CommandResult> RequestAsync(string element)
    {
        var (allowed, refusal) = await guard.OperatorAsync();
        if (allowed is not { } user) return new(false, refusal ?? L("Zahteve šalje dispečer na dužnosti."));
        var view = await ViewAsync();
        if (view.Proposals.FirstOrDefault(p => p.Overload.Element == element) is not { Steps.Count: > 0 } proposal) return new(false, L("Za to preopterećenje nema slobodnih uređaja."));
        await using var db = await factory.CreateDbContextAsync();
        await RecordAsync(db, engine.Scope, proposal, user.UserName!, engine.Snapshot.Time);
        host.Audit(user.UserName!, L($"Zahtev upravljivim uređajima ({proposal.Steps.Count}, {proposal.ReliefKw:N0} kW) od {proposal.From:HH:mm} do {proposal.To:HH:mm}: {proposal.Overload.Text}"));
        return new(true, L($"Upisano zahteva: {proposal.Steps.Count}. Javi ih vlasnicima ili agregatoru (kontakti su u spisku)."));
    }

    /// <summary>Requests of a proposal, recorded as they are.</summary>
    public static async Task RecordAsync(DmsDb db, string scope, FlexProposal proposal, string user, DateTime now)
    {
        foreach (var s in proposal.Steps)
            db.Add(new FlexRequestRow
            {
                Scope = scope, ResourceId = s.Resource.Id, From = proposal.From, To = proposal.To, ReliefKw = s.ReliefKw,
                Reason = OutageDesk.Clip(proposal.Overload.Text, MaxText), Status = FlexRequestStatus.Active, CreatedAt = now, CreatedBy = user,
            });
        await db.SaveChangesAsync();
    }

    public async Task<CommandResult> EndAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Zahtev završava dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Set<FlexRequestRow>().FirstOrDefaultAsync(r => r.Id == id && r.Scope == engine.Scope) is not { Status: FlexRequestStatus.Active } row)
            return new(false, L("Taj zahtev ne važi."));
        var now = engine.Snapshot.Time;
        (row.Status, row.To) = now < row.From ? (FlexRequestStatus.Cancelled, row.To) : (FlexRequestStatus.Ended, now < row.To ? now : row.To);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Zahtev upravljivom uređaju {row.Id} {(row.Status == FlexRequestStatus.Cancelled ? L("otkazan") : L("završen"))}"));
        return new(true, row.Status == FlexRequestStatus.Cancelled ? L("Zahtev je otkazan.") : L("Zahtev je završen."));
    }
}
