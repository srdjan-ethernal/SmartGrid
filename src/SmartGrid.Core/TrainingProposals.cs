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

    /// <summary>An exercise about one thing somebody is weak at, on a section that person has not had yet.</summary>
    /// <param name="had">Sections with a fault in the earlier exercises of this person.</param>
    /// <returns>Null when this network has no such fault.</returns>
    public static TrainingScenario? Aimed(GridModel model, DateOnly day, TrainingSkill skill, IReadOnlySet<string> had, CancellationToken cancel = default)
    {
        string Section(Candidate c) => model.Branches[c.Branch].Id;
        var found = Candidates(model, day.ToDateTime(new(10, 0)), cancel).Where(c => skill != TrainingSkill.Interlock || c.Closing.Count > 0).OrderBy(c => had.Contains(Section(c))).ThenByDescending(c => c.Restored).ToList();
        if (found.Count == 0) return null;
        var first = found[0];
        var second = found.FirstOrDefault(c => c.Feeder != first.Feeder);
        var name = L($"Vežba po meri: {TrainingNeeds.Text(skill)}");
        TrainingEvent Fault(double minute, Candidate c) => new(minute, TrainingEventKind.Fault, Section(c));
        TrainingScenario Make(string goal, TimeOnly at, int hours, double percent, bool advice, params TrainingEvent[] events) => new(name, goal, day.ToDateTime(at), hours * 60, percent, advice, events);
        var made = skill switch
        {
            TrainingSkill.Restore => Make(L("Sistem ne predlaže plan. Prvo odvoji kvar, pa vrati napon svima kojima može, najpre tamo gde je najviše potrošača."), new(17, 30), 6, 110, false, Fault(2, first)),
            TrainingSkill.React when second is not null => Make(L("Dva kvara jedan za drugim. Posle svakog uradi prvu radnju u roku od dva minuta, pa tek onda razrađuj plan."), new(9, 0), 6, 100, true, Fault(3, first), Fault(20, second)),
            TrainingSkill.React => Make(L("Prati šemu i odmah posle ispada uradi prvu radnju, u roku od dva minuta."), new(9, 0), 6, 100, true, Fault(3, first)),
            TrainingSkill.Interlock => Make(L("Jedan aparat neće poslušati komandu. Pre svakog uključenja proveri da li je kvar odvojen sa svih strana."), new(11, 0), 6, 100, false,
                new(0, TrainingEventKind.DriveFails, model.Switches[first.Closing[0]].Id), Fault(4, first)),
            TrainingSkill.Limits => Make(L("Večernji vrh, sve je već opterećeno. Pre prebacivanja pogledaj koliko će vodovi biti opterećeni, a teret podeli na više strana."), new(18, 30), 6, 120, false, Fault(5, first)),
            TrainingSkill.Bans => Make(L("Vraćanje napona je ovde lakši deo. Pre popravke postavi zabranu na svaki aparat oko kvara, a skini je tek kada je posao gotov."), new(10, 0), 8, 90, true, Fault(2, first)),
            _ => Calls(),
        };
        return made is not null && made.Problems(model).Count == 0 ? made : null;

        TrainingScenario? Calls()
        {
            var feeders = Topology.Trace(model, model.NormalState()).NodeFeeder;
            var lit = model.Buses.Where(b => !b.IsSource && b.Customers > 0 && feeders[b.Index] >= 0 && feeders[b.Index] != first.Feeder).Take(2).ToList();
            var dark = model.Buses.Where(b => !b.IsSource && b.Customers > 0 && feeders[b.Index] == first.Feeder).Take(2).ToList();
            if (lit.Count == 0 || dark.Count == 0) return null;
            return Make(L("Za svaku prijavu odluči da li je to već poznat prekid ili kvar kod samog potrošača. Pre odgovora pogledaj da li njegova stanica ima napon."), new(16, 0), 6, 100, true,
            [
                new(1, TrainingEventKind.Call, lit[0].Id, Text: L("Nema struje samo u našoj zgradi, ulična rasveta radi.")), Fault(4, first),
                .. dark.Select((b, i) => new TrainingEvent(5 + i, TrainingEventKind.Call, b.Id, Text: L("Cela ulica je ostala bez struje."))),
                new(8, TrainingEventKind.Call, lit[^1].Id, Text: L("Iskočio je osigurač, a komšije imaju struju.")),
            ]);
        }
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
