using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <param name="LastDone">Null when the job has never been recorded.</param>
/// <param name="Order">The open order that will carry the job out.</param>
public sealed record DueJob(AssetRow Asset, MaintenancePlanRow Plan, DateOnly? LastDone, DateOnly DueOn, int? Order);

/// <param name="Rated">The last inspection that gave a rating.</param>
/// <param name="Known">False when the element is no longer in the network.</param>
public sealed record AssetView(AssetRow Asset, AssetAssessment Assessment, AssetRecordRow? Rated, IReadOnlyList<DueJob> Jobs, bool Known)
{
    /// <summary>Its own, in the last <see cref="AssetRules.FailureYears"/> years and since it was installed.</summary>
    public int Failures { get; init; }
    /// <summary>Since when they are counted.</summary>
    public DateOnly CountedFrom { get; init; }
}

/// <param name="Today">The day in the network, which is not the real one in a simulation.</param>
/// <param name="Missing">Parts of the network without any equipment entered.</param>
public sealed record AssetBook(DateOnly Today, IReadOnlyList<AssetView> Assets, IReadOnlyList<DueJob> Jobs, IReadOnlyList<ProposedAsset> Missing)
{
    private readonly Lazy<IReadOnlyDictionary<int, AssetCondition>> _conditions = new(() => Assets.ToDictionary(v => v.Asset.Id, v => v.Assessment.Condition));
    public AssetCondition ConditionOf(int asset) => _conditions.Value[asset];
}

/// <summary>Reads the equipment and works out its condition, risk and periodic jobs.</summary>
public sealed class AssetReports(IDbContextFactory<DmsDb> factory, WorkFeed feed)
{
    private readonly Lock _gate = new();
    private (GridEngine Engine, DateOnly Today, long Version, Task<AssetBook> Book)? _shared;

    /// <summary>
    /// One copy for all open pages, read again only after a change. Decisions that are written down must use
    /// <see cref="ReadAsync(GridEngine)"/> instead.
    /// </summary>
    public Task<AssetBook> ReadSharedAsync(GridEngine engine)
    {
        lock (_gate)
        {
            var (today, version) = (Today(engine), feed.Version);
            if (_shared is { } s && s.Engine == engine && s.Today == today && s.Version == version && !s.Book.IsFaulted) return s.Book;
            // A large network takes a moment, and the page must stay alive in the meantime.
            var book = Task.Run(() => ReadAsync(engine));
            _shared = (engine, today, version, book);
            return book;
        }
    }

    /// <summary>Damage done by somebody else, or by the weather, says nothing about the equipment.</summary>
    private static readonly OutageCause[] OwnFailures = [OutageCause.Unknown, OutageCause.Equipment, OutageCause.Overload];

    public static DateOnly Today(GridEngine engine) => DateOnly.FromDateTime(engine.Snapshot.Time);

    public Task<AssetBook> ReadAsync(GridEngine engine) => ReadAsync(engine, null);

    public async Task<AssetView?> FindAsync(GridEngine engine, int id) => (await ReadAsync(engine, id)).Assets.FirstOrDefault();

