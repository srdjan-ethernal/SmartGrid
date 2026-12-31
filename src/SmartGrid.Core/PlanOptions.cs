namespace SmartGrid.Core;

public enum OptionResult { Chosen, Fits, Overloaded, LowVoltage, Unprotected, Banned, Held, Manual, NoSolution }

/// <summary>A reserve that a plan had, and what came of it.</summary>
/// <param name="Customers">Without supply on this side of the switch, once the fault is separated.</param>
/// <param name="Loading">In percent, and <paramref name="Voltage"/> per unit, if all of them were supplied over this switch alone. Zero when it was not calculated.</param>
/// <param name="Feeder">Which feeder would carry them.</param>
public sealed record PlanOption(int Switch, string Feeder, int Customers, OptionResult Result, double Loading = 0, double Voltage = 0);

/// <summary>
/// Answers the question that everybody asks before he approves a plan: why over there, and not over the other switch? Each reserve is
/// tried on its own with the same limits the plan was made with, so the answer is a calculation and not a guess.
/// </summary>
public static class PlanOptions
{
    /// <summary>Calculations spent on one plan.</summary>
    public const int Most = 8;

    /// <param name="closed">Positions before the plan.</param>
    public static IReadOnlyList<PlanOption> Find(GridModel model, PlanScope scope, SwitchingPlan plan, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, PlanLimits limits)
    {
        if (plan.Kind is not (PlanKind.Restoration or PlanKind.ManualRestoration)) return [];
        int[] Ends(int sw) => [model.Switches[sw].Bus, model.BranchNode(model.Switches[sw].Branch)];

        // The state in which the choice was made: the fault is separated, and nobody has been given supply back yet.
        var after = (bool[])closed.Clone();
        foreach (var step in plan.Steps) after[step.Switch] = step.Close;
        var fault = scope.Core.Where(faultNodes.Contains).ToList();
        var zone = fault.Count == 0 ? [] : Topology.Flood(model, after, fault);
        var state = (bool[])closed.Clone();
        var separated = plan.Steps.Where(s => !s.Close && Ends(s.Switch).Any(zone.Contains)).Select(s => s.Switch).ToList();
        foreach (var sw in separated) state[sw] = false;
        var topology = Topology.Trace(model, state, scope.Substations);

        var chosen = plan.Steps.Where(s => s.Close).Select(s => s.Switch).ToHashSet();
        var seen = new HashSet<int>(zone);
        List<PlanOption> found = [];
        foreach (var seed in scope.Core.Concat(separated.SelectMany(Ends)).Distinct())
        {
            if (topology.IsLive(seed) || seen.Contains(seed)) continue;
            var island = Topology.Flood(model, state, [seed]);
            seen.UnionWith(island);
            var customers = island.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers);
            if (customers == 0 || island.Overlaps(zone)) continue;
            foreach (var (sw, other) in Ties(island).OrderByDescending(t => chosen.Contains(t.Switch.Index)).ThenByDescending(t => t.Switch.Remote).ThenBy(t => t.Switch.Index))
            {
                if (found.Count >= Most) return found;
                var feeder = topology.NodeFeeder[other] is >= 0 and var f ? model.Feeders[f].Id : "";
                PlanOption Option(OptionResult result, double loading = 0, double voltage = 0) => new(sw.Index, feeder, customers, result, Finite(loading), Finite(voltage));
                if (chosen.Contains(sw.Index)) { found.Add(Option(OptionResult.Chosen, plan.MaxLoadingAfter, plan.MinVoltageAfter)); continue; }
                if (!sw.IsOperable) continue;
                if (tags[sw.Index] is not null) { found.Add(Option(OptionResult.Banned)); continue; }
                if (scope.Locked(other)) { found.Add(Option(OptionResult.Held)); continue; }
                var trial = (bool[])state.Clone();
                trial[sw.Index] = true;
                var check = limits.After(Topology.Trace(model, trial, scope.Substations), scope.Substations, [other], protect: true);
                found.Add(Option(!check.Converged ? OptionResult.NoSolution
                    : check.Loading > SwitchingPlanner.MaxLoadingPercent ? OptionResult.Overloaded
                    : check.Voltage < SwitchingPlanner.MinVoltagePu ? OptionResult.LowVoltage
                    : check.Unprotected > 1e-6 ? OptionResult.Unprotected
                    : !sw.Remote && plan.Kind == PlanKind.Restoration ? OptionResult.Manual
                    : OptionResult.Fits, check.Converged ? check.Loading : 0, check.Converged ? check.Voltage : 0));
            }
        }
        return found;

