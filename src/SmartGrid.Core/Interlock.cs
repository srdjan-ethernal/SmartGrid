namespace SmartGrid.Core;

/// <summary>Rules every switching operation must pass, whoever asks for it.</summary>
public static class Interlock
{
    private const string OntoFaultText = "Uključenje {0} bi dovelo napon na deonicu u kvaru";

    /// <summary>The refused operation would have put voltage on a fault, which is the mistake that injures people.</summary>
    public static bool IsOntoFault(string? reason)
    {
        // The sentence is translated as a whole, with the switch in it: match what comes before and after the place of the switch.
        var template = Lang.Translate(Lang.Current.Code, OntoFaultText);
        var at = template.IndexOf("{0}", StringComparison.Ordinal);
        return reason is not null && at >= 0 && reason.StartsWith(template[..at], StringComparison.Ordinal) && reason.EndsWith(template[(at + 3)..], StringComparison.Ordinal);
    }

    /// <summary>Returns null when the operation is allowed, otherwise the reason it is not.</summary>
    /// <param name="faultNodes">Nodes that may contain an unrepaired fault.</param>
    /// <param name="available">Per substation, false when it has no supply from the network above. Null when all have.</param>
    public static string? Check(GridModel model, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, int sw, bool close, bool[]? available = null)
    {
        var s = model.Switches[sw];
        if (!s.IsOperable) return L($"Na mestu {s.Id} nema rasklopnog aparata");
        if (tags[sw] is { } tag) return L($"Na {s.Id} je postavljena zabrana manipulacije: {tag}");
        if (closed[sw] == close) return L($"{s.Id} je već {(close ? L("uključen") : L("isključen"))}");
        if (!close) return null;

        // Only what this switch would join matters. The rest of the network may be as large as it likes.
        var cable = model.BranchNode(s.Branch);
        var joined = Topology.Flood(model, closed, [s.Bus]);
        var loop = joined.Contains(cable);
        if (!loop) joined.UnionWith(Topology.Flood(model, closed, [cable]));
        var sources = model.Substations.Count(x => available?[x.Index] != false && joined.Contains(x.Bus));
        if (!model.IsSingleVoltage && joined.Where(n => !model.IsBranchNode(n)).Select(model.Kv).Distinct().Order().ToList() is { Count: > 1 } levels)
            return L($"Uključenje {s.Id} bi spojilo mreže različitog napona ({string.Join(L(" i "), levels.Select(kv => $"{kv:0.#}"))} kV)");

        // Covers both energising a fault and connecting a dead but faulty section to anything.
        if (joined.Overlaps(faultNodes) && (sources > 0 || faultNodes.Contains(cable) || faultNodes.Contains(s.Bus)))
            return L($"Uključenje {s.Id} bi dovelo napon na deonicu u kvaru");
        if (loop) return L($"Uključenje {s.Id} bi zatvorilo petlju");

        // A tree has one connection less than it has nodes, and the switch itself would add the last one.
        var connections = joined.Sum(n => model.SwitchesAt(n).Count(x => closed[x])) / 2 + 1;
        return sources > 1 || (sources > 0 && connections >= joined.Count)
            ? L($"Uključenje {s.Id} bi paralelno povezalo dva napajanja") : null;
    }
}
