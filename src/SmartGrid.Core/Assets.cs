namespace SmartGrid.Core;

public enum AssetKind { Cable, OverheadLine, CircuitBreaker, LoadBreakSwitch, PowerTransformer, DistributionTransformer, Station, Protection, RemoteUnit, Other }

/// <summary>Ordered from the best to the worst, so that conditions can be compared.</summary>
public enum AssetCondition { Unknown, Good, Fair, Poor, Critical }

/// <summary>Only equipment in service is assessed and has periodic jobs.</summary>
public enum AssetStatus { InService, Reserve, OutOfService, Retired }

public enum AssetImpact { Unknown, Small, Medium, Large }

public enum AssetRisk { Unknown, Low, Medium, High, VeryHigh }

/// <summary>What is known about a piece of equipment. Null means that nobody has entered it.</summary>
/// <param name="Rating">Given by people at the last inspection, from 1 (unusable) to 5 (as new).</param>
/// <param name="Failures">In the last <see cref="AssetRules.FailureYears"/> years, since it was installed.</param>
/// <param name="Customers">Supplied through it in the normal state, null when it has no place in the network.</param>
public sealed record AssetFacts(DateOnly? InstalledOn, int? YearMade, int? LifeYears, int? Rating, DateOnly? RatedOn, int Failures, int? Customers);

/// <param name="Reasons">Everything the condition was derived from, so that nobody has to trust a bare mark.</param>
public sealed record AssetAssessment(AssetCondition Condition, AssetImpact Impact, AssetRisk Risk, int? Customers, int? AgeYears, int? EndOfLife, IReadOnlyList<string> Reasons);

/// <summary>An asset that follows from the network itself. Only what the network really says is filled in.</summary>
public sealed record ProposedAsset(AssetKind Kind, string Element, string Name, string Type, double? LengthKm, double? RatedValue);

public static class AssetNames
{
    public static string Text(this AssetKind kind) => kind switch
    {
        AssetKind.Cable => "Kabl",
        AssetKind.OverheadLine => "Nadzemni vod",
        AssetKind.CircuitBreaker => "Prekidač",
        AssetKind.LoadBreakSwitch => "Rastavljač snage",
        AssetKind.PowerTransformer => "Energetski transformator",
        AssetKind.DistributionTransformer => "Distributivni transformator",
        AssetKind.Station => "Stanica",
        AssetKind.Protection => "Zaštita",
        AssetKind.RemoteUnit => "Daljinska stanica",
        _ => "Ostalo",
    };

    public static string Text(this AssetStatus status) => status switch
    {
        AssetStatus.InService => "U pogonu",
        AssetStatus.Reserve => "Rezerva",
        AssetStatus.OutOfService => "Van pogona",
        _ => "Rashodovano",
    };

    public static string Text(this AssetCondition condition) => condition switch
    {
        AssetCondition.Good => "Dobro",
        AssetCondition.Fair => "Zadovoljava",
        AssetCondition.Poor => "Loše",
        AssetCondition.Critical => "Kritično",
        _ => "Nije poznato",
    };

    public static string Text(this AssetRisk risk) => risk switch
    {
        AssetRisk.Low => "Nizak",
        AssetRisk.Medium => "Srednji",
        AssetRisk.High => "Visok",
        AssetRisk.VeryHigh => "Vrlo visok",
        _ => "Nije poznat",
    };

    /// <summary>What the rated value of this kind means, or null when it has none.</summary>
    public static string? RatedValue(this AssetKind kind) => kind switch
    {
        AssetKind.PowerTransformer or AssetKind.DistributionTransformer => "Naznačena snaga (kVA)",
        AssetKind.Cable or AssetKind.OverheadLine or AssetKind.CircuitBreaker or AssetKind.LoadBreakSwitch => "Naznačena struja (A)",
        _ => null,
    };
}

/// <summary>
/// Condition and risk by a few fixed rules. The worst fact decides; nothing is averaged, because one serious
/// defect must not be hidden by good figures elsewhere.
/// </summary>
public static class AssetRules
{
    public const int RatingYears = 5, FailureYears = 5;
    public const int MediumImpact = 100, LargeImpact = 1000;

    /// <summary>Starting values. Every utility should enter its own.</summary>
    public static int? DefaultLife(AssetKind kind) => kind switch
    {
        AssetKind.Cable or AssetKind.OverheadLine or AssetKind.PowerTransformer or AssetKind.DistributionTransformer => 40,
        AssetKind.CircuitBreaker or AssetKind.LoadBreakSwitch => 30,
        AssetKind.Station => 50,
        AssetKind.Protection or AssetKind.RemoteUnit => 15,
        _ => null,
    };

    public static ElementKind? PlaceOf(AssetKind kind) => kind switch
    {
        AssetKind.Cable or AssetKind.OverheadLine => ElementKind.Section,
        AssetKind.CircuitBreaker or AssetKind.LoadBreakSwitch => ElementKind.Switch,
        AssetKind.PowerTransformer or AssetKind.DistributionTransformer or AssetKind.Station => ElementKind.Station,
        _ => null, // protection, remote units and the rest can be anywhere
    };

