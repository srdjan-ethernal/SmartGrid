using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="OnHand">In the warehouse, null when it does not keep such a thing.</param>
public sealed record JobMaterial(NeededMaterial Need, double? OnHand)
{
    public bool Short => OnHand is { } have && have < Need.Usual;
}

/// <param name="Planned">Hours between the planned beginning and end, null without them.</param>
public sealed record JobAdvice(JobNeed Need, IReadOnlyList<JobMaterial> Materials, double? Planned)
{
    /// <summary>The plan is clearly shorter than such jobs usually are.</summary>
    public bool TooShort => Planned is { } p && Need.Hours is { } usual && p < 0.8 * usual;
}

/// <param name="Here">So many orders it has finished at this very place.</param>
/// <param name="Last">The last of them.</param>
/// <param name="Similar">So many of the most similar jobs were its own.</param>
public sealed record CrewKnowledge(CrewRow Crew, int Here, DateTime? Last, int Similar);

/// <summary>Finished jobs, ready for comparison. Read again after a few minutes.</summary>
public sealed class JobHistory
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    private (GridEngine Engine, DateTime Read, IReadOnlyList<PastJob> Jobs)? _last;

    public async Task<IReadOnlyList<PastJob>> OfAsync(IDbContextFactory<DmsDb> factory, GridEngine engine)
    {
        if (_last is { } l && l.Engine == engine && DateTime.UtcNow - l.Read < Fresh) return l.Jobs;
        await using var db = await factory.CreateDbContextAsync();
        var jobs = await JobDesk.PastAsync(db, engine);
        _last = (engine, DateTime.UtcNow, jobs);
        return jobs;
    }
}

/// <summary>Helps with a new job: reads the order from a sentence, says what such a job usually takes, and what is open at the same place already.</summary>
public sealed class JobDesk(AccessGuard guard, GridEngine engine, JobHistory history, IDbContextFactory<DmsDb> factory)
{
    private const int Years = 3, MaxJobs = 2000;
    public const int KnowledgeYears = 5;

    /// <summary>Nothing is written down yet; the person sees the form and corrects it.</summary>
    public async Task<OrderDraft?> ReadAsync(string text) =>
        await guard.RequireAsync(Roles.Operators) is null || string.IsNullOrWhiteSpace(text) ? null : OrderDraftReader.Read(OutageDesk.Clip(text, 500), engine.Snapshot.Time, engine.Model);

    /// <summary>What was read, as a form. What the sentence does not say stays as it was.</summary>
    public static void Fill(OrderInput input, OrderDraft d, string text)
    {
        input.Title = OutageDesk.Clip(d.Title, 150);
        if (KindOf(d.Kind) is { } kind) input.Kind = kind;
        if (PriorityOf(d.Priority) is var priority && priority != OrderPriority.Normal) input.Priority = priority;
        if (d.Place != "") input.Element = d.Place;
        if (d.From is not null) (input.PlannedFrom, input.PlannedTo) = (d.From, d.To);
        if (d.Isolate is { } isolate) input.NeedsIsolation = isolate;
        if (input.Description == "" && d.Unclear.Count > 0) input.Description = OutageDesk.Clip(text, 2000);
    }

    public static OrderKind? KindOf(string kind) => kind switch { "repair" => OrderKind.Repair, "maintenance" => OrderKind.Maintenance, "inspection" => OrderKind.Inspection, "connection" => OrderKind.Connection, _ => null };
    private static OrderPriority PriorityOf(string priority) => priority switch { "low" => OrderPriority.Low, "high" => OrderPriority.High, "urgent" => OrderPriority.Urgent, _ => OrderPriority.Normal };

