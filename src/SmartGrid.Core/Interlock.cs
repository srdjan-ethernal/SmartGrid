namespace SmartGrid.Core;

/// <summary>Rules every switching operation must pass, whoever asks for it.</summary>
public static class Interlock
{
    /// <summary>Returns null when the operation is allowed, otherwise the reason it is not.</summary>
    /// <param name="faultNodes">Nodes that may contain an unrepaired fault.</param>
    public static string? Check(GridModel model, bool[] closed, string?[] tags, IReadOnlySet<int> faultNodes, int sw, bool close)
    {
        var s = model.Switches[sw];
        if (!s.IsOperable) return $"Na mestu {s.Id} nema rasklopnog aparata";
        if (tags[sw] is { } tag) return $"Na {s.Id} je postavljena zabrana manipulacije: {tag}";
        if (closed[sw] == close) return $"{s.Id} je već {(close ? "uključen" : "isključen")}";
        if (!close) return null;

        var cable = model.BranchNode(s.Branch);
        var after = (bool[])closed.Clone();
        after[sw] = true;

        // Covers both energising a fault and connecting a dead but faulty section to anything.
        if (faultNodes.Count > 0)
        {
            var joined = Topology.Flood(model, after, [s.Bus]);
            var touchesFault = joined.Overlaps(faultNodes);
            var live = model.Substations.Any(x => joined.Contains(x.Bus));
            if (touchesFault && (live || faultNodes.Contains(cable) || faultNodes.Contains(s.Bus)))
                return $"Uključenje {s.Id} bi dovelo napon na deonicu u kvaru";
        }

        if (Topology.Flood(model, closed, [s.Bus]).Contains(cable))
            return $"Uključenje {s.Id} bi zatvorilo petlju";

        if (!Topology.Trace(model, after).IsRadial)
            return $"Uključenje {s.Id} bi paralelno povezalo dva napajanja";

        return null;
    }
}
