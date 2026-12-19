using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="Outdated">Another network came into use after this one was sent for approval, so the comparison no longer holds.</param>
/// <param name="Previous">In use just before the present one. The only one that may come back without a new approval.</param>
public sealed record NetworkInfo(int Id, string Name, string FileName, DateTime ImportedAt, string ImportedBy, int Stations, bool Active,
    NetworkStatus Status, string SubmittedBy, string Reason, string ApprovedBy, bool Outdated, bool Previous, bool Used)
{
    public bool CanActivate => !Active && (Previous || Status == NetworkStatus.Approved && !Outdated);
    public bool CanSubmit => !Active && !Previous && (Outdated || Status is NetworkStatus.Imported or NetworkStatus.Returned);
    public bool CanDecide => !Active && Status == NetworkStatus.Submitted && !Outdated;
}

/// <param name="SamplePrevious">The built-in sample was in use just before the present network.</param>
/// <param name="First">No imported network has been in use yet and no equipment is connected, so one person may do everything.</param>
public sealed record NetworkList(IReadOnlyList<NetworkInfo> Versions, bool SampleActive, bool SamplePrevious, bool SampleAllowed, bool First);

public sealed record NetworkLogEntry(DateTime At, string User, NetworkAction Action, string Note, string? FromName);

public sealed record NetworkDetails(NetworkInfo Info, bool First, IReadOnlyList<ImportMessage> Warnings, IReadOnlyList<NetworkLogEntry> Log);

/// <param name="With">Name of the network this one is compared with.</param>
/// <param name="Change">What would happen with the present state. Null for the network in use.</param>
/// <param name="Records">Records that would be left without their element.</param>
public sealed record NetworkReview(string With, NetworkComparison Comparison, NetworkChange? Change, IReadOnlyList<string> Records);

public sealed record NetworkResult(bool Ok, string Message, int Id = 0);

/// <summary>
/// Versions of the network: imported, sent for approval, approved by somebody else, in use. Only an administrator
/// imports and activates; dispatchers may look at a version and approve it. Every method checks the role.
/// </summary>
public sealed class NetworkAdministration(AccessGuard guard, GridHost host, GridHandover handover, IDbContextFactory<DmsDb> factory, WorkFeed feed)
{
    public const int MaxNote = 1000;
    private static CommandResult Denied => new(false, L("Samo administrator može da menja mrežu."));
    private static CommandResult NotOperator => new(false, L("Verziju mreže odobrava dispečer ili administrator."));
    private static CommandResult Missing => new(false, L("Ova verzija mreže ne postoji."));
    private static CommandResult Moved => new(false, L("Neko je upravo promenio stanje ove verzije. Pogledaj je ponovo."));

    /// <summary>What is in use now, what was before it, and whether anything imported ever was.</summary>
    private sealed record Standing(int Active, int? Previous, bool First);