    private async Task<AssetBook> ReadAsync(GridEngine engine, int? only)
    {
        var (scope, today) = (engine.Scope, Today(engine));
        await using var db = await factory.CreateDbContextAsync();
        var assets = await db.Assets.AsNoTracking().Where(a => a.Scope == scope && (only == null || a.Id == only)).OrderBy(a => a.Code).ToListAsync();
        var plans = await db.MaintenancePlans.AsNoTracking().Where(p => p.Active).ToListAsync();
        var lives = await LivesAsync(db);
        var orders = (await db.Orders.AsNoTracking()
            .Where(o => o.Scope == scope && o.PlanId != null && (only == null || o.AssetId == only) && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Select(o => new { o.Id, o.AssetId, o.PlanId }).ToListAsync()).ToLookup(o => (o.AssetId, o.PlanId), o => o.Id);

        // Texts are left out, because there can be a great many records.
        var records = (await db.AssetRecords.AsNoTracking()
            .Where(r => r.WithdrawnBy == "" && (only == null || r.AssetId == only) && db.Assets.Any(a => a.Id == r.AssetId && a.Scope == scope))
            .Select(r => new AssetRecordRow { Id = r.Id, AssetId = r.AssetId, Date = r.Date, Kind = r.Kind, Rating = r.Rating, PlanId = r.PlanId, OutageId = r.OutageId })
            .ToListAsync()).ToLookup(r => r.AssetId);
        var since = today.AddYears(-AssetRules.FailureYears);
        var (from, until) = (since.ToDateTime(default), today.AddDays(1).ToDateTime(default));
        var faults = (await db.Outages.AsNoTracking()
            .Where(o => o.Scope == scope && o.Section != null && o.StartedAt >= from && o.StartedAt < until && !o.ForceMajeure && OwnFailures.Contains(o.Cause))
            .Select(o => new { o.Section, o.StartedAt }).ToListAsync())
            .ToLookup(o => o.Section!, o => DateOnly.FromDateTime(o.StartedAt), StringComparer.OrdinalIgnoreCase);

        // A temperature sensor in the station says how fast the insulation of its transformer ages.
        var ageing = (await db.Sensors.AsNoTracking()
                .Where(s => s.Scope == scope && s.Kind == SensorKind.TransformerTemperature && s.AgeingHours >= TransformerAgeing.LeastHours).ToListAsync())
            .GroupBy(s => s.Station, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.MaxBy(s => s.AgedHours / s.AgeingHours)!, StringComparer.OrdinalIgnoreCase);
        var customers = AssetRules.CustomersThrough(engine.Model);
        var views = assets.Select(View).ToList();
        var covered = assets.Where(a => a.Status != AssetStatus.Retired).Select(a => (AssetRules.PlaceOf(a.Kind), a.Element.ToUpperInvariant())).ToHashSet();
        var missing = only is not null ? [] : AssetRules.FromNetwork(engine.Model).Where(p => !Covered(p)).ToList();
        return new(today, views, [.. views.SelectMany(v => v.Jobs).OrderBy(j => j.DueOn).ThenBy(j => j.Asset.Code)], missing);

        bool Covered(ProposedAsset p) => covered.Contains((AssetRules.PlaceOf(p.Kind), p.Element.ToUpperInvariant()));

        AssetView View(AssetRow a)
        {
            var known = a.Element == "" || customers.ContainsKey(a.Element);
            var mine = records[a.Id].ToList();
            var rated = mine.Where(r => r.Rating is not null && r.Date <= today).OrderByDescending(r => r.Date).ThenByDescending(r => r.Id).FirstOrDefault();
            var begin = a.InstalledOn > since ? a.InstalledOn.Value : since;
            // A repair after an outage is the same failure, and the outage has already been counted.
            var failures = mine.Count(r => r is { Kind: AssetRecordKind.Repair, OutageId: null } && r.Date >= begin && r.Date <= today)
                + (AssetRules.PlaceOf(a.Kind) == ElementKind.Section ? faults[a.Element].Count(d => d >= begin) : 0);
            var active = a.Status == AssetStatus.InService;
            var assessment = AssetRules.Assess(new(a.InstalledOn, a.YearMade, lives[a.Kind], rated?.Rating, rated?.Date, failures,
                active && a.Element != "" && known ? customers[a.Element] : null), today);
            if (a.Kind == AssetKind.DistributionTransformer && active && assessment.Health is { } health && ageing.TryGetValue(a.Element, out var sensor))
                assessment = assessment with { Health = AssetRules.Ageing(health, sensor.AgedHours / sensor.AgeingHours, sensor.AgeingHours) };
            var jobs = !active ? [] : plans.Where(p => p.AssetKind == a.Kind).Select(p =>
            {
                var done = mine.Where(r => r.PlanId == p.Id).Max(r => (DateOnly?)r.Date);
                return new DueJob(a, p, done, AssetRules.Due(p.Months, done, a.InstalledOn, p.FirstDue), orders[(a.Id, p.Id)].Select(o => (int?)o).FirstOrDefault());
            }).OrderBy(j => j.DueOn).ToList();
            return new(a, assessment, rated, jobs, known) { Failures = failures, CountedFrom = begin };
        }
    }

    /// <summary>A fault of the equipment itself, with a place: the section found faulty, or the station of a low-voltage fault.</summary>
    public static bool IsOwnFailure(OutageRow o) => !o.ForceMajeure && o.PlannedOrderId == null && OwnFailures.Contains(o.Cause)
        && (o.Section != null || o.Origin == OutageOrigin.Reported);

    /// <summary>Whether what was done has helped.</summary>
    public async Task<IReadOnlyList<WorkEffect>> WorkEffectsAsync(GridEngine engine)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await WorkResults.FindAsync(db, engine);
    }

