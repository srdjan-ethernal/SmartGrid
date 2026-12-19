using System.Numerics;

namespace SmartGrid.Core;

/// <summary>What to do with the settings groups of one relay in the present switching state.</summary>
/// <param name="Active">1 or 2.</param>
/// <param name="Wanted">The group that fits the present state, the active one when neither fits or the breaker is without supply.</param>
/// <param name="Now1">The breaker with the first group, null without supply.</param>
/// <param name="Reason">Why, in a sentence for the dispatcher.</param>
public sealed record GroupAdvice(int Switch, string Id, string Feeder, int Active, int Wanted, Protection Group1, Protection Group2, BreakerCheck? Now1, BreakerCheck? Now2,
    bool NeitherFits, string Reason)
{
    public bool Change => Wanted != Active;
}

// Relays that have a second settings group, usually for the feeder supplied from its reserve. The system says which group
// fits the present switching state. In a simulation it may also switch them; with equipment the dispatcher switches the
// group at the relay and records it here.
public sealed partial class GridEngine
{
    private readonly HashSet<int> _group2 = [];
    private bool _groupsAuto;
    private GridModel? _guardedModel;
    private (Topology Topology, Complex[] Sources, int Version, List<GroupAdvice> Advice)? _groupAdvice;
    private int _groupVersion;

    /// <summary>The network with the settings that the relays work with now.</summary>
    internal GridModel Guarded
    {
        get
        {
            lock (_gate)
                return _group2.Count == 0 ? Model
                    : _guardedModel ??= Model.WithProtections([.. Model.Protections.Select(p => _group2.Contains(p.Switch) && p.Group2 is not null ? p.Other : p)]);
        }
    }

    public bool HasProtectionGroups => Model.Protections.Any(p => p.Group2 is not null);

    public int ActiveGroup(int sw) { lock (_gate) return _group2.Contains(sw) ? 2 : 1; }

    /// <summary>In a simulation the system switches the groups itself.</summary>
    public bool ProtectionGroupsAuto { get { lock (_gate) return _groupsAuto; } }

    public IReadOnlyList<GroupAdvice> ProtectionGroups() { lock (_gate) return [.. Advice()]; }

    private List<GroupAdvice> Advice()
    {
        if (!HasProtectionGroups) return [];
        var sources = FaultSources();
        if (_groupAdvice is { } known && known.Topology == _topology && known.Sources == sources && known.Version == _groupVersion) return known.Advice;
        var (topology, limits, currents) = ProtectionState(normal: false);
        var load = ProtectionStudy.LoadBehind(Model, topology, limits.Loads);
        var relays = Model.Protections.Where(p => p.Group2 is not null).ToDictionary(p => p.Switch);
        var first = ProtectionStudy.Check(Model, topology, currents, sw => load.GetValueOrDefault(sw), relays.ContainsKey).ToDictionary(c => c.Switch);
        var second = ProtectionStudy.Check(Model.WithProtections([.. relays.Values.Select(p => p.Other)]), topology, currents, sw => load.GetValueOrDefault(sw), relays.ContainsKey)
            .ToDictionary(c => c.Switch);
        var result = new List<GroupAdvice>();
        foreach (var (sw, p) in relays.OrderBy(r => Model.Switches[r.Key].Id, StringComparer.Ordinal))
        {
            var active = _group2.Contains(sw) ? 2 : 1;
            var (one, two) = (first.GetValueOrDefault(sw), second.GetValueOrDefault(sw));
            int wanted;
            string reason;
            var neither = false;
            if (one is null || two is null) (wanted, reason) = (active, L("Prekidač sada ne napaja ništa."));
            else if (Fits(one)) (wanted, reason) = (1, Fits(two) || active == 1 ? L("Za ovo stanje odgovara grupa 1.") : L($"Za ovo stanje odgovara grupa 1. Sa grupom 2: {Trouble(two)}."));
            else if (Fits(two)) (wanted, reason) = (2, L($"Sa grupom 1: {Trouble(one)}. Grupa 2 odgovara."));
            else (wanted, reason, neither) = (active, L($"Ne odgovara ni jedna grupa. Sa grupom 1: {Trouble(one)}. Sa grupom 2: {Trouble(two)}."), true);
            result.Add(new(sw, Model.Switches[sw].Id, one?.Feeder ?? two?.Feeder ?? "", active, wanted, p, p.Other, one, two, neither, reason));
        }
        _groupAdvice = (_topology, sources, _groupVersion, result);
        return result;

        static bool Fits(BreakerCheck c) => c.Sensitivity >= ProtectionStudy.NeededSensitivity && !c.Issues.Any(i => i.Serious);

        static string Trouble(BreakerCheck c) => c.Issues.FirstOrDefault(i => i.Serious)?.Text.TrimEnd('.')
            ?? L($"kratak spoj kod {c.MinAt} je samo {c.Sensitivity:0.00} puta veći od podešenog I>");
    }

