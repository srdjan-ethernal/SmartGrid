namespace SmartGrid.Core;

// Planned works. A plan that switches a place of work off is made twice: days before, for the state expected then,
// and once more from the real state when the work is about to begin.
public sealed partial class GridEngine
{
    /// <summary>Ends the refusal of an extension that the dispatcher may still confirm.</summary>
    public static string ConfirmExtension => L("Potvrdi da ipak produžavaš.");

    /// <summary>There is nothing to switch, only the bans are missing.</summary>
    public static string AlreadySeparated => L("Mesto rada je već odvojeno od mreže");

    /// <summary>The sun and the usual demand repeat every day. The outlook itself looks further where it can.</summary>
    private static readonly TimeSpan LongestForecast = TimeSpan.FromHours(24);

    /// <summary>The bans of the job are still there, so what was switched for it must stay as it is.</summary>
    private bool IsWorkOpen(SwitchingPlan plan) => plan is { Kind: PlanKind.Isolation, Status: PlanStatus.Completed, Work: { } work } && _tagOrders.Contains(work.Order);

    /// <summary>The order whose work needs these switches out of their normal position, or null.</summary>
    private int? WorkIn(Deviation d) =>
        _plans.Find(p => IsWorkOpen(p) && p.Steps.Any(s => d.Switches.Contains(s.Switch)))?.Work!.Order;

    private static TimeSpan Horizon(TimeSpan length) => length < RestorationHorizon ? RestorationHorizon : length;

    /// <summary>
    /// What has to be switched for a job in the future, when the network is in its normal state except for the other
    /// jobs planned for that time. Nothing in the engine changes.
    /// </summary>
    /// <param name="others">Planned works whose time overlaps with this one.</param>
    /// <param name="quick">For comparing many times with each other.</param>
    public (WorkProgram? Program, string? Problem) PlanWork(GridElement element, DateTime from, DateTime to, IReadOnlyList<WorkProgram> others, bool quick = false)
    {
        GridModel planning;
        int[] taps;
        bool[] manual;
        double[]? targets;
        DemandOutlook demand;
        Topology normal;
        int[]? supplyTaps;
        lock (_gate)
        {
            (planning, taps, manual, targets) = (_plannerModel, (int[])_taps.Clone(), (bool[])_tapManual.Clone(), VoltageTargets());
            (demand, normal) = (Outlook(), _normal ??= Topology.Trace(Model, Model.NormalState()));
            supplyTaps = Model.Supply is null ? null : (int[])_supplyTaps.Clone();
        }
        var supplyClosed = Model.Supply?.NormalState();
        var available = supplyClosed is null ? null : SupplyTopology.Trace(Model.Supply!, supplyClosed).Available(Model);
        if (available?.All(a => a) == true) available = null;
        var sources = available is null ? null : Enumerable.Range(0, available.Length).Where(s => available[s]).ToArray();

        var (closed, tags) = (Model.NormalState(), new string?[Model.Switches.Count]);
        var index = Model.Switches.ToDictionary(s => s.Id, s => s.Index, StringComparer.OrdinalIgnoreCase);
        foreach (var other in others.OrderBy(o => o.From))
        {
            var text = L($"planirani rad na {other.Element}, {ShowShortTime(other.From)}");
            foreach (var step in other.Steps)
                if (index.TryGetValue(step.Switch, out var sw)) (closed[sw], tags[sw]) = (step.Close, text);
            foreach (var ban in other.Bans)
                if (index.TryGetValue(ban, out var sw)) tags[sw] = text;
        }
        var conditions = new PlanConditions(demand.Peak(from, to - from), taps, manual, targets, supplyClosed, supplyTaps);
        var result = WorkPlanner.Plan(planning, element, new(element.Id, 0, "", to), closed, tags, new HashSet<int>(), conditions, sources, available,
            _ => false, 0, from, quick ? SwitchingPlanner.QuickSearch : SwitchingPlanner.ThoroughSearch);
        // For comparing many times with each other only the switching matters.
        if (result.Plan is not null && !quick)
            result = result with { Plan = WithBasis(planning, WithProtection(planning, WithProduction(planning, result.Plan, closed, conditions,
                new(from, to - from > LongestForecast ? LongestForecast : to - from, [.. Model.Plants.Select(_ => 100.0)], demand)), closed, result.Limits!), demand, normal) };
        return result.Plan is { } plan
            ? (WorkPlanner.Describe(planning, element, plan, closed, tags, conditions, sources, result.Before!, from, to, demand), null) : (null, result.Problem);
    }