    /// <summary>The newest open order of every element.</summary>
    public async Task<IReadOnlyDictionary<string, int>> OpenOrdersByElementAsync(string scope)
    {
        await using var db = await factory.CreateDbContextAsync();
        return (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Element != "" && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Select(o => new { o.Id, o.Element }).ToListAsync())
            .GroupBy(o => o.Element, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(o => o.Id), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Places where own faults repeat, the most first. A fault in the low-voltage network belongs to its station.</summary>
    public async Task<IReadOnlyList<RepeatedFault>> RepeatedAsync(GridEngine engine)
    {
        var (scope, today, model) = (engine.Scope, Today(engine), engine.Model);
        var (from, until) = (today.AddYears(-AssetRules.FailureYears).ToDateTime(default), today.AddDays(1).ToDateTime(default));
        await using var db = await factory.CreateDbContextAsync();
        var outages = await db.Outages.AsNoTracking()
            .Where(o => o.Scope == scope && o.StartedAt >= from && o.StartedAt < until && !o.ForceMajeure && o.PlannedOrderId == null && OwnFailures.Contains(o.Cause)
                && (o.Section != null || o.Origin == OutageOrigin.Reported))
            .Select(o => new { o.Id, o.StartedAt, o.Section, Station = o.Stations.OrderBy(s => s.Position).Select(s => s.Station).FirstOrDefault() })
            .ToListAsync();
        var places = outages.Select(o => (o.Id, o.StartedAt, Element: GridElement.Find(model, o.Section ?? o.Station)))
            .Where(x => x.Element is { Kind: not ElementKind.Switch })
            .GroupBy(x => x.Element!.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= RepeatedFault.Repeated).ToList();
        if (places.Count == 0) return [];

        var ids = places.Select(g => g.Key).ToList();
        var open = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && ids.Contains(o.Element) && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled)
            .Select(o => new { o.Id, o.Element }).ToListAsync()).ToLookup(o => o.Element, o => o.Id, StringComparer.OrdinalIgnoreCase);
        var book = await ReadAsync(engine);
        var assets = book.Assets.Where(v => v.Asset.Status == AssetStatus.InService && v.Asset.Element != "").ToLookup(v => v.Asset.Element, StringComparer.OrdinalIgnoreCase);
        return [.. places.Select(g =>
        {
            var mine = assets[g.Key].ToList();
            var faults = g.OrderByDescending(x => x.StartedAt).Select(x => (x.Id, x.StartedAt)).ToList();
            var replace = faults.Count >= RepeatedFault.ForReplacement || mine.Any(v => v.Assessment.Condition == AssetCondition.Critical);
            return new RepeatedFault(g.First().Element!, faults, mine, open[g.Key].Select(o => (int?)o).Max(), replace);
        }).OrderByDescending(r => r.Faults.Count).ThenByDescending(r => r.Faults[0].Time)];
    }

