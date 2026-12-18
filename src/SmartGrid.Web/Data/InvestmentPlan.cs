using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

public enum InvestmentProposal { Watch, Plan, Replace }

/// <summary>A section or a station that is worth money: its faults, its equipment, and what fixing it would give.</summary>
/// <param name="Faults">Own faults in the last <see cref="AssetRules.FailureYears"/> years: no weather, no third parties, no planned works.</param>
/// <param name="CustomerMinutes">Of those faults together.</param>
/// <param name="Saidi">Minutes a year an average customer of the network would not lose if these faults stopped.</param>
/// <param name="Assessment">The worst of the equipment there and of the faults alone.</param>
/// <param name="Assets">Equipment in service at the place.</param>
public sealed record InvestmentPlace(GridElement Element, int Faults, double CustomerMinutes, double Saidi, int Customers,
    AssetAssessment Assessment, IReadOnlyList<AssetView> Assets, InvestmentProposal Proposal, int? Order)
{
    public int? Age => Assets.Max(a => a.Assessment.AgeYears);
}

/// <summary>
/// Where money for the network does the most: a list of places ranked by risk, with the minutes without supply that
/// their own faults cost. It does not know prices; that part is for the people who plan.
/// </summary>
public sealed record InvestmentPlan(DateOnly Today, DateTime From, int TotalCustomers, double Saidi, IReadOnlyList<InvestmentPlace> Places, string Network, OperatingMode Mode)
{
    public string ModeName => ScadaAdministration.Name(Mode);
    public bool Real => Mode == OperatingMode.Live;

    /// <summary>The first so many places are summed up, as a plan for one year could hold.</summary>
    public const int Top = 20;

    public double TopSaidi => Places.Take(Top).Sum(p => p.Saidi);
    /// <summary>Part of the minutes without supply of the network that the top places caused.</summary>
    public double TopShare => Saidi > 0 ? TopSaidi / Saidi : 0;

    public static string Text(InvestmentProposal proposal) => proposal switch
    {
        InvestmentProposal.Replace => "Zamena ili rekonstrukcija",
        InvestmentProposal.Plan => "Pregled i plan zamene",
        _ => "Praćenje",
    };

