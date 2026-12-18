namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>How far ahead N-1 looks for the highest demand.</summary>
    public static readonly TimeSpan ContingencyPeriod = TimeSpan.FromDays(7);

    /// <summary>
    /// N-1 for the network as it normally stands, at the highest demand expected in the coming week: every section of the feeders,
    /// then the transformers of the substations and the 110 and 35 kV network. Nothing in the engine changes.
    /// </summary>
    public ContingencyResult StudyContingencies(Action<int, int>? progress = null)
    {
        PlanConditions conditions;
        DateTime from;
        lock (_gate)
        {
            from = _now;
            conditions = Conditions(Outlook().Peak(_now, ContingencyPeriod));
        }
        conditions = conditions with { SupplyClosed = Model.Supply?.NormalState() };
        var sections = ContingencyStudy.Sections(Model, Topology.Trace(Model, Model.NormalState())).Count;
        var total = sections + SupplyContingencyStudy.Count(Model);
        var feeders = ContingencyStudy.Run(Model, conditions, from, ContingencyPeriod, progress is null ? null : (done, _) => progress(done, total));
        var supply = SupplyContingencyStudy.Run(Model, conditions, from, progress is null ? null : (done, _) => progress(sections + done, total));
        return feeders with { Supply = supply };
    }

    /// <summary>Where new remote control pays most, at the same demand as N-1. Nothing in the engine changes.</summary>
    /// <param name="history">Own faults a year by section id.</param>
    public PlacementResult StudyPlacement(PlacementOptions options, IReadOnlyDictionary<string, double>? history = null, Action<int, int>? progress = null)
    {
        PlanConditions conditions;
        DateTime from;
        lock (_gate)
        {
            from = _now;
            conditions = Conditions(Outlook().Peak(_now, ContingencyPeriod));
        }
        return SwitchPlacementStudy.Run(Model, conditions with { SupplyClosed = Model.Supply?.NormalState() }, from, options, history, progress);
    }

    /// <summary>The network year after year as demand grows. Nothing in the engine changes.</summary>
    public GrowthResult StudyGrowth(GrowthOptions options, IReadOnlyList<GrowthLoad> known)
    {
        PlanConditions conditions;
        DateTime from;
        lock (_gate)
        {
            from = _now;
            conditions = Conditions(Outlook().Peak(_now, ContingencyPeriod));
        }
        return GrowthStudy.Run(Model, conditions with { SupplyClosed = Model.Supply?.NormalState() }, from, options, known);
    }
}