    /// <summary>The whole history, with withdrawn records.</summary>
    public async Task<IReadOnlyList<AssetRecordRow>> RecordsAsync(int asset)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.AssetRecords.AsNoTracking().Where(r => r.AssetId == asset).OrderByDescending(r => r.Date).ThenByDescending(r => r.Id).ToListAsync();
    }

    /// <summary>Outages caused by a fault on this section.</summary>
    public async Task<IReadOnlyList<OutageRow>> FaultsAsync(string scope, string section)
    {
        if (section == "") return [];
        await using var db = await factory.CreateDbContextAsync();
        return await db.Outages.AsNoTracking().Where(o => o.Scope == scope && o.Section == section).OrderByDescending(o => o.StartedAt).Take(100).ToListAsync();
    }

    /// <summary>The asset this one replaced, and the one that took its place.</summary>
    public async Task<(AssetRow? Before, AssetRow? After)> NeighboursAsync(AssetRow asset)
    {
        await using var db = await factory.CreateDbContextAsync();
        var scope = asset.Scope;
        return (await db.Assets.AsNoTracking().FirstOrDefaultAsync(a => a.Scope == scope && a.Id == asset.ReplacesId),
            await db.Assets.AsNoTracking().FirstOrDefaultAsync(a => a.Scope == scope && a.ReplacesId == asset.Id));
    }

    public async Task<IReadOnlyList<MaintenancePlanRow>> PlansAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.MaintenancePlans.AsNoTracking().OrderByDescending(p => p.Active).ThenBy(p => p.AssetKind).ThenBy(p => p.Title).ToListAsync();
    }

    public async Task<IReadOnlyDictionary<AssetKind, int?>> LivesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await LivesAsync(db);
    }

    private static async Task<IReadOnlyDictionary<AssetKind, int?>> LivesAsync(DmsDb db)
    {
        var entered = await db.AssetLives.AsNoTracking().ToDictionaryAsync(l => l.Kind, l => (int?)l.Years);
        return Enum.GetValues<AssetKind>().ToDictionary(k => k, k => entered.TryGetValue(k, out var years) ? years : AssetRules.DefaultLife(k));
    }

    /// <summary>The same file can be corrected and imported again.</summary>
    public static byte[] Export(AssetBook book, string network, string mode) => ExcelAssets.Export(
        book.Assets.Select(v => new AssetLine(0, v.Asset.Code, v.Asset.Kind, v.Asset.Status, v.Asset.Name, v.Asset.Element, v.Asset.Location, v.Asset.Manufacturer,
            v.Asset.Type, v.Asset.Serial, v.Asset.YearMade, v.Asset.InstalledOn, v.Asset.RetiredOn, v.Asset.RatedValue, v.Asset.LengthKm, v.Asset.Note, v.Rated?.Date, v.Rated?.Rating)),
        new("Stanje i rizik", ["Inventarski broj", "Vrsta", "Element", "Stanje", "Rizik", "Potrošača", "Starost (god.)", "Kraj očekivanog veka", "Iz čega je izvedeno"],
            book.Assets.Where(v => v.Asset.Status == AssetStatus.InService).OrderByDescending(v => v.Assessment.Risk).ThenByDescending(v => v.Assessment.Condition).Select(v =>
                new object?[] { v.Asset.Code, v.Asset.Kind.Text(), v.Asset.Element, v.Assessment.Condition.Text(), v.Assessment.Risk.Text(), v.Assessment.Customers,
                    v.Assessment.AgeYears, v.Assessment.EndOfLife, string.Join("; ", v.Assessment.Reasons) })),
        new("Rokovi", ["Rok", "Inventarski broj", "Vrsta", "Element", "Posao", "Poslednji put", "Nalog"],
            book.Jobs.Select(j => new object?[] { j.DueOn, j.Asset.Code, j.Asset.Kind.Text(), j.Asset.Element, j.Plan.Title, j.LastDone, j.Order })),
        new("Podaci", ["Podatak", "Vrednost"],
            [[L("Mreža"), network], [L("Režim rada"), mode], [L("Dan u mreži"), Labels.Day(book.Today)],
             [L("Pravilo"), L($"O stanju odlučuje najlošija činjenica: ocena sa pregleda (važi {AssetRules.RatingYears} godina), starost prema očekivanom veku i broj kvarova u poslednjih {AssetRules.FailureYears} godina. Rizik spaja stanje i broj potrošača koji se preko elementa napajaju u osnovnom uklopnom stanju.")]]));
}

/// <summary>
/// A section or a station where the equipment failed again and again, with what should be done about it. Damage by
/// somebody else or by the weather is not counted, as in the condition of the equipment.
/// </summary>
/// <param name="Faults">Days of the outages, the latest first.</param>
/// <param name="Assets">Equipment in service at that place.</param>
/// <param name="Order">An open order for that place, which may already be the answer.</param>
/// <param name="Replace">So many faults, or equipment in critical condition: a look is no longer enough.</param>
public sealed record RepeatedFault(GridElement Element, IReadOnlyList<(int Outage, DateTime Time)> Faults, IReadOnlyList<AssetView> Assets, int? Order, bool Replace)
{
    /// <summary>Faults at one place within <see cref="AssetRules.FailureYears"/> years from which on it is a pattern.</summary>
    public const int Repeated = 2, ForReplacement = 3;

    public string Proposal => Replace ? L("Zamena ili rekonstrukcija") : L("Pregled i merenje");
    public OrderKind Kind => Replace ? OrderKind.Maintenance : OrderKind.Inspection;
}