    /// <summary>Calculated from the present state, which holds also the ends of the plans that are running now.</summary>
    private (WorkPlanner.Result Result, bool[] Closed, string?[] Bans, PlanConditions Conditions) IsolationNow(GridElement element, WorkPlace place, int id)
    {
        var closed = (bool[])_closed.Clone();
        foreach (var plan in _plans.Where(p => p.Status == PlanStatus.Executing))
            foreach (var step in plan.Steps.Where(s => s.Status == StepStatus.Pending)) closed[step.Switch] = step.Close;
        var bans = (string?[])PlannerBans().Clone();
        for (var sw = 0; sw < bans.Length; sw++)
            if (_tagOrders[sw] == place.Order && _tags[sw] is not null) bans[sw] = null;
        var conditions = Conditions(Horizon(place.Until - _now));
        var result = WorkPlanner.Plan(_plannerModel, element, place, closed, bans, FaultNodes(), conditions, _sources, _available,
            n => _holder[n] != 0, id, _now, SwitchingPlanner.QuickSearch);
        if (result.Plan is { } found)
        {
            var production = Production(_now, Horizon(place.Until - _now) is var length && length > LongestForecast ? LongestForecast : length);
            result = result with { Plan = WithBasis(Model, WithProtection(Model, WithProduction(Model, found, closed, conditions, production), closed, result.Limits!),
                production.Demand, _normal ??= Topology.Trace(Model, Model.NormalState())) };
        }
        return (result, closed, bans, conditions);
    }

    /// <summary>Proposes to switch the place of work off now. The proposal is approved and carried out like any other plan.</summary>
    /// <param name="review">Sees what would be done and may refuse it with a reason.</param>
    public CommandResult RequestIsolation(GridElement element, WorkPlace place, Func<WorkProgram, string?> review, string user) => Command(() =>
    {
        if (_training is { Advice: false }) return new(false, NoAdvice);
        if (_plans.Any(p => p.Status == PlanStatus.Executing && p.Work?.Order == place.Order)) return new(false, L("Isključenje za ovaj nalog se već izvršava"));
        var feeders = element.Nodes(Model).SelectMany(FeedersOf).ToHashSet();
        if (Undecided().Any(sw => Ends(sw).SelectMany(FeedersOf).Any(feeders.Contains)))
            return new(false, L("Na tom izvodu je upravo došlo do ispada. Sačekaj da se zna da li je kvar trajan."));
        var (result, closed, bans, conditions) = IsolationNow(element, place, _nextId++);
        if (result.Plan is not { } plan) return new(false, result.Problem!);
        if (review(WorkPlanner.Describe(_plannerModel, element, plan, closed, bans, conditions, _sources, result.Before!, _now, place.Until, Outlook())) is { } refusal)
            return new(false, refusal);
        foreach (var old in _plans.Where(p => p.Status == PlanStatus.Proposed && p.Work?.Order == place.Order).ToList()) EndPlan(old, PlanStatus.Dismissed);
        DismissProposals(plan.Core.ToHashSet());
        StorePlan(plan with { Place = PlaceOf(plan) });
        Log(user, L($"Pripremljeno isključenje za nalog {place.Order}, {element.Name}: {plan.Steps.Count} manipulacija"), Severity.Info);
        return new(true, L("Isključenje je pripremljeno. Pregledaj korake i odobri ih."));
    });

