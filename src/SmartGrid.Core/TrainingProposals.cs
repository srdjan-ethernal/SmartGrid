namespace SmartGrid.Core;

/// <summary>Makes a few exercises for any network, so that nobody has to begin with an empty page.</summary>
public static class TrainingProposals
{
    private const int MaxTried = 8;

    /// <param name="Steps">Remote switches that the plan of the system would operate.</param>
    private sealed record Candidate(int Branch, int Feeder, int Restored, IReadOnlyList<int> Closing, IReadOnlyList<int> Steps);

    /// <param name="day">Date of the exercises.</param>
    public static IReadOnlyList<TrainingScenario> For(GridModel model, DateOnly day, CancellationToken cancel = default)
    {
        var found = Candidates(model, day.ToDateTime(new(10, 0)), cancel);
        var result = new List<TrainingScenario>();
        if (found.Count == 0) return result;
        string Section(Candidate c) => model.Branches[c.Branch].Id;

        var first = found[0];
        result.Add(new(L("Ispad izvoda pre podne"), L("Izoluj mesto kvara, vrati napon gde može, pa posle popravke vrati mrežu u osnovno stanje. Pre popravke postavi zabrane oko mesta rada."),
            day.ToDateTime(new(10, 0)), 6 * 60, 100, true, [new(2, TrainingEventKind.Fault, Section(first))]));

        result.Add(new(L("Ispad bez predloga sistema"), L("Isti posao, ali sistem ne predlaže plan. Redosled manipulacija biraš sam."),
            day.ToDateTime(new(13, 0)), 6 * 60, 100, false, [new(3, TrainingEventKind.Fault, Section(found[^1]))]));

        if (found.FirstOrDefault(c => c.Closing.Count > 0) is { } reserve)
            result.Add(new(L("Ispad uz otkaz opreme"), L("Ne ide sve po planu. Prati da li je svaka komanda izvršena."),
                day.ToDateTime(new(9, 0)), 6 * 60, 100, true,
                [new(0, TrainingEventKind.DriveFails, model.Switches[reserve.Closing[0]].Id), new(4, TrainingEventKind.Fault, Section(reserve))]));

        if (found.FirstOrDefault(c => c.Feeder != first.Feeder) is { } second)
        {
            result.Add(new(L("Nevreme u večernjem vrhu"), L("Opterećenje je povećano, a kvarova može da bude više. Odluči šta je hitnije."),
                day.ToDateTime(new(18, 30)), 8 * 60, 115, true,
                [new(2, TrainingEventKind.Fault, Section(second)), new(10, TrainingEventKind.Fault, Section(first))]));

            var dark = model.Branches[first.Branch].To;
            var feeders = Topology.Trace(model, model.NormalState()).NodeFeeder;
            var lit = model.Buses.FirstOrDefault(b => !b.IsSource && b.Customers > 0 && feeders[b.Index] == second.Feeder);
            if (lit is not null)
            {
                var events = new List<TrainingEvent>
                {
                    new(1, TrainingEventKind.Call, lit.Id, Text: L("Nema struje samo u našoj zgradi, ulična rasveta radi.")),
                    new(5, TrainingEventKind.Fault, Section(first)),
                    new(6, TrainingEventKind.Call, model.Buses[dark].IsSource ? lit.Id : model.Buses[dark].Id, Text: L("Cela ulica je ostala bez struje.")),
                };
                if (Linked(model, first) is { } station) events.Insert(0, new(0, TrainingEventKind.LinkLost, station));
                result.Add(new(L("Prijave i prekid veze"), L("Javljaju se potrošači, a jedna stanica ne odgovara. Za svaku prijavu odluči da li je prekid već poznat."),
                    day.ToDateTime(new(16, 0)), 6 * 60, 100, true, events));
            }
        }
        return [.. result.Where(s => s.Problems(model).Count == 0)];
    }

    /// <summary>A station the plan would have used, so that its silence matters.</summary>
    private static string? Linked(GridModel model, Candidate c) => c.Steps.Select(sw => model.Buses[model.Switches[sw].Bus]).FirstOrDefault(b => !b.IsSource)?.Id;

    /// <summary>Faults after which there is something to decide, the ones with most customers to save first.</summary>
    private static List<Candidate> Candidates(GridModel model, DateTime start, CancellationToken cancel)
    {
        var normal = Topology.Trace(model, model.NormalState());
        var sections = model.Branches.Where(b => !b.Coupler && normal.NodeFeeder[model.BranchNode(b.Index)] >= 0 && model.NormalPositions[b.SwitchFrom] && model.NormalPositions[b.SwitchTo])
            .GroupBy(b => normal.NodeFeeder[model.BranchNode(b.Index)]).OrderBy(g => g.Key)
            // Neither at the beginning, where everything goes off, nor at the end, where nothing is left to save.
            .Select(g => (Feeder: g.Key, Branch: g.ElementAt(g.Count() / 3).Index)).ToList();
        var stride = Math.Max(1, sections.Count / MaxTried);
        var result = new List<Candidate>();
        foreach (var (feeder, branch) in sections.Where((_, i) => i % stride == 0).Take(MaxTried))
        {
            cancel.ThrowIfCancellationRequested();
            var engine = new GridEngine(model, start, warmUp: false);
            engine.BeginTraining(advice: true, automatic: false, 1);
            if (!engine.InjectFault(branch, "Vežba").Ok || engine.Snapshot.Plan is not { } plan) continue;
            var remote = plan.Steps.Where(s => model.Switches[s.Switch].Remote).ToList();
            if (plan.CustomersOutBefore > plan.CustomersOutAfter)
                result.Add(new(branch, feeder, plan.CustomersOutBefore - plan.CustomersOutAfter, [.. remote.Where(s => s.Close).Select(s => s.Switch)], [.. remote.Select(s => s.Switch)]));
        }
        return [.. result.OrderByDescending(c => c.Restored)];
    }
}
