namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>How far ahead N-1 looks for the highest demand.</summary>
    public static readonly TimeSpan ContingencyPeriod = TimeSpan.FromDays(7);

    /// <summary>N-1 for the network as it normally stands, at the highest demand expected in the coming week. Nothing in the engine changes.</summary>
    public ContingencyResult StudyContingencies(Action<int, int>? progress = null)
    {
        PlanConditions conditions;
        DateTime from;
        lock (_gate)
        {
            from = _now;
            conditions = Conditions(Outlook().Peak(_now, ContingencyPeriod));
        }
        return ContingencyStudy.Run(Model, conditions with { SupplyClosed = Model.Supply?.NormalState() }, from, ContingencyPeriod, progress);
    }
}
