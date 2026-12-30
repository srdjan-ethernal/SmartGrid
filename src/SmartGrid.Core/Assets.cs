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
public sealed record AssetAssessment(AssetCondition Condition, AssetImpact Impact, AssetRisk Risk, int? Customers, int? AgeYears, int? EndOfLife, IReadOnlyList<string> Reasons)
{
    /// <summary>From the facts alone, without the loading and the open orders. Null when neither the age nor a recent rating is known.</summary>
    public AssetHealth? Health { get; init; }
}

/// <summary>A number for ranking: 100 is as new, 0 is at its end. The parts say how much each fact took away.</summary>
public sealed record AssetHealth(int Index, IReadOnlyList<string> Parts)
{
    public const int Good = 70, Fair = 50, Poor = 30;

    public string Text => Index >= Good ? L("dobro") : Index >= Fair ? L("zadovoljava") : Index >= Poor ? L("loše") : L("kritično");
}

/// <summary>An asset that follows from the network itself. Only what the network really says is filled in.</summary>
public sealed record ProposedAsset(AssetKind Kind, string Element, string Name, string Type, double? LengthKm, double? RatedValue);

public static class AssetNames
{
    public static string Text(this AssetKind kind) => kind switch
    {
        AssetKind.Cable => L("Kabl"),
        AssetKind.OverheadLine => L("Nadzemni vod"),
        AssetKind.CircuitBreaker => L("Prekidač"),
        AssetKind.LoadBreakSwitch => L("Rastavljač snage"),
        AssetKind.PowerTransformer => L("Energetski transformator"),
        AssetKind.DistributionTransformer => L("Distributivni transformator"),
        AssetKind.Station => L("Stanica"),
        AssetKind.Protection => L("Zaštita"),
        AssetKind.RemoteUnit => L("Daljinska stanica"),
        _ => L("Ostalo"),
    };

    public static string Text(this AssetStatus status) => status switch
    {
        AssetStatus.InService => L("U pogonu"),
        AssetStatus.Reserve => L("Rezerva"),
        AssetStatus.OutOfService => L("Van pogona"),
        _ => L("Rashodovano"),
    };

    public static string Text(this AssetCondition condition) => condition switch
    {
        AssetCondition.Good => L("Dobro"),
        AssetCondition.Fair => L("Zadovoljava"),
        AssetCondition.Poor => L("Loše"),
        AssetCondition.Critical => L("Kritično"),
        _ => L("Nije poznato"),
    };

    public static string Text(this AssetRisk risk) => risk switch
    {
        AssetRisk.Low => L("Nizak"),
        AssetRisk.Medium => L("Srednji"),
        AssetRisk.High => L("Visok"),
        AssetRisk.VeryHigh => L("Vrlo visok"),
        _ => L("Nije poznat"),
    };

