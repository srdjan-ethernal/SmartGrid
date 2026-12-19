namespace SmartGrid.Core;

/// <summary>How the system handles a part of the network that the sun makes too tight: too high a voltage, or current back to the substation above the limit.</summary>
public enum CongestionMode
{
    /// <summary>People look at the page and decide.</summary>
    Off,
    /// <summary>The system says which plant to limit and how much, and when it may give more again; people agree it with the plant.</summary>
    Propose,
    /// <summary>In the simulation the system limits plants itself. With equipment nothing is sent to a plant, so it proposes, as above.</summary>
    Auto,
}

/// <param name="Plants">Limits this system set or asked for because of congestion.</param>
public sealed record CongestionArea(int Substation, string Name, ProductionCheck Now, IReadOnlyList<CongestionMeasure> Plants);

/// <param name="Percent">Of the approved power, as it is now.</param>
/// <param name="Asked">With equipment: what was asked of the plant and not yet recorded as agreed.</param>
public sealed record CongestionMeasure(string Plant, string Name, double Kw, double Percent, double? Asked, string Reason, DateTime? Since, double EnergyKwh);

/// <summary>
/// Active management of congestion: plants that give too much for the network around them are limited only as much and as long as
/// needed. The check looks half an hour ahead with the expected demand; a limit is tightened at once and loosened only after it has
/// not been needed for a while, so that a cloud does not make it go up and down. Limits that people or a switching plan set are left
/// as they are.
/// </summary>
public sealed partial class GridEngine
{
    public const string CongestionUser = "Upravljanje zagušenjem";
    /// <summary>The plan number of a limit set because of congestion.</summary>
    /// <summary>The plan id of limits given for congestion.</summary>
    public const int CongestionPlan = -1;
    private static readonly TimeSpan CongestionEvery = TimeSpan.FromMinutes(5), CongestionAhead = TimeSpan.FromMinutes(30), CongestionCalm = TimeSpan.FromMinutes(15);
    /// <summary>A limit is not loosened by less than this, in percent of the approved power.</summary>
    private const double CongestionStep = 10;

    private CongestionMode _congestion;
    private DateTime _nextCongestion;
    /// <summary>By plant, since when a looser limit would do.</summary>
    private readonly Dictionary<int, DateTime> _calmSince = [];

    public CongestionMode Congestion => _congestion;

    public CommandResult SetCongestion(CongestionMode mode, string user) => Command(() =>
    {
        if (mode == _congestion) return new(true, Text(mode));
        _congestion = mode;
        _nextCongestion = _now;
        _calmSince.Clear();
        if (mode == CongestionMode.Off)
            foreach (var p in Model.Plants)
            {
                if (_plantRequests[p.Index] is { Plan: CongestionPlan }) _plantRequests[p.Index] = null;
                if (_curtailed[p.Index] is not { Plan: CongestionPlan }) continue;
                if (IsLive) _plantRequests[p.Index] = new(100, L("Upravljanje zagušenjem je isključeno"), CongestionPlan);
                else Curtail(p.Index, 100, false, "", CongestionUser, 0);
            }
        Log(user, L($"Upravljanje zagušenjem: {Text(mode)}"), Severity.Info);
        return new(true, Text(mode));
    });

    public static string Text(CongestionMode mode) => mode switch
    {
        CongestionMode.Propose => L("sistem predlaže ograničenja"),
        CongestionMode.Auto => L("sistem sam ograničava elektrane"),
        _ => L("isključeno"),
    };