    private CommandResult ApproveIsolation(SwitchingPlan plan, string user)
    {
        var fresh = plan.Work is { } work && GridElement.Find(Model, work.Element) is { } element ? IsolationNow(element, work, plan.Id) : default;
        if (fresh.Result is { Plan: { } now, Scope: { } scope, Limits: { } limits }
            && SwitchingPlanner.StillValid(Model, scope, fresh.Closed, fresh.Bans, FaultNodes(), limits, plan, now))
        {
            if (CannotStart(plan) is { } reason) return new(false, reason);
            Log(user, L($"Isključenje za nalog {plan.Work!.Order} odobreno{At(plan)}"), Severity.Info);
            Execute(plan with { Production = now.Production, Protection = now.Protection });
            return new(true, L("Isključenje se izvršava"));
        }
        EndPlan(plan, PlanStatus.Dismissed);
        Log(Flisr, L($"Stanje mreže se promenilo, isključenje za nalog {plan.Work?.Order} mora ponovo da se pripremi"), Severity.Warning);
        return new(false, L($"Stanje mreže se promenilo. Ponovo pripremi isključenje. {fresh.Result?.Problem}").Trim());
    }

    /// <summary>The place of work is separated. The bans come at once, before anything else can close a switch around it.</summary>
    private void SecureWork(SwitchingPlan plan)
    {
        if (plan.Work is not { } work || GridElement.Find(Model, work.Element) is not { } element) return;
        if (Ban(element.Boundary(Model), work.Order, work.Ban, Flisr) is { Ok: false } refused)
            Log(Flisr, L($"Zabrane za nalog {work.Order} nisu postavljene: {refused.Message}"), Severity.Critical);
    }

    /// <summary>Call after the bans of these works have been lifted.</summary>
    private void AskReturn(IReadOnlyList<SwitchingPlan> works)
    {
        var moved = works.SelectMany(p => p.Steps).Select(s => s.Switch).ToHashSet();
        foreach (var d in Deviations().Where(d => d.Switches.Any(moved.Contains))) Ask(PlanKind.ReturnToNormal, CoreOf(d)[0], execute: false);
        CalculatePlans();
    }

    /// <summary>The job takes longer. Checks whether the network can stay as it is until then.</summary>
    /// <param name="accept">The dispatcher knows that the limits will be exceeded. People at work are not put under voltage because of it.</param>
    public CommandResult ExtendWork(int order, DateTime until, bool accept, string user) => Command(() =>
    {
        if (_plans.FindLast(p => IsWorkOpen(p) && p.Work!.Order == order) is not { } plan) return new(true, L("Rad je produžen"));
        var limits = new PlanLimits(Model, _topology, Conditions(Horizon(until - _now)));
        var worst = SwitchingPlanner.AffectedLimits(Model, _topology, plan.Substations, plan.Steps, limits);
        var fits = worst.Converged && worst.Loading <= SwitchingPlanner.MaxLoadingPercent && worst.Voltage >= SwitchingPlanner.MinVoltagePu && worst.Unprotected == 0;
        if (!fits && !accept)
            return new(false, worst.Converged
                ? L($"Do tada bi opterećenje dostiglo {worst.Loading:0} %, a najniži napon {worst.Voltage * 100:0.0} %{(worst.Unprotected > 0 ? L(", a podešenje zaštite više ne bi odgovaralo") : "")}.") + " " + ConfirmExtension
                : L("Do tada bi rezervni pravac bio preopterećen.") + " " + ConfirmExtension);
        StorePlan(plan with { Work = plan.Work! with { Until = until } });
        Log(user, L($"Rad po nalogu {order} produžen do {ShowShortTime(until)}{(fits ? "" : L(", iznad dozvoljenih granica"))}"), fits ? Severity.Info : Severity.Warning);
        return new(true, fits ? L("Rad je produžen. Opterećenje i napon ostaju u granicama.") : L("Rad je produžen. Prati opterećenje rezervnog pravca."));
    });
}
