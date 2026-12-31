using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum SiteSafety
{
    /// <summary>Nothing to say: the work needs no isolation, or is over.</summary>
    None,
    /// <summary>The place of work must not be approached yet.</summary>
    Wait,
    /// <summary>The dispatcher has given the permission and the place is still safe.</summary>
    Allowed,
    /// <summary>People are working and the place is no longer safe.</summary>
    Danger,
}

/// <param name="Version">Of the order, so that the phone knows when to load the page again.</param>
/// <param name="Time">In the network.</param>
public sealed record SiteState(int Version, SiteSafety Safety, string Text, DateTime Time);

/// <param name="Crew">Null when the user is not bound to a crew.</param>
/// <param name="Mark">Different whenever anything in the lists is.</param>
public sealed record FieldWork(CrewRow? Crew, IReadOnlyList<OrderRow> Active, IReadOnlyList<OrderRow> Finished, string Mark);

public sealed record PhotoInfo(int Id, DateTime Time, string User);

/// <summary>
/// What a crew does from its phone. A crew sees and changes only orders given to it, and can neither move a switch
/// nor place or lift a ban. Permission to work without voltage is asked for here and given by the dispatcher.
/// </summary>
public sealed partial class WorkOrders
{
    public const int MaxPhotos = 20, MaxPhotoBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan FinishedShown = TimeSpan.FromDays(7);

    // ---- reading -----------------------------------------------------------------------------

