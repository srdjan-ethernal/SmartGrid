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
    /// <summary>The weakest equipment there, with the loading of the place now and an open order. Null when no age or rating is known.</summary>
    public AssetHealth? Health { get; init; }
    public int? Age => Assets.Max(a => a.Assessment.AgeYears);
}

/// <summary>
/// Where money for the network does the most: a list of places ranked by risk, with the minutes without supply that
/// their own faults cost. It does not know prices; that part is for the people who plan.
/// </summary>
public sealed record InvestmentPlan(DateOnly Today, DateTime From, int TotalCustomers, double Saidi, IReadOnlyList<InvestmentPlace> Places, string Network, OperatingMode Mode)
{
    /// <summary>Feeders where N-1 leaves somebody without supply until a repair, from the latest check of this network. Null when there is none.</summary>
    public IReadOnlyList<FeederContingency>? Weak { get; init; }
    public DateTime? WeakAt { get; init; }
    /// <summary>Outages above the feeders after which somebody waits for the repair, or something above is overloaded.</summary>
    public IReadOnlyList<SupplyContingency>? WeakSupply { get; init; }
    public string ModeName => ScadaAdministration.Name(Mode);
    public bool Real => Mode == OperatingMode.Live;

    /// <summary>The first so many places are summed up, as a plan for one year could hold.</summary>
    public const int Top = 20;

    public double TopSaidi => Places.Take(Top).Sum(p => p.Saidi);
    /// <summary>Part of the minutes without supply of the network that the top places caused.</summary>
    public double TopShare => Saidi > 0 ? TopSaidi / Saidi : 0;

    public static string Text(InvestmentProposal proposal) => proposal switch
    {
        InvestmentProposal.Replace => L("Zamena ili rekonstrukcija"),
        InvestmentProposal.Plan => L("Pregled i plan zamene"),
        _ => L("Praćenje"),
    };