    public static async Task<InvestmentPlan> CreateAsync(GridEngine engine, AssetReports assets, OutageReports outages, OperatingMode mode)
    {
        var (model, now) = (engine.Model, engine.Snapshot.Time);
        var today = AssetReports.Today(engine);
        var (from, to) = (today.AddYears(-AssetRules.FailureYears).ToDateTime(default), today.AddDays(1).ToDateTime(default));
        var report = await outages.ComputeAsync(engine.Scope, model.TotalCustomers, from, to, now);
        var book = await assets.ReadAsync(engine);
        var orders = await assets.OpenOrdersByElementAsync(engine.Scope);
        var customers = AssetRules.CustomersThrough(model);

        var faults = report.Outages.Where(AssetReports.IsOwnFailure)
            .Select(o => (Outage: o, Element: GridElement.Find(model, o.Section ?? o.Stations.OrderBy(s => s.Position).Select(s => s.Station).FirstOrDefault())))
            .Where(x => x.Element is { Kind: not ElementKind.Switch })
            .ToLookup(x => x.Element!.Id, StringComparer.OrdinalIgnoreCase);
        var equipment = book.Assets.Where(v => v.Asset.Status == AssetStatus.InService && v.Asset.Element != "").ToLookup(v => v.Asset.Element, StringComparer.OrdinalIgnoreCase);
        var years = (double)AssetRules.FailureYears;

        var places = new List<InvestmentPlace>();
        foreach (var id in faults.Select(g => g.Key).Concat(equipment.Select(g => g.Key)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (GridElement.Find(model, id) is not { Kind: not ElementKind.Switch } element) continue;
            var mine = faults[id].ToList();
            var here = equipment[id].ToList();
            var count = mine.Count;
            var reached = customers.TryGetValue(element.Id, out var c) ? c : (int?)null;
            var fromFaults = AssetRules.Assess(new(null, null, null, null, null, count, reached), today);
            var worst = here.Select(v => v.Assessment).Append(fromFaults).OrderByDescending(a => a.Risk).ThenByDescending(a => a.Condition).First();
            if (count == 0 && worst.Condition < AssetCondition.Poor) continue;
            var minutes = mine.Sum(x => report.Shares[x.Outage.Id].Figures.CustomerMinutes);
            var proposal = count >= RepeatedFault.ForReplacement || worst.Condition == AssetCondition.Critical ? InvestmentProposal.Replace
                : count >= RepeatedFault.Repeated || worst.Condition == AssetCondition.Poor ? InvestmentProposal.Plan : InvestmentProposal.Watch;
            places.Add(new(element, count, minutes, model.TotalCustomers > 0 ? minutes / years / model.TotalCustomers : 0, reached ?? 0, worst, here, proposal,
                orders.TryGetValue(element.Id, out var order) ? order : null));
        }
        var ranked = places.OrderByDescending(p => p.Assessment.Risk).ThenByDescending(p => p.Proposal).ThenByDescending(p => p.Saidi)
            .ThenByDescending(p => p.Customers).ThenBy(p => p.Element.Id, StringComparer.Ordinal).ToList();
        return new(today, from, model.TotalCustomers, report.Total.Saidi / years, ranked, model.Name, mode);
    }

    private static string AssetsText(InvestmentPlace p) => p.Assets.Count == 0 ? "nije upisana" : string.Join(", ", p.Assets.Select(a => a.Asset.Code));

    public string Rule =>
        $"Računaju se sopstveni kvarovi u poslednjih {AssetRules.FailureYears} godina (od {From:dd.MM.yyyy.}): bez vremena, rastinja, životinja, trećih lica, "
        + "greške u radu, više sile i planiranih radova. Kvar u mreži 0,4 kV pripada svojoj stanici. Rang je po riziku (stanje i broj potrošača), "
        + "pa po predlogu i po minutima koji bi se izbegli. SAIDI koji bi se izbegao je godišnji prosek minuta bez napona koje su ti kvarovi "
        + "doneli prosečnom potrošaču mreže, uz pretpostavku da posle zamene ne bi bilo kvarova. Cene radova sistem ne zna.";

    public string Summary => Places.Count == 0
        ? "Nijedno mesto nema sopstvenih kvarova ni opremu u lošem stanju."
        : $"Mesta na spisku: {Places.Count:N0}. Prvih {Math.Min(Top, Places.Count)} je za {AssetRules.FailureYears} godina izazvalo {TopShare:0%} minuta bez napona u mreži, "
          + $"godišnje {TopSaidi:0.00} od {Saidi:0.00} min SAIDI.";

    private static string[] Header => ["Rang", "Mesto", "Kvarova", "Minuta potrošača", "SAIDI godišnje (min)", "Potrošača", "Stanje", "Rizik", "Oprema", "Starost (god.)", "Predlog", "Nalog"];

    private IEnumerable<object?[]> Rows() => Places.Select((p, i) => new object?[]
    {
        i + 1, p.Element.Name, p.Faults, Math.Round(p.CustomerMinutes), Math.Round(p.Saidi, 3), p.Customers, p.Assessment.Condition.Text(), p.Assessment.Risk.Text(),
        AssetsText(p), p.Age, Text(p.Proposal), p.Order,
    });

    public byte[] Excel() => ExcelTables.Export(
        new("Plan ulaganja", Header, Rows()),
        new("Podaci", ["Podatak", "Vrednost"], [["Mreža", Network], ["Režim rada", ModeName], ["Dan u mreži", Labels.Day(Today)], ["Sažetak", Summary], ["Pravilo", Rule]]));

    public byte[] Word()
    {
        var word = new WordDocument().Title("Plan ulaganja u mrežu", $"{Network}, {Labels.Day(Today)}");
        if (!Real) word.Paragraph($"{ModeName.ToUpperInvariant()}: plan se ne odnosi na stvarnu mrežu.");
        word.Paragraph(Summary).Heading($"Prvih {Top} mesta").Table(
            ["Rang", "Mesto", "Kvarova", "SAIDI god. (min)", "Potrošača", "Stanje", "Rizik", "Predlog"],
            Places.Take(Top).Select((p, i) => new[]
            {
                (i + 1).ToString(), p.Element.Name, p.Faults.ToString(), p.Saidi.ToString("0.000"), p.Customers.ToString("N0"),
                p.Assessment.Condition.Text(), p.Assessment.Risk.Text(), Text(p.Proposal),
            }), 1, 4, 1, 2, 2, 2, 2, 3);
        return word.Paragraph(Places.Count > Top ? $"Ceo spisak od {Places.Count:N0} mesta je u Excel datoteci." : "").Paragraph(Rule).Save();
    }

    public string FileName(string extension) => $"Plan ulaganja {Today:yyyy-MM-dd}.{extension}";
}