    public static AssetAssessment Assess(AssetFacts facts, DateOnly today)
    {
        var condition = AssetCondition.Unknown;
        var reasons = new List<string>();
        void Found(AssetCondition found, string reason)
        {
            if (found > condition) condition = found;
            reasons.Add(reason);
        }

        var rated = false;
        if (facts is { Rating: { } rating, RatedOn: { } on })
        {
            rated = on.AddYears(RatingYears) >= today;
            if (rated)
                Found(rating switch { >= 4 => AssetCondition.Good, 3 => AssetCondition.Fair, 2 => AssetCondition.Poor, _ => AssetCondition.Critical }, $"Ocena {rating} na pregledu {on:dd.MM.yyyy.}");
            else
                reasons.Add($"Ocena {rating} je iz {on.Year}. godine i više se ne računa");
        }

        int? start = facts.InstalledOn?.Year ?? facts.YearMade;
        int? age = facts.InstalledOn is { } installed ? FullYears(installed, today) : today.Year - facts.YearMade;
        int? end = start + facts.LifeYears;
        if (age is { } years && facts.LifeYears is { } life and > 0)
        {
            var used = (double)years / life;
            // Somebody who has seen the equipment knows more than the calendar does.
            var spent = rated ? AssetCondition.Fair : AssetCondition.Poor;
            Found(used >= 1 ? spent : used >= 0.75 ? AssetCondition.Fair : AssetCondition.Good,
                $"Starost {years} od očekivanih {life} godina{(used >= 1 && rated ? ", ali je skoro pregledano" : "")}");
        }
        else if (age is null) reasons.Add("Starost nije poznata");

        if (facts.Failures > 0)
            Found(facts.Failures switch { 1 => AssetCondition.Fair, 2 => AssetCondition.Poor, _ => AssetCondition.Critical }, $"Kvarova u poslednjih {FailureYears} godina: {facts.Failures}");

        var impact = facts.Customers switch { null => AssetImpact.Unknown, < MediumImpact => AssetImpact.Small, < LargeImpact => AssetImpact.Medium, _ => AssetImpact.Large };
        return new(condition, impact, Risk(condition, impact), facts.Customers, age, end, reasons);
    }

    public static AssetRisk Risk(AssetCondition condition, AssetImpact impact) => (condition, impact) switch
    {
        (AssetCondition.Unknown, _) or (_, AssetImpact.Unknown) => AssetRisk.Unknown,
        (AssetCondition.Good, _) or (AssetCondition.Fair, AssetImpact.Small) => AssetRisk.Low,
        (AssetCondition.Fair, _) or (AssetCondition.Poor, AssetImpact.Small) => AssetRisk.Medium,
        (AssetCondition.Poor, _) or (AssetCondition.Critical, AssetImpact.Small) => AssetRisk.High,
        _ => AssetRisk.VeryHigh,
    };

    /// <summary>When a periodic job is due.</summary>
    /// <param name="lastDone">Null when nobody has recorded it yet.</param>
    /// <param name="firstDue">For equipment without any record. Newer equipment waits for its own first interval.</param>
    public static DateOnly Due(int months, DateOnly? lastDone, DateOnly? installedOn, DateOnly firstDue) =>
        lastDone?.AddMonths(months) ?? (installedOn?.AddMonths(months) is { } own && own > firstDue ? own : firstDue);

    /// <summary>Customers supplied through every station, section and switch in the normal state, by identifier.</summary>
    public static IReadOnlyDictionary<string, int> CustomersThrough(GridModel model)
    {
        var topology = Topology.Trace(model, model.NormalState());
        var below = new int[model.NodeCount];
        foreach (var bus in model.Buses) below[bus.Index] = bus.Customers;
        foreach (var node in topology.Order.Reverse())
            if (topology.ParentSwitch[node] is var sw and >= 0) below[model.OtherNode(sw, node)] += below[node];
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        // The same order as in GridElement.Find, should two elements carry the same identifier.
        foreach (var b in model.Buses) result.TryAdd(b.Id, below[b.Index]);
        foreach (var b in model.Branches) result.TryAdd(b.Id, below[model.BranchNode(b.Index)]);
        foreach (var s in model.Switches.Where(s => s.IsOperable))
        {
            var (bus, branch) = (s.Bus, model.BranchNode(s.Branch));
            result.TryAdd(s.Id, topology.ParentSwitch[bus] == s.Index ? below[bus] : topology.ParentSwitch[branch] == s.Index ? below[branch] : 0);
        }
        return result;
    }

    /// <summary>
    /// Cables, switches, stations and the transformers in substations. Distribution transformers are left out,
    /// because the network does not say how many there are.
    /// </summary>
    public static IEnumerable<ProposedAsset> FromNetwork(GridModel model) =>
    [
        .. model.Substations.Select(s => new ProposedAsset(AssetKind.PowerTransformer, model.Buses[s.Bus].Id, $"Transformator {s.Name}", "", null, s.RatedMva * 1000)),
        .. model.Buses.Where(b => !b.IsSource).Select(b => new ProposedAsset(AssetKind.Station, b.Id, $"TS {b.Id} {b.Name}".Trim(), "", null, null)),
        // Whether it is a cable or an overhead line is not known for sure, people can correct it.
        .. model.Branches.Select(b => new ProposedAsset(AssetKind.Cable, b.Id, $"Vod {b.Id}", b.Cable.Name, b.LengthKm, b.Cable.AmpacityA)),
        .. model.Switches.Where(s => s.IsOperable).Select(s => new ProposedAsset(
            s.Kind == SwitchKind.CircuitBreaker ? AssetKind.CircuitBreaker : AssetKind.LoadBreakSwitch, s.Id, $"{(s.Kind == SwitchKind.CircuitBreaker ? "Prekidač" : "Rastavljač")} {s.Id}", "", null, null)),
    ];

    private static int FullYears(DateOnly from, DateOnly to) => Math.Max(0, to.Year - from.Year - (to.AddYears(from.Year - to.Year) < from ? 1 : 0));
}
