namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>
    /// State estimation of the present state. Measurements come from the equipment; in a simulation from the simulated network.
    /// Nothing in the engine changes: with equipment the engine keeps scaling feeders to their heads, as before.
    /// </summary>
    /// <param name="stationScale">Per station, what smart meters say of the model's demand, 1 where they say nothing.</param>
    public (StateEstimate Estimate, bool Probe) EstimateState(double[]? stationScale = null, IReadOnlyList<Measurement>? measurements = null)
    {
        BusLoads template;
        int[] taps;
        Topology topology;
        double[] pv;
        DateTime now;
        GridSnapshot snapshot;
        lock (_gate)
        {
            (template, taps, topology, pv, now, snapshot) = (NetLoads(), (int[])_taps.Clone(), _topology, (double[])_pv.Clone(), _now, Snapshot);
        }
        var probe = measurements is null && snapshot.Live is null;
        measurements ??= snapshot.Live is { } live ? StateEstimator.FromField(Model, live) : StateEstimator.Probe(Model, topology, snapshot.Flow);
        var demand = Model.Buses.Select(b => b.PeakKw * Demand.Factor(b.Profile, now) * (stationScale?[b.Index] ?? 1)).ToArray();
        return (StateEstimator.Estimate(Model, topology, template, demand, pv, taps, measurements), probe);
    }
}