    /// <summary>Alarms for relays on the wrong group. In a simulation with the automatic switching on, the groups follow instead.</summary>
    private void GroupAlarms(Dictionary<string, (Severity Severity, string Text)> current)
    {
        if (!HasProtectionGroups) return;
        var advice = Advice();
        if (_groupsAuto && !IsLive && advice.Any(a => a.Change))
        {
            foreach (var a in advice.Where(a => a.Change))
            {
                Use(a.Switch, a.Wanted);
                Log("Zaštita", L($"{a.Id}: uključena grupa {a.Wanted} podešenja ({(a.Wanted == 1 ? a.Group1 : a.Group2).Text}). {a.Reason}"), Severity.Info);
            }
            advice = Advice();
        }
        foreach (var a in advice.Where(a => a.Change || a.NeitherFits))
            current[$"group:{a.Id}"] = (Severity.Warning, a.Change
                ? L($"Zaštita {a.Id}: za ovo stanje mreže treba uključiti grupu {a.Wanted} podešenja. {a.Reason}")
                : L($"Zaštita {a.Id}: ni jedna grupa podešenja ne odgovara ovom stanju mreže"));
    }

    private void Use(int sw, int group)
    {
        if (group == 2) _group2.Add(sw);
        else _group2.Remove(sw);
        (_guardedModel, _guarded) = (null, null);
        _groupVersion++;
    }

    /// <summary>
    /// The relay works with the other group. In a simulation the system switches it; with equipment the dispatcher has
    /// switched it at the relay or through SCADA and records it, so that the checks use the right settings.
    /// </summary>
    public CommandResult SetProtectionGroup(int sw, int group, string user) => Command(() =>
    {
        if (Model.ProtectionOf(sw) is not { Group2: { } } p) return new CommandResult(false, L("Relej nema drugu grupu podešenja"));
        if (group is not (1 or 2)) return new CommandResult(false, L("Grupa je 1 ili 2"));
        var id = Model.Switches[sw].Id;
        if ((_group2.Contains(sw) ? 2 : 1) == group) return new CommandResult(false, L($"Na {id} je već grupa {group}"));
        Use(sw, group);
        var text = L($"{id}: {(IsLive ? L("upisano da je na releju uključena") : L("uključena"))} grupa {group} podešenja ({(group == 1 ? p : p.Other).Text})");
        Log(user, text, Severity.Info);
        UpdateAlarms();
        return new CommandResult(true, text);
    });

    public CommandResult SetProtectionGroupsAuto(bool on, string user) => Command(() =>
    {
        if (on && IsLive) return new CommandResult(false, L("U radu sa opremom grupu menja dispečer na releju; sistem samo upozorava"));
        if (_groupsAuto == on) return new CommandResult(false, on ? L("Već je uključeno") : L("Već je isključeno"));
        _groupsAuto = on;
        var text = on ? L("Grupe podešenja zaštite sistem menja sam") : L("Grupe podešenja zaštite menja dispečer");
        Log(user, text, Severity.Info);
        UpdateAlarms();
        return new CommandResult(true, text);
    });

    private EngineState WithProtectionGroups(EngineState state) => state with
    {
        ProtectionGroup2 = _group2.Count == 0 ? null : [.. _group2.Select(sw => Model.Switches[sw].Id)],
        ProtectionGroupsAuto = _groupsAuto,
    };

    private void LoadProtectionGroups(EngineState state)
    {
        _group2.Clear();
        foreach (var id in state.ProtectionGroup2 ?? [])
            if (Model.Switches.FirstOrDefault(s => s.Id == id) is { } s && Model.ProtectionOf(s.Index)?.Group2 is not null) _group2.Add(s.Index);
        _groupsAuto = state.ProtectionGroupsAuto && !IsLive;
        (_guardedModel, _guarded) = (null, null);
        _groupVersion++;
    }
}