    /// <summary>What was read from the sentence and what the person has left of it, as an example for later.</summary>
    public async Task KeepAsync(int order, string text, OrderDraft read, OrderInput final)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return;
        var offered = new OrderInput { Kind = final.Kind, Element = "" };
        Fill(offered, read, text);
        object Shape(OrderInput i) => new { kind = i.Kind.ToString(), priority = i.Priority.ToString(), title = i.Title, place = i.Element, from = i.PlannedFrom, to = i.PlannedTo, isolate = i.NeedsIsolation };
        var same = Shape(offered).Equals(Shape(final));
        await using var db = await factory.CreateDbContextAsync();
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "draft", $"draft:{order}", L($"Nalog {order}"), text, new { offered = Shape(offered), final = Shape(final), unclear = read.Unclear.Count }, same, order));
        await db.SaveChangesAsync();
    }

    /// <summary>Active orders at the same place, so that nobody is sent twice.</summary>
    public async Task<IReadOnlyList<OrderRow>> OpenAtAsync(string element)
    {
        if (await guard.RequireAsync(Roles.Operators) is null || GridElement.Find(engine.Model, element) is not { } place) return [];
        var (scope, id) = (engine.Scope, place.Id);
        await using var db = await factory.CreateDbContextAsync();
        return await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Element == id && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).OrderBy(o => o.Id).Take(5).ToListAsync();
    }

    /// <returns>Null when there are too few similar jobs to say anything.</returns>
    public async Task<JobAdvice?> NeedsAsync(string text, OrderKind kind, string element, DateTime? from, DateTime? to)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        if (JobNeeds.Find(text, kind.ToString(), PlaceKind(engine.Model, element), await history.OfAsync(factory, engine)) is not { } need) return null;
        await using var db = await factory.CreateDbContextAsync();
        var names = need.Materials.Select(m => m.Name.ToLower()).ToList();
        var stock = names.Count == 0 ? [] : await db.StockItems.AsNoTracking().Where(i => names.Contains(i.Name.ToLower())).Select(i => new { i.Name, i.Quantity }).ToListAsync();
        return new(need, [.. need.Materials.Select(m => new JobMaterial(m, stock.Where(s => string.Equals(s.Name, m.Name, StringComparison.OrdinalIgnoreCase)).Select(s => (double?)s.Quantity).FirstOrDefault()))],
            from is { } a && to is { } b ? (b - a).TotalHours : null);
    }

    public Task<JobAdvice?> NeedsAsync(OrderRow o) => NeedsAsync(o.Title, o.Kind, o.Element, o.PlannedFrom, o.PlannedTo);

    /// <summary>What earlier crews have written about the place itself.</summary>
    public async Task<IReadOnlyList<KnownPlaceNote>> AboutPlaceAsync(OrderRow o)
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await PlaceMemory.FindAsync(db, engine, o.Element, o.Id);
    }

    /// <summary>It is no longer so at the place. The note stays in its order, and the answer is kept as an example.</summary>
    public async Task<CommandResult> OutdatedAsync(OrderRow o, string key)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return OutageDesk.Denied;
        await using var db = await factory.CreateDbContextAsync();
        if ((await PlaceMemory.FindAsync(db, engine, o.Element, o.Id)).FirstOrDefault(n => n.Key == key) is not { } note) return new(false, L("Ta beleška se više ne prikazuje."));
        db.Proposals.Add(Proposals.Kept(engine, user.UserName!, "site", key, L($"Beleška o mestu {o.Element}"), note.Sentence, new { kind = note.Kind.ToString(), days = (int)(engine.Snapshot.Time - note.At).TotalDays }, false, o.Id));
        await db.SaveChangesAsync();
        return new(true, L("Beleška se više neće prikazivati."));
    }

    /// <summary>Who has worked at this place or done such a job. Experience from the orders and not a grade of the crew.</summary>
    /// <param name="Compared">So many similar jobs were found.</param>
    public async Task<(IReadOnlyList<CrewKnowledge> Crews, int Compared)> KnowersAsync(OrderRow order)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return ([], 0);
        var similar = JobNeeds.Similar(order.Title, order.Kind.ToString(), PlaceKind(engine.Model, order.Element), await history.OfAsync(factory, engine)).Select(j => j.Id).Where(i => i != order.Id).ToList();
        if (similar.Count < JobNeeds.Least) similar = [];
        var (scope, id, element, since) = (engine.Scope, order.Id, order.Element, engine.Snapshot.Time.AddYears(-KnowledgeYears));
        await using var db = await factory.CreateDbContextAsync();
        var done = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Id != id && o.Status == OrderStatus.Done && o.CrewId != null && o.FinishedAt >= since && (element != "" && o.Element == element || similar.Contains(o.Id)))
            .Select(o => new { o.Id, Crew = o.CrewId!.Value, o.Element, o.FinishedAt }).ToListAsync();
        var crews = await db.Crews.AsNoTracking().Where(c => c.Active).ToListAsync();
        return ([.. crews.Select(c =>
        {
            var own = done.Where(o => o.Crew == c.Id).ToList();
            var here = own.Where(o => element != "" && o.Element == element).ToList();
            return new CrewKnowledge(c, here.Count, here.Max(o => o.FinishedAt), own.Count(o => similar.Contains(o.Id)));
        }).Where(k => k.Here + k.Similar > 0).OrderByDescending(k => k.Here).ThenByDescending(k => k.Similar).ThenBy(k => k.Crew.Name)], similar.Count);
    }

    private static string PlaceKind(GridModel model, string element) => GridElement.Find(model, element)?.Kind.ToString() ?? "";

    internal static async Task<IReadOnlyList<PastJob>> PastAsync(DmsDb db, GridEngine engine)
    {
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddYears(-Years));
        var done = await db.Orders.AsNoTracking().Include(o => o.Materials).Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.FinishedAt >= since).OrderByDescending(o => o.FinishedAt).Take(MaxJobs).ToListAsync();
        return [.. done.Select(o => new PastJob(o.Id, o.Kind.ToString(), $"{o.Title}. {o.Result}", PlaceKind(engine.Model, o.Element), o is { StartedAt: { } a, FinishedAt: { } b } ? (b - a).TotalHours : 0, o.PersonHours,
            [.. o.Materials.Select(m => (m.Name, m.Unit, m.Quantity))]))];
    }

    /// <summary>What was told to the crew to bring, and what it has really used. Null when nothing could be told.</summary>
    internal static async Task<ProposalRow?> ExampleAsync(DmsDb db, GridEngine engine, OrderRow order, double hours, string user)
    {
        if (JobNeeds.Find(order.Title, order.Kind.ToString(), PlaceKind(engine.Model, order.Element), [.. (await PastAsync(db, engine)).Where(j => j.Id != order.Id)]) is not { Materials.Count: > 0 } need) return null;
        var used = order.Materials.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase).Select(g => new { name = g.Key, quantity = g.Sum(m => m.Quantity) }).ToList();
        var same = used.Count == need.Materials.Count && need.Materials.All(n => used.Any(u => string.Equals(u.name, n.Name, StringComparison.OrdinalIgnoreCase) && u.quantity <= n.Usual));
        return Proposals.Kept(engine, user, "needs", $"needs:{order.Id}", L($"Nalog {order.Id}"), order.Title, new
        {
            kind = order.Kind.ToString(), similar = need.Jobs.Count, offered = new { hours = need.PersonHours, materials = need.Materials.Select(m => new { name = m.Name, quantity = m.Usual }) }, used = new { hours, materials = used },
        }, same, order.Id);
    }
}