    private void ManageCongestion()
    {
        if (_congestion == CongestionMode.Off || Model.Plants.Count == 0 || _warmingUp || _retired || _now < _nextCongestion || _training is { Advice: false }) return;
        _nextCongestion = _now + CongestionEvery;
        foreach (var (s, check) in CheckCongestion())
        {
            if (check is not { Solved: true }) continue;
            var needed = check.Limits.ToDictionary(l => l.Plant, l => l.Percent);
            var why = check.Voltage > PlantStudy.MaxVoltagePu ? L($"napon {check.Voltage * 100:0.0}%") : L($"opterećenje {check.Loading:0.0}%");
            foreach (var p in Model.Plants.Where(p => _topology.NodeSubstation[p.Bus] == s && Managed(p.Index)))
            {
                var want = needed.GetValueOrDefault(p.Id, 100);
                var now = Current(p.Index);
                if (want < now - 0.5)
                {
                    _calmSince.Remove(p.Index);
                    Apply(p, want, L($"Zagušenje u {Model.Substations[s].Name}: {why} bez ograničenja"));
                }
                else if (now < 100 && want >= Math.Min(100, now + CongestionStep))
                {
                    if (!_calmSince.TryGetValue(p.Index, out var since)) _calmSince[p.Index] = _now;
                    else if (_now - since >= CongestionCalm)
                    {
                        _calmSince.Remove(p.Index);
                        Apply(p, want, want >= 100 ? L("Zagušenje je prošlo") : L("Zagušenje je manje"));
                    }
                }
                else _calmSince.Remove(p.Index);
            }
        }
    }

    /// <summary>The present state of every substation with plants, the limits of congestion left out: what is needed now.</summary>
    private IEnumerable<(int Substation, ProductionCheck? Check)> CheckCongestion()
    {
        var percent = Model.Plants.Select(p => _curtailed[p.Index] is { Plan: CongestionPlan } ? 100 : Allowed(p.Index)).ToArray();
        var input = new ProductionInput(_now, CongestionAhead, percent, Outlook(), _sky);
        var conditions = Conditions(CongestionAhead);
        foreach (var s in Model.Plants.Select(p => _topology.NodeSubstation[p.Bus]).Where(s => s >= 0 && !_topology.Loops.Contains(s)).Distinct().Order())
        {
            int[] heads = [.. Model.Feeders.Select(f => Model.BranchNode(Model.Switches[f.HeadSwitch].Branch)).Where(n => _topology.NodeSubstation[n] == s)];
            yield return (s, PlantStudy.Check(Model, null, _topology, [s], heads, conditions, input, demand: 1));
        }
    }

    /// <summary>Not limited by a person or for a switching plan.</summary>
    private bool Managed(int plant) => _curtailed[plant] is null or { Plan: CongestionPlan };

    /// <summary>What the plant may give now, or was asked to.</summary>
    private double Current(int plant) => _plantRequests[plant] is { Plan: CongestionPlan } r ? r.Percent
        : _curtailed[plant] is { Plan: CongestionPlan } c ? c.Percent : 100;

    private void Apply(PowerPlant p, double percent, string reason)
    {
        if (_congestion == CongestionMode.Auto && !IsLive)
        {
            Curtail(p.Index, percent, false, reason, CongestionUser, percent >= 100 ? 0 : CongestionPlan);
            Log(CongestionUser, L($"{p.Id} {(_curtailed[p.Index] is { } c ? L($"je {c.Text}") : L("radi bez ograničenja"))}: {reason}"), Severity.Info);
            return;
        }
        // Nothing to ask back when nothing was limited.
        if (percent >= 100 && _curtailed[p.Index] is not { Plan: CongestionPlan }) { _plantRequests[p.Index] = null; return; }
        _plantRequests[p.Index] = new(percent, reason, CongestionPlan);
    }

    /// <summary>For a page: every substation with plants, what it needs now and what congestion has cost there.</summary>
    public IReadOnlyList<CongestionArea> StudyCongestion()
    {
        lock (_gate)
        {
            var areas = new List<CongestionArea>();
            foreach (var (s, check) in CheckCongestion().ToList())
            {
                if (check is null) continue;
                var measures = Model.Plants.Where(p => _topology.NodeSubstation[p.Bus] == s
                        && (_curtailed[p.Index] is { Plan: CongestionPlan } || _plantRequests[p.Index] is { Plan: CongestionPlan }))
                    .Select(p => (_curtailed[p.Index] is { Plan: CongestionPlan } c ? c : null, p))
                    .Select(x => new CongestionMeasure(x.p.Id, x.p.Name, x.p.Kw, x.Item1?.Percent ?? 100, _plantRequests[x.p.Index] is { Plan: CongestionPlan } r ? r.Percent : null,
                        x.Item1?.Reason ?? _plantRequests[x.p.Index]!.Reason, x.Item1?.StartedAt, x.Item1?.EnergyKwh ?? 0)).ToList();
                areas.Add(new(s, Model.Substations[s].Name, check, measures));
            }
            return areas;
        }
    }
}