    /// <returns>Null when the user does not belong to a crew at all.</returns>
    public async Task<FieldWork?> MineAsync()
    {
        if (await guard.RequireAsync([Roles.Crew]) is not { } user) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (user.CrewId is not { } id || await db.Crews.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } crew) return new(null, [], [], "");
        var since = engine.Snapshot.Time - FinishedShown;
        var orders = await Query(db).Where(o => o.CrewId == id && ((o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled) || o.FinishedAt >= since)).ToListAsync();
        return new(crew,
            [.. orders.Where(o => o.IsActive).OrderByDescending(o => o.Status).ThenByDescending(o => o.Priority).ThenBy(o => o.PlannedFrom ?? o.CreatedAt)],
            [.. orders.Where(o => !o.IsActive).OrderByDescending(o => o.FinishedAt)],
            string.Join(',', orders.OrderBy(o => o.Id).Select(o => $"{o.Id}.{o.Version}")));
    }

    /// <summary>One order of the crew, with everything in it.</summary>
    public async Task<OrderRow?> FindMineAsync(int id) =>
        await CrewOfUserAsync() is { } crew && await FindAsync(id) is { } order && order.CrewId == crew ? order : null;

    public const int MaxMaterials = 20;

    /// <summary>Reads the form of the end of the work from the words of the crew. Nothing is written down yet.</summary>
    public async Task<FilledOrder?> ReadReportAsync(int id, string text)
    {
        if (await FindMineAsync(id) is not { Status: OrderStatus.Working }) return null;
        await using var db = await factory.CreateDbContextAsync();
        return OrderFiller.Read(OutageDesk.Clip(text, 2000), await MaterialNamesAsync(db));
    }

    /// <summary>What the warehouse has; without a warehouse, what crews have written before.</summary>
    private static async Task<IReadOnlyList<(string Name, string Unit)>> MaterialNamesAsync(DmsDb db)
    {
        var stock = await db.StockItems.AsNoTracking().OrderBy(i => i.Id).Select(i => new { i.Name, i.Unit }).ToListAsync();
        if (stock.Count == 0)
            stock = await db.Set<OrderMaterialRow>().AsNoTracking().GroupBy(m => new { m.Name, m.Unit }).OrderByDescending(g => g.Count()).Take(300).Select(g => new { g.Key.Name, g.Key.Unit }).ToListAsync();
        return [.. stock.Select(s => (s.Name, s.Unit))];
    }

    /// <summary>Where the text of finished orders and their form do not agree. Only orders with such a difference are returned.</summary>
    internal static async Task<IReadOnlyList<(OrderRow Order, IReadOnlyList<OrderFinding> Found)>> GapsAsync(DmsDb db, string scope, DateTime since, int? id = null)
    {
        var done = await db.Orders.AsNoTracking().Include(o => o.Materials)
            .Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.Result != "" && (id == null ? o.FinishedAt >= since : o.Id == id)).OrderByDescending(o => o.FinishedAt).Take(500).ToListAsync();
        if (done.Count == 0) return [];
        var list = await MaterialNamesAsync(db);
        return [.. done.Select(o => (Order: o, Found: Gaps(o, list))).Where(x => x.Found.Count > 0)];
    }

    private static IReadOnlyList<OrderFinding> Gaps(OrderRow order, IReadOnlyList<(string Name, string Unit)> list) =>
        OrderCheck.Find(order.Result, [.. order.Materials.Select(m => (m.Name, m.Quantity))], order.PersonHours, list);

    /// <summary>
    /// Enters into a finished order what its own text says: the material, taken from the warehouse as usual, and the hours. The dispatcher
    /// who accepts it is written in the history of the order.
    /// </summary>
    public Task<CommandResult> CompleteRecordAsync(int id) => ChangeAsync(id, async (db, order, user) =>
    {
        if (order.Status != OrderStatus.Done) return await Refuse(L("Dopunjava se samo završen nalog."));
        var found = Gaps(order, await MaterialNamesAsync(db));
        if (found.Count == 0) return await Refuse(L("Tekst i podaci naloga se sada slažu."));
        List<string> added = [];
        var notes = "";
        foreach (var f in found)
        {
            if (f.Gap == OrderGap.Hours)
            {
                added.Add(L($"radnih sati {f.Said:0.#} umesto {order.PersonHours:0.#}"));
                order.PersonHours = f.Said;
                continue;
            }
            var (row, note) = await TakeAsync(db, order, f.Name, f.Said - f.Entered, f.Unit, user);
            added.Add($"{row.Name}, {row.Quantity:0.###} {row.Unit}");
            notes += note;
        }
        var done = await Done(order, user, L($"Dopunjeno po tekstu ekipe: {string.Join("; ", added)}"), L($"Nalog {id} je dopunjen."), journal: false);
        return done.Ok && notes != "" ? done with { Message = done.Message + notes } : done;
    });

    /// <summary>What was read and what the crew has left of it, as an example for later.</summary>
    private async Task<ProposalRow> ReadExampleAsync(DmsDb db, OrderRow order, string text, double hours, OutageCause? cause, IReadOnlyList<FilledMaterial> materials, string user)
    {
        var offered = OrderFiller.Read(OutageDesk.Clip(text, 2000), await MaterialNamesAsync(db));
        var found = ModelDesk.CauseOf(offered.Note);
        // The cause is asked for only when the order belongs to an outage.
        var same = offered.PersonHours == hours && (order.OutageId is null || found == (cause ?? OutageCause.Unknown))
            && offered.Materials.Select(m => (m.Name, m.Quantity)).Order().SequenceEqual(materials.Select(m => (m.Name, m.Quantity)).Order());
        return Proposals.Kept(engine, user, "fill", $"fill:{order.Id}", L($"Nalog {order.Id}"), text,
            new { offered = new { cause = found.ToString(), hours = offered.PersonHours, offered.Materials }, final = new { cause = (cause ?? OutageCause.Unknown).ToString(), hours, materials } }, same, order.Id);
    }

    /// <summary>People the crew has to visit. Their data is there only while the work lasts.</summary>
    public async Task<IReadOnlyList<CallRow>> CallersAsync(OrderRow order)
    {
        if (!order.IsActive || await CrewOfUserAsync() is not { } crew || order.CrewId != crew) return [];
        var (id, scope) = (order.Id, engine.Scope);
        await using var db = await factory.CreateDbContextAsync();
        return await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.OrderId == id && c.ClosedAt == null).OrderBy(c => c.Id).ToListAsync();
    }

    /// <summary>
    /// Switching that waits for the crew of the order: steps of the plan that separates its place of work, and any
    /// switch around that place.
    /// </summary>
    public IReadOnlyList<CrewJob> JobsOf(OrderRow order)
    {
        if (!order.IsActive) return [];
        var (s, model) = (engine.Snapshot, engine.Model);
        var plans = s.Plans.Where(p => p.Work?.Order == order.Id).Select(p => p.Id).ToHashSet();
        var around = order.Isolation.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. s.CrewJobs.Where(j => j.PlanId != 0 && plans.Contains(j.PlanId) || !model.IsSupplySwitch(j.Switch) && around.Contains(model.SwitchId(j.Switch)))
            .OrderBy(j => j.Id)];
    }

    /// <summary>Changes when the order or the switching asked of its crew does, so that the phone loads the page again.</summary>
    public string Mark(OrderRow order) =>
        string.Join('-', JobsOf(order).Select(j => $"{j.Id}{(j.ReportedAt is null ? "" : "j")}").Prepend(order.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>What the crew is asked to do, in words, with the step of the plan when there is one.</summary>
    public string JobText(CrewJob job)
    {
        var name = engine.Model.SwitchId(job.Switch);
        var what = job.Standby ? L($"Zauzmi mesto kod {name} i čekaj") : L($"{(job.Close ? L("Uključi") : L("Isključi"))} {name}");
        return engine.Snapshot.Plans.FirstOrDefault(p => p.Id == job.PlanId) is { } plan ? L($"Korak {job.Step + 1} od {plan.Steps.Count}: {what}") : what;
    }

    public SiteState Site(OrderRow order)
    {
        var (time, obstacle) = (engine.Snapshot.Time, order.IsActive ? Obstacle(order) : null);
        var (safety, text) = order switch
        {
            { IsActive: false } => (SiteSafety.None, L($"Nalog je {(order.Status == OrderStatus.Done ? L("završen") : L("otkazan"))}.")),
            { NeedsIsolation: false, Status: OrderStatus.Working } => (SiteSafety.None, L("Radovi su u toku. Nalog ne traži beznaponsko stanje.")),
            { NeedsIsolation: false } => (SiteSafety.None, L("Nalog ne traži beznaponsko stanje.")),
            { Status: OrderStatus.Working } when obstacle is null => (SiteSafety.Allowed, L("Dozvola za rad je izdata. Mesto rada je odvojeno, bez napona i pod zabranom.")),
            { Status: OrderStatus.Working } => (SiteSafety.Danger, L($"Odmah napustite mesto rada i pozovite dispečera. {obstacle}.")),
            { PermissionAskedAt: { } asked } => (SiteSafety.Wait, L($"Dozvola za rad nije izdata. Zahtev je poslat u {asked:HH:mm}, sačekajte odgovor dispečera.")),
            _ => (SiteSafety.Wait, L("Dozvola za rad nije izdata. Ne počinjite rad.")),
        };
        return new(order.Version, safety, text, time);
    }

    /// <summary>Orders whose crew waits for the dispatcher's permission.</summary>
    /// <summary>What similar faults needed, so that the crew takes it along.</summary>
    public async Task<FaultMemoryView?> SimilarAsync(OrderRow order)
    {
        if (order.OutageId is not { } id) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await db.Outages.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.Scope == order.Scope) is { } outage ? await FaultMemory.FindAsync(db, engine, outage) : null;
    }

    public async Task<int> CountAskingAsync()
    {
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        return await db.Orders.CountAsync(o => o.Scope == scope && o.PermissionAskedAt != null && (o.Status == OrderStatus.Assigned || o.Status == OrderStatus.EnRoute));
    }

    // ---- permission --------------------------------------------------------------------------

    /// <summary>The crew reports that it has done a switching step. The dispatcher confirms it, and only then it counts.</summary>
    public Task<CommandResult> ReportSwitchingAsync(int id, int job, int? version = null) => ChangeAsync(id, (_, order, user) =>
    {
        if (JobsOf(order).FirstOrDefault(j => j.Id == job) is not { } found) return Refuse(L("Ta manipulacija više ne čeka ekipu. Osveži stranu."));
        var text = JobText(found);
        var result = engine.ReportCrew(job, user);
        return result.Ok ? Done(order, user, L($"Ekipa javlja da je urađeno: {text}"), L("Javljeno dispečeru. Sledeći korak tek kada on potvrdi."), journal: false)
            : Task.FromResult(result);
    }, crew: true, version: version);

    /// <summary>The crew is at the place and wants to begin. Nothing is allowed by asking.</summary>
    public Task<CommandResult> AskPermissionAsync(int id, int? version = null) => ChangeAsync(id, (_, order, user) =>
    {
        if (!order.NeedsIsolation) return Refuse(L("Za ovaj nalog dozvola nije potrebna."));
        if (order.Status is not (OrderStatus.Assigned or OrderStatus.EnRoute)) return Refuse(L("Nalog ne čeka početak radova."));
        if (order.PermissionAskedAt is not null) return Refuse(L("Zahtev je već poslat."));
        order.PermissionAskedAt = engine.Snapshot.Time;
        return Done(order, user, $"{LogArrived} i traži dozvolu za rad", L("Zahtev je poslat dispečeru. Ne počinjite rad dok dozvola ne stigne."));
    }, crew: true, version: version);

    /// <summary>Only for work that needs no isolation. Everything else begins with the dispatcher's permission.</summary>
    public Task<CommandResult> BeginAsync(int id, int? version = null) => ChangeAsync(id, (db, order, user) =>
        order.NeedsIsolation ? Refuse(L("Dozvolu za rad izdaje dispečer.")) : BeginWorkAsync(db, order, user), crew: true, version: version);

    // ---- photographs -------------------------------------------------------------------------

    /// <returns>The type by content, because a name and a declared type can say anything.</returns>
    public static string? ImageType(ReadOnlySpan<byte> data) =>
        data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : data.Length > 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8) ? "image/webp" : null;

    public Task<CommandResult> AddPhotoAsync(int id, byte[] data) => ChangeAsync(id, async (db, order, user) =>
    {
        if (!order.IsActive) return new(false, L("Nalog je zatvoren."));
        if (data.Length > MaxPhotoBytes) return new(false, L("Slika je veća od 5 MB."));
        if (ImageType(data) is not { } type) return new(false, L("Slika mora da bude JPEG, PNG ili WebP."));
        var hash = Convert.ToHexString(SHA256.HashData(data));
        var hashes = await db.OrderPhotos.Where(p => p.OrderId == id).Select(p => p.Hash).ToListAsync();
        // The answer to the first attempt may have been lost on the way.
        if (hashes.Contains(hash)) return new(true, L("Slika je već dodata"));
        if (hashes.Count >= MaxPhotos) return new(false, L($"Nalog već ima {MaxPhotos} slika."));
        db.OrderPhotos.Add(new() { OrderId = id, Time = engine.Snapshot.Time, User = user, ContentType = type, Hash = hash, Data = data });
        return Complete(order, user, L("Dodata slika"), L("Slika je dodata"), journal: false);
    }, crew: true);

    public async Task<IReadOnlyList<PhotoInfo>> PhotosAsync(int order)
    {
        if (!await MaySeePhotosAsync(order)) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await db.OrderPhotos.Where(p => p.OrderId == order).OrderBy(p => p.Id).Select(p => new PhotoInfo(p.Id, p.Time, p.User)).ToListAsync();
    }

    public async Task<OrderPhotoRow?> PhotoAsync(int order, int photo)
    {
        if (!await MaySeePhotosAsync(order)) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await db.OrderPhotos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == photo && p.OrderId == order);
    }

    /// <summary>There may be people and addresses on them, so whoever only watches the network does not get them.</summary>
    private async Task<bool> MaySeePhotosAsync(int order)
    {
        if (await guard.RequireAsync([.. Roles.Operators, Roles.Crew]) is not { } user) return false;
        await using var db = await factory.CreateDbContextAsync();
        return await Query(db).AnyAsync(o => o.Id == order && (user.Role != Roles.Crew || (o.CrewId != null && o.CrewId == user.CrewId)));
    }

    private async Task<int?> CrewOfUserAsync() => (await guard.RequireAsync([Roles.Crew]))?.CrewId;
}
