using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>The rows that a finished network would have been made from. All formats are written from them.</summary>
internal static class NetworkRows
{
    private const int FirstRow = 2;

    public static NetworkFile Of(GridModel model)
    {
        var coordinates = model.Diagram != DiagramKind.Automatic;
        double? At(double value) => coordinates ? value : null;
        double? Map(double? value) => model.Diagram == DiagramKind.Geographic ? null : value;
        var supply = model.Supply;
        var feeders = model.Feeders.GroupBy(f => model.Switches[f.HeadSwitch].Branch).ToDictionary(g => g.Key, g => g.ToList());
        var sections = model.Branches.Where(b => !b.Coupler).ToList();

        var couplers = model.Branches.Where(b => b.Coupler)
            .Select(b => new CouplerRow(0, b.Id, model.Buses[b.From].Id, model.Buses[b.To].Id, b.Cable.AmpacityA, Apparatus(model.Switches[b.SwitchFrom])));
        if (supply is not null)
            couplers = couplers.Concat(supply.Elements.Where(e => e.Kind == SupplyKind.Coupler)
                .Select(e => new CouplerRow(0, e.Id, supply.Buses[e.From].Id, supply.Buses[e.To].Id, e.RatedA, SupplyApparatus(supply, e.SwitchFrom))));

        return new NetworkFile(model.Name, model.NominalKv, model.Diagram,
            [.. model.Substations.Select((s, i) =>
            {
                var (bus, e) = (model.Buses[s.Bus], supply?.ElementOf(s.Index) ?? -1);
                return new SourceRow(i + FirstRow, bus.Id, s.Name, s.RatedMva, s.ShortCircuitPercent, At(bus.X), At(bus.Y), Known(bus.Kv),
                    e < 0 ? null : supply!.Buses[supply.Elements[e].From].Id, e < 0 ? null : SupplyApparatus(supply!, supply!.Elements[e].SwitchFrom), Known(s.SupplyMva),
                    Map(bus.MapX), Map(bus.MapY));
            })],
            [.. model.Buses.Where(b => !b.IsSource).Select((b, i) => new StationRow(i + FirstRow, b.Id, b.Name, b.PeakKw, b.PowerFactor, b.Customers, b.Profile, b.PvKwp,
                At(b.X), At(b.Y), model.IsSingleVoltage ? null : Known(b.Kv), Map(b.MapX), Map(b.MapY)))],
            [.. sections.Select(b => b.Cable).Distinct().Select((c, i) => new CableRow(i + FirstRow, c.Name, c.ROhmPerKm, c.XOhmPerKm, c.AmpacityA, Known(c.ShortTimeKa)))],
            [.. sections.Select((b, i) => new SectionRow(i + FirstRow, b.Id, model.Buses[b.From].Id, model.Buses[b.To].Id, b.LengthKm, b.Cable.Name,
                // A line between two substations is a feeder of both; the import names it after the section.
                feeders.TryGetValue(b.Index, out var f) && f.Count == 1 ? f[0].Id : null, Apparatus(model.Switches[b.SwitchFrom]), Apparatus(model.Switches[b.SwitchTo])))],
            [.. couplers.Select((c, i) => c with { Row = i + FirstRow })],
            supply is null ? null : SupplyOf(supply),
            [.. model.LowFeeders.Select((f, i) => new LowFeederRow(i + FirstRow, f.Station, f.Id, f.Name, f.FuseA))],
            [.. model.Plants.Select((p, i) => new PlantRow(i + FirstRow, p.Id, p.Name, model.Buses[p.Bus].Id, p.Kwp, p.Kw))],
            [.. model.Protections.Select((p, i) => new ProtectionRow(i + FirstRow, model.Switches[p.Switch].Id, p.PickupA, p.TimeS, Known(p.HighA ?? 0),
                p.HighA is null ? null : p.HighTimeS, Known(p.BreakingKa ?? 0))
            {
                PickupA2 = p.Group2?.PickupA, TimeS2 = p.Group2?.TimeS, HighA2 = p.Group2?.HighA, HighTimeS2 = p.Group2?.HighA is null ? null : p.Group2.HighTimeS,
            })],
            Routes(model))
        {
            Capacitors = [.. model.Capacitors.Select((c, i) => new CapacitorRow(i + FirstRow, c.Id, model.Buses[c.Bus].Id, c.Kvar, c.Switched))],
            Regulators = [.. model.Regulators.Select((r, i) => new RegulatorRow(i + FirstRow, r.Id, model.Branches[r.Branch].Id, r.TargetPu * 100, r.RangePercent, r.Steps))],
        };
    }

    private static double? Known(double value) => value > 0 ? value : null;

    private static List<RouteRow> Routes(GridModel model)
    {
        var rows = new List<RouteRow>();
        foreach (var r in model.Routes.OrderBy(r => r.Branch))
            for (var i = 0; i < r.Points.Count; i++) rows.Add(new(rows.Count + FirstRow, model.Branches[r.Branch].Id, i + 1, r.Points[i].X, r.Points[i].Y));
        foreach (var r in model.SupplyRoutes.Where(r => model.Supply is { } net && r.Branch < net.Elements.Count).OrderBy(r => r.Branch))
            for (var i = 0; i < r.Points.Count; i++) rows.Add(new(rows.Count + FirstRow, model.Supply!.Elements[r.Branch].Id, i + 1, r.Points[i].X, r.Points[i].Y));
        return rows;
    }

    private static SectionEnd Apparatus(Switch s) => s.IsOperable ? new(s.Id, s.Kind, s.Remote, s.NormallyClosed) : new(null, s.Kind, false, true);

    private static SectionEnd SupplyApparatus(SupplyNetwork supply, int index)
    {
        var s = supply.Switches[index];
        return new(s.Id, s.Kind, s.Remote, s.NormallyClosed);
    }

    private static SupplyFile SupplyOf(SupplyNetwork supply) => new(
        [.. supply.Buses.Select((b, i) => new SupplyBusRow(i + FirstRow, b.Id, b.Name, b.Station, b.Kv, b.X, b.Y, b.MapX, b.MapY))],
        [.. supply.Elements.Where(e => e.Kind == SupplyKind.Line).Select((e, i) => new SupplyLineRow(i + FirstRow, e.Id, supply.Buses[e.From].Id, supply.Buses[e.To].Id,
            e.ROhm, e.XOhm, e.BMicroS, e.RatedA, SupplyApparatus(supply, e.SwitchFrom), SupplyApparatus(supply, e.SwitchTo)))],
        [.. supply.Elements.Where(e => e.Kind == SupplyKind.Transformer).Select((e, i) => new SupplyTransformerRow(i + FirstRow, e.Id, supply.Buses[e.From].Id, supply.Buses[e.To].Id,
            e.RatedMva, e.UkPercent, e.TapStepPercent, e.MaxTap, e.TargetPu > 0 ? e.TargetPu * 100 : null, SupplyApparatus(supply, e.SwitchFrom), SupplyApparatus(supply, e.SwitchTo)))],
        [.. supply.Infeeds.Select((x, i) => new InfeedRow(i + FirstRow, x.Id, x.Name, supply.Buses[x.Bus].Id, x.VoltagePu * 100, Known(x.ShortCircuitMva)))]);
}
