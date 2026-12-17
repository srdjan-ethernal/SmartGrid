namespace SmartGrid.Core;

/// <summary>State of the 110 and 35 kV network. A value is the measured one where there is a measurement, otherwise the calculated one.</summary>
/// <param name="Available">Per medium-voltage substation, null when all have supply.</param>
public sealed record SupplyView(bool[] Closed, SupplyFlowResult Flow, bool[]? Available)
{
    /// <summary>Per switch, the reason of the ban on operating it.</summary>
    public string?[] Tags { get; init; } = [];
    /// <summary>Switches whose breaker was opened by its protection and is still open.</summary>
    public IReadOnlyCollection<int> Trips { get; init; } = [];
    /// <summary>Substations that have no supply by the positions, while voltage is measured on their busbar. They count as supplied.</summary>
    public IReadOnlyCollection<int> Doubtful { get; init; } = [];

    /// <summary>Per element, at the From end.</summary>
    public required double[] CurrentA { get; init; }
    public required double[] LoadingPercent { get; init; }
    /// <summary>Per element, at the From end, positive from From to To.</summary>
    public required double[] FlowKw { get; init; }
    /// <summary>Per busbar, NaN without voltage.</summary>
    public required double[] VoltageKv { get; init; }
    public required bool[] CurrentMeasured { get; init; }
    public required bool[] FlowMeasured { get; init; }
    public required bool[] VoltageMeasured { get; init; }

    public bool HasSupply(int substation) => Available?[substation] != false;

    /// <param name="live">Null in the simulation, where nothing is measured.</param>
    internal static SupplyView Create(GridModel model, bool[] closed, SupplyFlowResult flow, bool[]? available, double?[]? currentA, double?[]? kw, double?[]? kv)
    {
        var net = model.Supply!;
        var view = new SupplyView((bool[])closed.Clone(), flow, available)
        {
            CurrentA = [.. flow.CurrentA], LoadingPercent = [.. flow.LoadingPercent], FlowKw = [.. flow.FlowKw],
            VoltageKv = [.. net.Buses.Select(b => flow.VoltagePu[b.Index] * b.Kv)],
            CurrentMeasured = new bool[net.Elements.Count], FlowMeasured = new bool[net.Elements.Count], VoltageMeasured = new bool[net.Buses.Count],
        };
        foreach (var b in net.Buses)
        {
            if (kv?[model.SupplyBusNumber(b.Index)] is not { } volts) continue;
            view.VoltageMeasured[b.Index] = true;
            view.VoltageKv[b.Index] = volts < ShadowCheck.LiveVoltage * b.Kv ? double.NaN : volts;
        }
        foreach (var e in net.Elements)
        {
            if (kw?[model.SupplyPowerNumber(e.Index)] is { } power) (view.FlowMeasured[e.Index], view.FlowKw[e.Index]) = (true, power);
            if (currentA?[model.SupplyCurrentNumber(e.Index)] is not { } amps) continue;
            (view.CurrentMeasured[e.Index], view.CurrentA[e.Index]) = (true, amps);
            var volts = double.IsNaN(view.VoltageKv[e.From]) ? net.Buses[e.From].Kv : view.VoltageKv[e.From];
            view.LoadingPercent[e.Index] = e.Kind switch
            {
                SupplyKind.Transformer => Mva() / e.RatedMva * 100,
                SupplyKind.Substation => Mva() / model.Substations[e.To].RatedMva * 100,
                _ => e.RatedA > 0 ? amps / e.RatedA * 100 : 0,
            };
            double Mva() => Math.Sqrt(3) * volts * amps / 1000;
        }
        return view;
    }
}