    /// <summary>What the rated value of this kind means, or null when it has none.</summary>
    public static string? RatedValue(this AssetKind kind) => kind switch
    {
        AssetKind.PowerTransformer or AssetKind.DistributionTransformer => L("Naznačena snaga (kVA)"),
        AssetKind.Cable or AssetKind.OverheadLine or AssetKind.CircuitBreaker or AssetKind.LoadBreakSwitch => L("Naznačena struja (A)"),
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
                Found(rating switch { >= 4 => AssetCondition.Good, 3 => AssetCondition.Fair, 2 => AssetCondition.Poor, _ => AssetCondition.Critical }, L($"Ocena {rating} na pregledu {ShowDay(on)}"));
            else
                reasons.Add(L($"Ocena {rating} je iz {on.Year}. godine i više se ne računa"));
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
                L($"Starost {years} od očekivanih {life} godina{(used >= 1 && rated ? L(", ali je skoro pregledano") : "")}"));
        }
        else if (age is null) reasons.Add(L("Starost nije poznata"));

        if (facts.Failures > 0)
            Found(facts.Failures switch { 1 => AssetCondition.Fair, 2 => AssetCondition.Poor, _ => AssetCondition.Critical }, L($"Kvarova u poslednjih {FailureYears} godina: {facts.Failures}"));

        var impact = facts.Customers switch { null => AssetImpact.Unknown, < MediumImpact => AssetImpact.Small, < LargeImpact => AssetImpact.Medium, _ => AssetImpact.Large };
        return new(condition, impact, Risk(condition, impact), facts.Customers, age, end, reasons) { Health = Health(facts, today) };
    }

    /// <summary>Loading beyond this ages cables and transformers faster.</summary>
    public const double AgeingLoading = 80;

    /// <summary>
    /// Health index. The age against the expected life gives the start, a recent rating from an inspection counts more than the
    /// calendar, and every fault, a high loading and an open repair take points away.
    /// </summary>
    /// <param name="loadingPercent">Loading of the place now, when it has one.</param>
    /// <param name="openRepair">A defect found at an inspection, or a fault, waits for a repair.</param>
    public static AssetHealth? Health(AssetFacts facts, DateOnly today, double? loadingPercent = null, bool openRepair = false)
    {
        var parts = new List<string>();
        double? fromAge = null, fromRating = null;
        int? age = facts.InstalledOn is { } installed ? FullYears(installed, today) : facts.YearMade is { } made ? today.Year - made : null;
        if (age is { } years && facts.LifeYears is { } life and > 0)
        {
            var used = (double)years / life;
            fromAge = used <= 1 ? 100 - 70 * used : Math.Max(0, 30 - 40 * (used - 1));
            parts.Add(L($"starost {years} od {life} godina: {fromAge:0}"));
        }
        if (facts is { Rating: { } rating, RatedOn: { } on } && on.AddYears(RatingYears) >= today)
        {
            fromRating = rating switch { >= 5 => 100, 4 => 80, 3 => 55, 2 => 30, _ => 10 };
            parts.Add(L($"ocena {rating} na pregledu: {fromRating:0}"));
        }
        if (fromAge is null && fromRating is null) return null;
        var index = fromRating is { } r ? fromAge is { } a ? 0.6 * r + 0.4 * a : r : fromAge!.Value;
        if (facts.Failures > 0)
        {
            index -= 12 * facts.Failures;
            parts.Add(L($"kvarova {facts.Failures}: −{12 * facts.Failures}"));
        }
        return Adjust(new((int)Math.Round(Math.Clamp(index, 0, 100), MidpointRounding.AwayFromZero), parts), loadingPercent, openRepair);
    }

    /// <summary>What the network and the open orders add to an index from the facts.</summary>
    public static AssetHealth Adjust(AssetHealth health, double? loadingPercent, bool openRepair)
    {
        var (index, parts) = ((double)health.Index, health.Parts.ToList());
        if (loadingPercent is { } loading && loading > AgeingLoading)
        {
            var minus = Math.Min(20, (loading - AgeingLoading) / 2);
            index -= minus;
            parts.Add(L($"opterećenje {loading:0}%: −{minus:0}"));
        }
        if (openRepair)
        {
            index -= 10;
            parts.Add(L("čeka popravku: −10"));
        }
        return new((int)Math.Round(Math.Clamp(index, 0, 100), MidpointRounding.AwayFromZero), parts);
    }

    /// <summary>What a temperature sensor says about the insulation of a transformer.</summary>
    /// <param name="factor">Ageing compared to normal, over <paramref name="hours"/> of measuring.</param>
    public static AssetHealth Ageing(AssetHealth health, double factor, double hours)
    {
        if (hours < TransformerAgeing.LeastHours) return health;
        var minus = TransformerAgeing.Points(factor);
        var parts = health.Parts.Append(L($"starenje izolacije {TransformerAgeing.Text(factor)} po senzoru ({hours:0} h): {(minus > 0 ? $"−{minus}" : L("u redu"))}")).ToList();
        return new((int)Math.Clamp(health.Index - minus, 0, 100), parts);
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
        .. model.Substations.Select(s => new ProposedAsset(AssetKind.PowerTransformer, model.Buses[s.Bus].Id, $"{L("Transformator")} {s.Name}", "", null, s.RatedMva * 1000)),
        .. model.Buses.Where(b => !b.IsSource).Select(b => new ProposedAsset(AssetKind.Station, b.Id, $"TS {b.Id} {b.Name}".Trim(), "", null, null)),
        // Whether it is a cable or an overhead line is not known for sure, people can correct it.
        .. model.Branches.Select(b => new ProposedAsset(AssetKind.Cable, b.Id, $"{L("Vod")} {b.Id}", b.Cable.Name, b.LengthKm, b.Cable.AmpacityA)),
        .. model.Switches.Where(s => s.IsOperable).Select(s => new ProposedAsset(
            s.Kind == SwitchKind.CircuitBreaker ? AssetKind.CircuitBreaker : AssetKind.LoadBreakSwitch, s.Id, $"{(s.Kind == SwitchKind.CircuitBreaker ? L("Prekidač") : L("Rastavljač"))} {s.Id}", "", null, null)),
    ];

    private static int FullYears(DateOnly from, DateOnly to) => Math.Max(0, to.Year - from.Year - (to.AddYears(from.Year - to.Year) < from ? 1 : 0));
}
