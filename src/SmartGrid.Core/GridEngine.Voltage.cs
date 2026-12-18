namespace SmartGrid.Core;

public sealed partial class GridEngine
{
    /// <summary>Advice for the voltage of every substation in the present state, see <see cref="VoltageStudy"/>.</summary>
    public IReadOnlyList<SubstationVoltage> StudyVoltage()
    {
        bool[] closed, manual;
        int[]? sources;
        int[] taps;
        double[]? targets;
        double[] pv;
        BusLoads loads;
        lock (_gate) (closed, sources, loads, taps, manual, targets, pv) = ((bool[])_closed.Clone(), _sources, NetLoads(), (int[])_taps.Clone(),
            (bool[])_tapManual.Clone(), VoltageTargets(), (double[])_pv.Clone());
        return VoltageStudy.Create(Model, Topology.Trace(Model, closed, sources), loads, taps, manual, targets, pv);
    }
}