    public async Task<NetworkList> ListAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return new([], false, false, false, false);
        await using var db = await factory.CreateDbContextAsync();
        var standing = Read(db);
        var rows = await Infos(db.Networks.OrderByDescending(n => n.Id), standing).ToListAsync();
        return new(rows, standing.Active == NetworkRow.Sample, standing.Previous == NetworkRow.Sample, SampleRefusal(standing) is null, standing.First);
    }

    /// <summary>Versions that wait for somebody to approve them.</summary>
    public async Task<int> CountWaitingAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Networks.CountAsync(n => n.Status == NetworkStatus.Submitted && !n.Active);
    }

    public async Task<NetworkDetails?> FindAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var standing = Read(db);
        if (await Infos(db.Networks.Where(n => n.Id == id), standing).FirstOrDefaultAsync() is not { } info) return null;
        var warnings = await db.Networks.Where(n => n.Id == id).Select(n => n.Warnings).FirstAsync();
        var log = await db.NetworkLog.AsNoTracking().Where(l => l.NetworkId == id).OrderBy(l => l.Id).ToListAsync();
        var names = await db.Networks.Where(n => log.Select(l => l.FromId).Contains(n.Id)).ToDictionaryAsync(n => n.Id, n => n.Name);
        return new(info, standing.First, warnings is null ? [] : JsonSerializer.Deserialize<List<ImportMessage>>(warnings)!,
            [.. log.Select(l => new NetworkLogEntry(l.At, l.User, l.Action, l.Note,
                l.FromId is not { } from ? null : Label(from, names.GetValueOrDefault(from, ""))))]);
    }

    public async Task<GridModel?> ModelAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await ReadAsync(db, id);
    }

    /// <summary>
    /// Everything that this version changes. The one in use is compared with what it was approved against, every other
    /// with the one in use. Takes a moment, because both networks are calculated.
    /// </summary>
    public async Task<NetworkReview?> ReviewAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id) is not { } row) return null;
        var model = GridStore.ReadModel(row);
        var (other, with) = (row.BaseId, (GridModel?)null);
        if (!row.Active) (other, with) = (Read(db).Active, host.World.Network);
        else if (row.BaseId is { } before) with = await ReadAsync(db, before);
        if (with is null) return null;
        var comparison = await Task.Run(() => NetworkComparison.Create(with, model));
        return new(Label(other!.Value, with.Name), comparison, row.Active ? null : Preview(model), row.Active ? [] : await LostRecordsAsync(db, comparison));
    }

    /// <summary>Equipment, orders and metering points refer to elements by identifier, and would point to nothing.</summary>
    private async Task<IReadOnlyList<string>> LostRecordsAsync(DmsDb db, NetworkComparison comparison)
    {
        var gone = comparison.Changes.Where(c => c.Kind == ElementChangeKind.Removed).Select(c => c.Id).ToHashSet();
        if (gone.Count == 0) return [];
        var scope = host.Current.Scope;
        var assets = await db.Assets.Where(a => a.Scope == scope && a.Element != "" && a.Status != AssetStatus.Retired).Select(a => new { a.Code, a.Element }).ToListAsync();
        var orders = await db.Orders.Where(o => o.Scope == scope && o.Element != "" && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .OrderBy(o => o.Id).Select(o => new { o.Id, o.Element }).ToListAsync();
        var points = await db.MeteringPoints.GroupBy(p => new { p.Station, p.LowFeeder }).Select(g => new { g.Key.Station, g.Key.LowFeeder, Count = g.Count() }).ToListAsync();
        var lost = new List<string>();
        if (assets.Where(a => gone.Contains(a.Element)).Select(a => a.Code).Order().ToList() is { Count: > 0 } codes) lost.Add(L($"Oprema ({codes.Count}): {Some(codes)}"));
        if (orders.Where(o => gone.Contains(o.Element)).Select(o => o.Id.ToString()).ToList() is { Count: > 0 } numbers) lost.Add(L($"Nezavršeni nalozi ({numbers.Count}): {Some(numbers)}"));
        if (points.Where(p => gone.Contains(p.Station)).Sum(p => p.Count) is > 0 and var count) lost.Add(L($"Merna mesta: {count}"));
        bool FeederGone(string station, string feeder) => feeder != "" && !gone.Contains(station)
            && (gone.Contains(NetworkComparison.LowVoltageNetwork) || gone.Contains(NetworkComparison.LowFeederId(station, feeder)));
        if (points.Where(p => FeederGone(p.Station, p.LowFeeder)).Sum(p => p.Count) is > 0 and var loose) lost.Add(L($"Merna mesta čijeg izvoda 0,4 kV više nema: {loose}"));
        return lost;

        static string Some(List<string> items) => string.Join(", ", items.Take(10)) + (items.Count > 10 ? L($" i još {items.Count - 10}") : "");
    }

    /// <summary>What would happen if the network were activated now.</summary>
    public NetworkChange Preview(GridModel model)
    {
        var change = NetworkChange.Plan(host.Current.Model, host.Current.PrepareSave().State, model);
        return Connect(host.World, model).Refusal is { } refusal ? change with { Blockers = [.. change.Blockers, refusal] } : change;
    }

    /// <summary>Work with equipment continues only when every connected signal has its place in the new network.</summary>
    private static (FieldMap? Map, string? Refusal) Connect(GridWorld world, GridModel model)
    {
        if (world.Map is not { } old) return (null, null);
        var (map, problems) = FieldMap.Create(old.Config, model, old.Setup.Trial, old.Setup.ReadOnly, old.Setup.Gated);
        if (map is not null) return (map, null);
        var errors = problems.Where(p => p.Error).ToList();
        return (null, L($"Spisak signala ne odgovara ovoj mreži ({errors.Count}): {string.Join(" ", errors.Take(3).Select(p => p.Text))} Prvo prekini rad sa opremom na strani SCADA."));
    }

    /// <summary>Stores a version. Nothing changes in the network that is in use.</summary>
    public async Task<NetworkResult> ImportAsync(GridModel model, string fileName, IReadOnlyList<ImportMessage>? warnings = null)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, Denied.Message);
        await using var db = await factory.CreateDbContextAsync();
        var row = new NetworkRow
        {
            Name = model.Name, FileName = fileName, ImportedAt = DateTime.UtcNow, ImportedBy = admin.UserName!,
            Stations = model.Buses.Count(b => !b.IsSource), Json = JsonSerializer.Serialize(model),
            Warnings = warnings is { Count: > 0 } ? JsonSerializer.Serialize(warnings) : null,
        };
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Networks.Add(row);
        await db.SaveChangesAsync();
        db.NetworkLog.Add(Entry(row.Id, admin, NetworkAction.Imported, fileName));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        host.Audit(admin.UserName!, L($"Uvezena verzija mreže {row.Id}, {row.Name}. Još nije u radu"));
        feed.Notify();
        return new(true, L($"Verzija {row.Id} je sačuvana. Mreža u radu nije promenjena."), row.Id);
    }

    /// <summary>Turning points of one section, at most.</summary>
    public const int MaxTurns = 200;

    /// <summary>
    /// Routes drawn on the map become a new version of the network in use, with nothing else changed. It goes through
    /// approval as an imported one. An empty list of turns makes the section a straight line.
    /// </summary>
    public async Task<NetworkResult> RoutesAsync(IReadOnlyDictionary<string, IReadOnlyList<DiagramPoint>> drawn)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return new(false, Denied.Message);
        var model = host.Current.Model;
        if (drawn.Count == 0) return new(false, L("Nijedna trasa nije izmenjena."));
        var routes = model.Routes.ToDictionary(r => r.Branch);
        var changed = new List<string>();
        foreach (var (id, turns) in drawn)
        {
            if (model.Branches.FirstOrDefault(b => b.Id == id && !b.Coupler) is not { } branch)
                return new(false, L($"Deonica {id} više ne postoji u mreži u radu. Mreža je u međuvremenu zamenjena, pa trasu nacrtaj ponovo."));
            if (turns.Count > MaxTurns) return new(false, L($"Trasa deonice {id} ima više od {MaxTurns} tačaka."));
            if (turns.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y))) return new(false, L($"Trasa deonice {id} ima tačku van mape."));
            var before = routes.TryGetValue(branch.Index, out var r) ? r.Points : [];
            if (before.SequenceEqual(turns)) continue;
            if (turns.Count == 0) routes.Remove(branch.Index);
            else routes[branch.Index] = new(branch.Index, [.. turns]);
            changed.Add(id);
        }
        if (changed.Count == 0) return new(false, L("Trase su iste kao u mreži u radu."));
        var next = model.WithRoutes([.. routes.Values.OrderBy(r => r.Branch)]);
        var warnings = new List<ImportMessage>();
        if (next.Map is { } map)
        {
            var odd = changed.Select(id => model.Branches.First(b => b.Id == id)).Select(b => (b.Id, Km: map.RouteMetres(b) / 1000, b.LengthKm))
                .Where(x => MapLayout.Differs(x.Km, x.LengthKm)).ToList();
            if (odd.Count > 0)
                warnings.Add(new(MessageLevel.Warning, L("Trase"), L($"Trasa na mapi i dužina deonice se mnogo razlikuju: {string.Join(", ", odd.Select(x => L($"{x.Id} trasa {x.Km:0.###} km, deonica {x.LengthKm:0.###} km")))}. Proveri trasu ili dužinu.")));
        }
        var name = changed.Count == 1 ? L($"Na mapi ispravljena trasa deonice {changed[0]}")
            : L($"Na mapi ispravljene trase deonica {string.Join(", ", changed.Take(5))}{(changed.Count > 5 ? L($" i još {changed.Count - 5}") : "")}");
        return await ImportAsync(next, name, warnings);
    }

    /// <summary>The importer has looked at the differences and says why they are needed.</summary>
    public async Task<CommandResult> SubmitAsync(int id, string reason)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        if (Note(reason) is not { } text) return new(false, L($"Napiši zašto se mreža menja, do {MaxNote} znakova."));
        return await DecideAsync(id, admin, NetworkAction.Submitted, text, (row, standing) =>
        {
            if (row.Active) return L("Ova mreža je već u radu.");
            if (row.Id == standing.Previous) return PreviousText;
            if (row.Status is NetworkStatus.Submitted or NetworkStatus.Approved && row.BaseId == standing.Active) return L($"Ova verzija je već u stanju: {row.Status.Text()}.");
            (row.Status, row.Reason, row.SubmittedBy, row.ApprovedBy, row.BaseId) = (NetworkStatus.Submitted, text, admin.UserName!, "", standing.Active);
            return null;
        }, L("Verzija je poslata na odobravanje. Mreža u radu nije promenjena."));
    }

    /// <summary>Somebody other than the one who prepared the version confirms it.</summary>
    public async Task<CommandResult> ApproveAsync(int id, string note = "")
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return NotOperator;
        if (note.Trim().Length > MaxNote) return new(false, L($"Napomena može da ima do {MaxNote} znakova."));
        return await DecideAsync(id, user, NetworkAction.Approved, note.Trim(), (row, standing) =>
        {
            if (row.Active || row.Status != NetworkStatus.Submitted) return L("Ova verzija ne čeka odobrenje.");
            if (row.BaseId != standing.Active) return OutdatedText;
            if (!standing.First && (Same(row.ImportedBy, user) || Same(row.SubmittedBy, user))) return L("Verziju mora da odobri neko drugi, ne onaj ko ju je uvezao ili poslao na odobravanje.");
            (row.Status, row.ApprovedBy) = (NetworkStatus.Approved, user.UserName!);
            return null;
        }, L("Verzija je odobrena. Administrator je pušta u rad kada mreža to dozvoli."));
    }

    /// <summary>Also takes back an approval, as long as the version is not in use.</summary>
    public async Task<CommandResult> ReturnAsync(int id, string note)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return NotOperator;
        if (Note(note) is not { } text) return new(false, L($"Napiši šta treba ispraviti, do {MaxNote} znakova."));
        return await DecideAsync(id, user, NetworkAction.Returned, text, (row, standing) =>
        {
            if (row.Active) return L("Ova mreža je u radu. Umesto toga vrati prethodnu.");
            if (row.Id == standing.Previous) return PreviousText;
            if (row.Status is not (NetworkStatus.Submitted or NetworkStatus.Approved)) return L("Ova verzija nije poslata na odobravanje.");
            (row.Status, row.ApprovedBy) = (NetworkStatus.Returned, "");
            return null;
        }, L("Verzija je vraćena na doradu."));
    }

    private static string PreviousText => L("Ova mreža je bila u radu neposredno pre sadašnje, pa može da se vrati bez odobravanja.");
    private static string OutdatedText => L("Posle slanja na odobravanje u rad je puštena druga mreža, pa poređenje više ne važi. Verzija mora ponovo da se pošalje na odobravanje.");

    /// <param name="decide">Changes the row, or says why it must not be changed.</param>
    private async Task<CommandResult> DecideAsync(int id, DmsUser user, NetworkAction action, string note, Func<NetworkRow, Standing, string?> decide, string success)
    {
        // While a network is being replaced nobody can know what the version is compared with.
        await host.SaveGate.WaitAsync();
        string name;
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            if (await db.Networks.FirstOrDefaultAsync(n => n.Id == id) is not { } row) return Missing;
            if (decide(row, Read(db)) is { } refusal) return new(false, refusal);
            db.NetworkLog.Add(Entry(id, user, action, note));
            await db.SaveChangesAsync();
            name = row.Name;
        }
        catch (DbUpdateConcurrencyException)
        {
            return Moved;
        }
        finally
        {
            host.SaveGate.Release();
        }
        host.Audit(user.UserName!, L($"Verzija mreže {id}, {name}: {action.Text().ToLowerInvariant()}{(note == "" ? "" : $". {note}")}"));
        feed.Notify();
        return new(true, success);
    }

    /// <summary>
    /// Takes a version into use. It must be approved against the network in use, or be the one that was in use just
    /// before, because the way back must not wait for anybody. Null is the built-in sample.
    /// </summary>
    public async Task<CommandResult> ActivateAsync(int? id)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return Denied;
        GridModel? model;
        await using (var db = await factory.CreateDbContextAsync()) model = await ReadAsync(db, id ?? NetworkRow.Sample);
        if (model is null) return Missing;

        var (user, from) = (admin.UserName!, NetworkRow.Sample);
        var result = await handover.RunAsync(current =>
        {
            using (var db = factory.CreateDbContext())
            {
                var standing = Read(db);
                from = standing.Active;
                var denial = id is null ? SampleRefusal(standing) : Refusal(db.Networks.AsNoTracking().First(n => n.Id == id), standing);
                if (denial is not null) return (null, denial);
            }
            var (map, refusal) = Connect(current, model);
            refusal ??= string.Join(" ", NetworkChange.Plan(current.Engine.Model, current.Engine.PrepareSave().State, map?.Model ?? model).Blockers);
            // A new simulated network also goes through one day for its trends, which takes a moment.
            return refusal != "" ? (null, refusal) : (new(current.Engine.ContinueWith(map?.Model ?? model, user, Random.Shared.Next(), map?.Setup), model, map), null);
        }, async db =>
        {
            await db.Networks.Where(n => n.Active).ExecuteUpdateAsync(s => s.SetProperty(n => n.Active, false));
            if (id is not null)
            {
                var row = await db.Networks.FirstAsync(n => n.Id == id);
                (row.Active, row.Used) = (true, true);
            }
            var entry = Entry(id ?? NetworkRow.Sample, admin, NetworkAction.Activated, "");
            entry.FromId = from;
            db.NetworkLog.Add(entry);
        }, L($"Aktivna je mreža {model.Name}"));
        if (result.Ok) feed.Notify();
        return result;
    }

    private static string? Refusal(NetworkRow row, Standing standing) =>
        row.Active ? L("Ova mreža je već u radu.")
        : row.Id == standing.Previous ? null
        : row.Status != NetworkStatus.Approved ? L("Verzija mora prvo da se odobri.")
        : row.BaseId != standing.Active ? OutdatedText : null;

    private string? SampleRefusal(Standing standing) =>
        standing.Active == NetworkRow.Sample ? L("Ugrađeni primer je već u radu.")
        : host.World.Mode == OperatingMode.Simulation || standing.Previous == NetworkRow.Sample ? null
        : L("Ugrađeni primer može da se uključi samo u simulaciji.");

    private Standing Read(DmsDb db)
    {
        var active = db.Networks.Where(n => n.Active).Select(n => n.Id).FirstOrDefault();
        var last = db.NetworkLog.AsNoTracking().Where(l => l.Action == NetworkAction.Activated).OrderByDescending(l => l.Id).FirstOrDefault();
        // Before the approvals were introduced nothing was written about the network in use.
        var previous = last?.NetworkId == active ? last.FromId : null;
        return new(active, previous, host.World.Mode == OperatingMode.Simulation && !db.Networks.Any(n => n.Used));
    }

    private static IQueryable<NetworkInfo> Infos(IQueryable<NetworkRow> networks, Standing standing)
    {
        var (active, previous) = (standing.Active, standing.Previous);
        return networks.Select(n => new NetworkInfo(n.Id, n.Name, n.FileName, n.ImportedAt, n.ImportedBy, n.Stations, n.Active, n.Status, n.SubmittedBy, n.Reason, n.ApprovedBy,
            (n.Status == NetworkStatus.Submitted || n.Status == NetworkStatus.Approved) && n.BaseId != active, n.Id == previous, n.Used));
    }

    private static async Task<GridModel?> ReadAsync(DmsDb db, int id) => id == NetworkRow.Sample ? SampleGrid.Create()
        : await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id) is { } row ? GridStore.ReadModel(row) : null;

    private static NetworkLogRow Entry(int network, DmsUser user, NetworkAction action, string note) =>
        new() { NetworkId = network, At = DateTime.UtcNow, User = user.UserName!, Action = action, Note = note };

    /// <summary>Versions mostly carry the same name, so the number is what tells them apart.</summary>
    private static string Label(int id, string name) => id == NetworkRow.Sample ? L($"{SampleGrid.Name} (ugrađeni primer)") : L($"{name} (verzija {id})");

    private static bool Same(string name, DmsUser user) => string.Equals(name, user.UserName, StringComparison.OrdinalIgnoreCase);

    private static string? Note(string text) => text.Trim() is { Length: > 0 and <= MaxNote } note ? note : null;
}
