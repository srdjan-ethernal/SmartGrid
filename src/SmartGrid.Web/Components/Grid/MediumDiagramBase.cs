using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

/// <summary>What the one-line diagram and the map of the medium-voltage network show the same way: colours and names.</summary>
public abstract class MediumDiagramBase : DiagramBase
{
    /// <summary>Sections are coloured by their loading, otherwise by their feeder.</summary>
    protected bool ShowLoading { get; set; }

    /// <summary>Another colour for a whole feeder, or null for its own.</summary>
    protected virtual string? FeederClass(int feeder) => null;

    protected bool IsJoint(Bus b) => b is { PeakKw: 0, Customers: 0, PvKwp: 0 } && !Model.PlantsAt(b.Index).Any();

    protected string BranchClass(Branch b)
    {
        var feeder = S.Topology.NodeFeeder[Model.BranchNode(b.Index)];
        // A live coupler belongs to the busbars of its substation, not to a feeder.
        var coupler = b.Coupler && S.Topology.IsLive(Model.BranchNode(b.Index));
        if (feeder < 0 && !coupler) return "dead";
        if (!ShowLoading) return feeder < 0 ? "joint" : FeederClass(feeder) ?? $"f{Model.Layout.FeederColour[feeder]}";
        return S.LoadingPercent(Model, b.Index) switch
        {
            < 25 => "l0",
            < 50 => "l1",
            < 80 => "l2",
            < 100 => "warning",
            _ => "critical",
        };
    }

    protected string VoltageClass(Bus b) => Math.Abs(S.Flow.VoltagePu[b.Index] - 1) switch
    {
        < 0.05 => "",
        < 0.10 => "warning",
        _ => "critical",
    };

    protected string BranchLabel(Branch b) => S.Topology.IsLive(Model.BranchNode(b.Index))
        ? L($"Deonica {b.Id}, {S.CurrentA(b.Index):0} A, {S.LoadingPercent(Model, b.Index):0}%")
        : L($"Deonica {b.Id}, bez napona");

    protected string BusLabel(Bus b) => b.IsSource
        ? $"{b.Name}, {Kv(S.Flow.VoltagePu[b.Index], b.Index)}"
        : L($"{b.Id} {b.Name}, {Kv(S.Flow.VoltagePu[b.Index], b.Index)}, {b.Customers} potrošača{(S.Islanded.TryGetValue(b.Index, out var battery) ? L($", napaja je ostrvo baterije {battery}") : "")}{(b.PvKwp > 0 || Model.PlantsAt(b.Index).Any() ? L(", solarna elektrana") : "")}");

    protected string SwitchLabel(Switch s) =>
        L($"{(s.Kind == SwitchKind.CircuitBreaker ? L("Prekidač") : L("Rastavljač snage"))} {s.Id}, {(S.Closed[s.Index] ? L("uključen") : L("isključen"))}, {(S.IsRemote(s) ? L("daljinski") : L("ručni"))}{(S.Live?.Positions[s.Index] == PositionQuality.Unknown ? L(", položaj nije pouzdan") : "")}");
}