        IEnumerable<(Switch Switch, int Other)> Ties(HashSet<int> island) => island.SelectMany(node => model.SwitchesAt(node).Select(sw => (Switch: model.Switches[sw], Other: model.OtherNode(sw, node))))
            .Where(t => !state[t.Switch.Index] && !zone.Contains(t.Other) && topology.IsLive(t.Other) && SameVoltage(t.Switch)).DistinctBy(t => t.Switch.Index);

        bool SameVoltage(Switch s) => model.Kv(model.Branches[s.Branch].From) == model.Kv(model.Branches[s.Branch].To);
    }

    private static double Finite(double value) => double.IsFinite(value) ? Math.Round(value, 4) : 0;
}

/// <summary>A plan in sentences, so that it can be judged without reading the steps first.</summary>
public static class PlanWords
{
    /// <summary>From here on it is said that there is little room left.</summary>
    private const double Tight = 90;

    /// <summary>What the plan does and what it costs, one sentence each.</summary>
    public static IReadOnlyList<string> Why(SwitchingPlan plan, GridModel model)
    {
        if (plan.Kind is not (PlanKind.Restoration or PlanKind.ManualRestoration)) return [];
        List<string> text = [];
        var back = plan.CustomersOutBefore - plan.CustomersOutAfter;
        var minutes = Math.Max(1, plan.Steps.Aggregate(TimeSpan.Zero, (t, s) => t + s.Delay).TotalMinutes);
        text.Add(back <= 0 ? L($"Plan ne vraća nikoga na mrežu, samo odvaja mesto kvara.")
            : plan.CustomersOutAfter == 0 ? L($"Svih {plan.CustomersOutBefore:N0} potrošača dobija napon za oko {minutes:0} min, pre popravke.")
            : L($"Od {plan.CustomersOutBefore:N0} potrošača bez napona, {back:N0} ga dobija za oko {minutes:0} min, a {plan.CustomersOutAfter:N0} čeka popravku."));
        var over = plan.Options.Where(o => o.Result == OptionResult.Chosen).ToList();
        if (over.Count > 0)
            text.Add(L($"Napon stiže preko {string.Join(", ", over.Select(o => o.Feeder == "" ? model.Switches[o.Switch].Id : L($"{model.Switches[o.Switch].Id} sa izvoda {o.Feeder}")))}.")
                + (plan.MaxLoadingAfter >= Tight ? " " + L($"Pazi: najveće opterećenje posle toga je {plan.MaxLoadingAfter:0}%, malo ispod granice.") : ""));
        if (plan.CustomersInterrupted > 0) text.Add(L($"Usput {plan.CustomersInterrupted:N0} potrošača koji sada imaju napon ostaje bez njega na kratko."));
        var manual = plan.Steps.Where(s => !model.Switches[s.Switch].Remote).Select(s => model.Switches[s.Switch].Id).ToList();
        if (manual.Count > 0) text.Add(L($"Ekipa mora da ode do: {string.Join(", ", manual)}."));
        return text;
    }

    /// <summary>What else was tried, and why it was left out.</summary>
    public static IReadOnlyList<string> Others(SwitchingPlan plan, GridModel model) => [.. plan.Options.Where(o => o.Result != OptionResult.Chosen).Select(o =>
    {
        var name = o.Feeder == "" ? model.Switches[o.Switch].Id : L($"{model.Switches[o.Switch].Id} (izvod {o.Feeder})");
        var kv = o.Voltage * model.Kv(model.Switches[o.Switch].Bus);
        return o.Result switch
        {
            OptionResult.Overloaded => L($"{name}: bio bi opterećen {o.Loading:0}%."),
            OptionResult.LowVoltage => L($"{name}: napon bi pao na {kv:0.00} kV."),
            OptionResult.Unprotected => L($"{name}: zaštita ne bi pouzdano videla sledeći kvar."),
            OptionResult.Banned => L($"{name}: na njemu je zabrana."),
            OptionResult.Held => L($"{name}: na taj izvod već računa drugi plan."),
            OptionResult.Manual => L($"{name}: moglo bi (opterećenje {o.Loading:0}%), ali mora ekipa da ode do njega."),
            OptionResult.Fits => L($"{name}: moglo bi i tako, uz opterećenje {o.Loading:0}%."),
            _ => L($"{name}: proračun nema rešenje, mreža to ne bi izdržala."),
        };
    })];
}
