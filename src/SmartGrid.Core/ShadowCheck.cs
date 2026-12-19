namespace SmartGrid.Core;

/// <summary>A switch as the existing control system shows it.</summary>
/// <param name="Row">Row in the exported file, 0 when not from a file.</param>
public sealed record ExternalPosition(string Switch, bool Closed, int Row = 0);

/// <param name="Switch">Number of the switch in either network, see <see cref="GridModel.SupplySwitchNumber"/>.</param>
/// <param name="Telemetered">The position comes from the equipment. Otherwise it was entered by hand on one side.</param>
public sealed record PositionMismatch(int Switch, string Id, bool Ours, bool Theirs, bool Telemetered);

/// <param name="Compared">Switches known on both sides, with a position that can be trusted.</param>
/// <param name="Unreliable">Switches whose position the equipment does not report reliably now. Not compared.</param>
/// <param name="Unknown">Designations the existing system has and the model does not.</param>
/// <param name="Missing">Switches of the model that the export does not contain.</param>
public sealed record PositionComparison(int Compared, IReadOnlyList<PositionMismatch> Mismatches, IReadOnlyList<string> Unreliable,
    IReadOnlyList<ExternalPosition> Unknown, int Missing)
{
    public int Matching => Compared - Mismatches.Count;
}

/// <param name="Key">The same disagreement keeps the same key while it lasts.</param>
public sealed record MeasurementConflict(string Key, string Element, string Text);

/// <summary>
/// Checks that this system sees the network as the existing control system does, during a trial run beside it.
/// Positions are compared with an export of the existing system. Measurements are compared with the positions:
/// current where the positions say there is no voltage, or no voltage where they say there is, means that a
/// position, a signal or the model is wrong.
/// </summary>
public static class ShadowCheck
{
    /// <summary>Below this the current transformer may show noise on a dead line.</summary>
    public const double NoiseAmps = 5;
    public const double NoiseKw = 50;
    /// <summary>Share of the nominal voltage that separates a live busbar from a dead one.</summary>
    public const double LiveVoltage = 0.5;

    /// <param name="closed">Positions by switch number. The supply network is compared only when its positions are given too.</param>
    public static PositionComparison Compare(GridModel model, bool[] closed, PositionQuality[]? quality, IReadOnlyList<ExternalPosition> theirs)
    {
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sw in Enumerable.Range(0, closed.Length).Where(model.IsOperable)) ids.TryAdd(model.SwitchId(sw), sw);
        var seen = new HashSet<int>();
        List<PositionMismatch> mismatches = [];
        List<string> unreliable = [];
        List<ExternalPosition> unknown = [];
        foreach (var position in theirs)
        {
            if (!ids.TryGetValue(position.Switch.Trim(), out var sw))
            {
                unknown.Add(position);
                continue;
            }
            if (!seen.Add(sw)) continue;
            var telemetered = quality is not null && quality[sw] != PositionQuality.Entered;
            if (quality?[sw] == PositionQuality.Unknown)
            {
                unreliable.Add(model.SwitchId(sw));
                continue;
            }
            if (closed[sw] != position.Closed) mismatches.Add(new(sw, model.SwitchId(sw), closed[sw], position.Closed, telemetered));
        }
        var compared = seen.Count - unreliable.Count;
        return new(compared, mismatches, unreliable, unknown, ids.Count - seen.Count);
    }

    /// <summary>Measurements that the positions cannot explain. Only values the equipment reports as good count.</summary>
    /// <param name="supply">Null when the model has no supply network.</param>
    public static IReadOnlyList<MeasurementConflict> Measurements(GridModel model, Topology topology, LiveStatus live, SupplyView? supply = null)
    {
        List<MeasurementConflict> conflicts = [];
        foreach (var branch in model.Branches)
        {
            if (live.CurrentA[branch.Index] is not { } amps || amps < NoiseAmps) continue;
            if (!topology.IsLive(model.BranchNode(branch.Index)))
                conflicts.Add(new($"I:{branch.Id}", branch.Id, L($"Struja {amps:0} A na deonici {branch.Id}, a po položajima aparata ona je bez napona")));
        }
        foreach (var feeder in model.Feeders)
        {
            if (live.FeederKw[feeder.Index] is not { } kw || Math.Abs(kw) < NoiseKw) continue;
            var head = model.Switches[feeder.HeadSwitch];
            if (!topology.IsLive(model.BranchNode(head.Branch)))
                conflicts.Add(new($"P:{feeder.Id}", feeder.Id, L($"Snaga {kw:0} kW na izvodu {feeder.Id}, a po položajima aparata izvod je bez napona")));
        }
        foreach (var bus in model.Buses)
        {
            if (live.BusKv[bus.Index] is not { } kv) continue;
            var measuredLive = kv >= LiveVoltage * model.Kv(bus.Index);
            if (measuredLive == topology.IsLive(bus.Index)) continue;
            conflicts.Add(new($"U:{bus.Id}", bus.Id, measuredLive
                ? L($"Napon {kv:0.0} kV na {bus.Id}, a po položajima aparata ona je bez napona")
                : L($"Napon {kv:0.0} kV na {bus.Id}, a po položajima aparata ona je pod naponom")));
        }
        if (model.Supply is not { } net || supply is null) return conflicts;

        foreach (var s in supply.Doubtful.Order().Select(i => model.Substations[i]))
            conflicts.Add(new($"N:{model.Buses[s.Bus].Id}", model.Buses[s.Bus].Id, L($"Na sabirnici {s.Name} je izmeren napon, a po položajima aparata 110 i 35 kV ona nema napajanje")));
        foreach (var bus in net.Buses)
        {
            if (live.BusKv[model.SupplyBusNumber(bus.Index)] is not { } kv) continue;
            var measuredLive = kv >= LiveVoltage * bus.Kv;
            if (measuredLive != supply.Flow.Topology.Live[bus.Index])
                conflicts.Add(new($"U:{bus.Id}", bus.Id, L($"Napon {kv:0.0} kV na {bus.Id}, a po položajima aparata ona je {(measuredLive ? L("bez napona") : L("pod naponom"))}")));
        }
        foreach (var element in net.Elements)
        {
            if (live.CurrentA[model.SupplyCurrentNumber(element.Index)] is { } amps && amps >= NoiseAmps && !supply.Flow.Topology.Carries[element.Index])
                conflicts.Add(new($"I:{element.Id}", element.Id, L($"Struja {amps:0} A na elementu {element.Id}, a po položajima aparata kroz njega ne teče struja")));
        }
        return conflicts;
    }
}