    /// <param name="contingency">The latest N-1 check of this network, if there is one that is not old.</param>
    public static async Task<InvestmentPlan> CreateAsync(GridEngine engine, AssetReports assets, OutageReports outages, OperatingMode mode, ContingencyResult? contingency = null)
    {
        var flow = engine.Snapshot.Flow;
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
            var open = orders.TryGetValue(element.Id, out var order) ? order : (int?)null;
            var loading = element.Kind switch
            {
                ElementKind.Section when element.Index < flow.LoadingPercent.Length => flow.LoadingPercent[element.Index],
                ElementKind.Station when model.Substations.FirstOrDefault(x => x.Bus == element.Index) is { } sub && sub.Index < flow.SubstationLoadingPercent.Length
                    => flow.SubstationLoadingPercent[sub.Index],
                _ => (double?)null,
            };
            var health = here.Select(v => v.Assessment.Health).OfType<AssetHealth>().MinBy(h => h.Index) is { } weakest
                ? AssetRules.Adjust(weakest, double.IsFinite(loading ?? 0) ? loading : null, open is not null) : null;
            if (count == 0 && worst.Condition < AssetCondition.Poor && !(health?.Index < AssetHealth.Fair)) continue;
            var minutes = mine.Sum(x => report.Shares[x.Outage.Id].Figures.CustomerMinutes);
            var proposal = count >= RepeatedFault.ForReplacement || worst.Condition == AssetCondition.Critical || health?.Index < AssetHealth.Poor ? InvestmentProposal.Replace
                : count >= RepeatedFault.Repeated || worst.Condition == AssetCondition.Poor || health?.Index < AssetHealth.Fair ? InvestmentProposal.Plan : InvestmentProposal.Watch;
            places.Add(new(element, count, minutes, model.TotalCustomers > 0 ? minutes / years / model.TotalCustomers : 0, reached ?? 0, worst, here, proposal, open)
                { Health = health });
        }
        // Within the same risk, the equipment in the worst health first.
        var ranked = places.OrderByDescending(p => p.Assessment.Risk).ThenByDescending(p => p.Proposal).ThenBy(p => p.Health?.Index ?? 101).ThenByDescending(p => p.Saidi)
            .ThenByDescending(p => p.Customers).ThenBy(p => p.Element.Id, StringComparer.Ordinal).ToList();
        return new(today, from, model.TotalCustomers, report.Total.Saidi / years, ranked, SampleGrid.Shown(model.Name), mode)
        {
            Weak = contingency?.Feeders.Where(f => f.Lost > 0).ToList(),
            WeakAt = contingency?.From,
            WeakSupply = contingency?.Supply.Where(x => x.WaitCrew > 0 || x.Overloaded).ToList(),
        };
    }

    private static string AssetsText(InvestmentPlace p) => p.Assets.Count == 0 ? L("nije upisana") : string.Join(", ", p.Assets.Select(a => a.Asset.Code));

    public string Rule =>
        L($"Računaju se sopstveni kvarovi u poslednjih {AssetRules.FailureYears} godina (od {ShowDay(From)}): bez vremena, rastinja, životinja, trećih lica, greške u radu, više sile i planiranih radova. Kvar u mreži 0,4 kV pripada svojoj stanici. Rang je po riziku (stanje i broj potrošača), pa po predlogu, po indeksu stanja opreme (100 je kao nova; starost, ocena sa pregleda, kvarovi, opterećenje i otvoren nalog) i po minutima koji bi se izbegli. Oprema sa indeksom ispod 30 ide u zamenu, ispod 50 u plan zamene. SAIDI koji bi se izbegao je godišnji prosek minuta bez napona koje su ti kvarovi doneli prosečnom potrošaču mreže, uz pretpostavku da posle zamene ne bi bilo kvarova. Cene radova sistem ne zna.");

    public string Summary => Places.Count == 0
        ? L("Nijedno mesto nema sopstvenih kvarova ni opremu u lošem stanju.")
        : L($"Mesta na spisku: {Places.Count:N0}. Prvih {Math.Min(Top, Places.Count)} je za {AssetRules.FailureYears} godina izazvalo {TopShare:0%} minuta bez napona u mreži, godišnje {TopSaidi:0.00} od {Saidi:0.00} min SAIDI.");

    private static string[] Header => ["Rang", "Mesto", "Kvarova", "Minuta potrošača", "SAIDI godišnje (min)", "Potrošača", "Stanje", "Rizik", "Indeks stanja", "Oprema", "Starost (god.)", "Predlog", "Nalog"];

    private IEnumerable<object?[]> Rows() => Places.Select((p, i) => new object?[]
    {
        i + 1, p.Element.Name, p.Faults, Math.Round(p.CustomerMinutes), Math.Round(p.Saidi, 3), p.Customers, p.Assessment.Condition.Text(), p.Assessment.Risk.Text(),
        p.Health?.Index, AssetsText(p), p.Age, Text(p.Proposal), p.Order,
    });

    public byte[] Excel() => ExcelTables.Export(
        new("Plan ulaganja", Header, Rows()),
        new("N-1", ["Izvod", "Delova", "Kvarova posle kojih neko čeka popravku", "Najviše potrošača koji čekaju", "kW", "Najgori kvar"],
            (Weak ?? []).Select(f => new object?[] { f.Id, f.Sections, f.Lost, f.WorstCustomers, Math.Round(f.WorstKw), f.Worst })),
        new("Podaci", ["Podatak", "Vrednost"], [[L("Mreža"), Network], [L("Režim rada"), ModeName], [L("Dan u mreži"), Labels.Day(Today)], [L("Sažetak"), Summary], [L("Pravilo"), Rule]]));

    public byte[] Word()
    {
        var word = new WordDocument().Title(L("Plan ulaganja u mrežu"), $"{Network}, {Labels.Day(Today)}");
        if (!Real) word.Paragraph(L($"{ModeName.ToUpperInvariant()}: plan se ne odnosi na stvarnu mrežu."));
        word.Paragraph(Summary).Heading(L($"Prvih {Top} mesta")).Table(
            [L("Rang"), L("Mesto"), L("Kvarova"), L("SAIDI god. (min)"), L("Potrošača"), L("Stanje"), L("Rizik"), L("Predlog")],
            Places.Take(Top).Select((p, i) => new[]
            {
                (i + 1).ToString(), p.Element.Name, p.Faults.ToString(), p.Saidi.ToString("0.000"), p.Customers.ToString("N0"),
                p.Assessment.Condition.Text(), p.Assessment.Risk.Text(), Text(p.Proposal),
            }), 1, 4, 1, 2, 2, 2, 2, 3);
        return word.Paragraph(Places.Count > Top ? L($"Ceo spisak od {Places.Count:N0} mesta je u Excel datoteci.") : "").Paragraph(Rule).Save();
    }

    public string FileName(string extension) => $"Plan ulaganja {Today:yyyy-MM-dd}.{extension}";
}
