namespace SmartGrid.Core;

/// <param name="Station">Name of the substation, only on its first busbar of each voltage.</param>
public sealed record SupplyBar(double X, double Y, double Width, string? Station);

/// <summary>
/// One-line diagram of the supply network. Every voltage is a row of busbars, the highest on top. Lines run above the
/// busbars they connect, transformers stand below the higher voltage, and the medium-voltage substations hang from the
/// busbars that supply them. It depends only on the model, so it never moves while the network is being switched.
/// </summary>
public sealed class SupplyLayout
{
    private const double Track = 28, SectionGap = 60, StationGap = 70, SwitchOffset = 24, SymbolOffset = 58, Below = 122, LabelWidth = 190, Longest = 3;

    public required SupplyBar[] Buses { get; init; }
    /// <summary>One broken line per element, from its From end.</summary>
    public required DiagramPoint[][] Elements { get; init; }
    /// <summary>Middle of the transformer symbol. Null for lines and couplers.</summary>
    public required DiagramPoint?[] Symbols { get; init; }
    /// <summary>Left end of the text that belongs to the element, centre for a substation and a coupler.</summary>
    public required DiagramPoint[] Labels { get; init; }
    public required DiagramPoint[] Switches { get; init; }
    /// <summary>Top of the arrow that stands for the transmission network, above its busbar.</summary>
    public required DiagramPoint[] Infeeds { get; init; }
    /// <summary>Row of the busbar, zero for the highest voltage.</summary>
    public required int[] Level { get; init; }
    public required DiagramRect Bounds { get; init; }

    public static SupplyLayout Create(SupplyNetwork net) => new Builder(net).Build();

    /// <summary>A place on a busbar where something is connected.</summary>
    private sealed record Bay(int Element, int Infeed, double Width, double Towards)
    {
        public double X { get; set; }
    }

    /// <summary>Horizontal pieces one above the other, so that none covers another.</summary>
    private sealed class Tracks
    {
        private readonly List<List<(double From, double To)>> _used = [];
        public int Count => _used.Count;

        public int Take(double from, double to)
        {
            var i = _used.FindIndex(t => t.All(u => to + 14 < u.From || from - 14 > u.To));
            if (i < 0) { i = _used.Count; _used.Add([]); }
            _used[i].Add((from, to));
            return i;
        }
    }

    private sealed class Builder(SupplyNetwork net)
    {
        private readonly double[] _left = new double[net.Buses.Count], _width = new double[net.Buses.Count], _y = new double[net.Buses.Count];
        private readonly List<Bay>[] _top = [.. net.Buses.Select(_ => new List<Bay>())], _bottom = [.. net.Buses.Select(_ => new List<Bay>())];

        public SupplyLayout Build()
        {
            var kv = net.Buses.Select(b => b.Kv).Distinct().OrderDescending().ToList();
            var level = net.Buses.Select(b => kv.IndexOf(b.Kv)).ToArray();
            var stations = Order();
            var label = new double[net.Buses.Count];
            var firsts = new HashSet<int>();

            // How wide a busbar has to be follows from what is connected to it, and where it stands from the order of the substations.
            double Total(List<Bay> bays) => bays.Sum(b => b.Width);
            Connect(level, _ => 0);
            var x = 0.0;
            foreach (var station in stations)
            {
                var width = 0.0;
                foreach (var row in station.GroupBy(b => level[b.Index]))
                {
                    var at = 0.0;
                    foreach (var b in row)
                    {
                        if (at == 0) firsts.Add(b.Index); else at += SectionGap;
                        label[b.Index] = Math.Max(96, at == 0 ? b.Place.Length * 8.2 + 14 : b.Id.Length * 8.2 + 14);
                        (_left[b.Index], _width[b.Index]) = (x + at, label[b.Index] + Math.Max(56, Math.Max(Total(_top[b.Index]), Total(_bottom[b.Index]))));
                        at += _width[b.Index];
                    }
                    width = Math.Max(width, at);
                }
                x += width + StationGap;
            }

            // Now that the busbars stand, every connection takes the side of the busbar nearer to its other end.
            var middle = net.Buses.Select(b => _left[b.Index] + label[b.Index] + (_width[b.Index] - label[b.Index]) / 2).ToArray();
            Connect(level, b => middle[b]);
            foreach (var b in net.Buses)
                foreach (var bays in new[] { _top[b.Index], _bottom[b.Index] })
                {
                    bays.Sort((p, q) => p.Towards.CompareTo(q.Towards));
                    var (room, total) = (_width[b.Index] - label[b.Index], Total(bays));
                    var at = _left[b.Index] + label[b.Index] + (room - total) / 2;
                    foreach (var bay in bays) { bay.X = at + bay.Width / 2; at += bay.Width; }
                }

            return Draw(level, kv.Count, firsts);
        }

        /// <summary>Neighbouring substations stand side by side, beginning with those supplied from the transmission network.</summary>
        private List<List<SupplyBus>> Order()
        {
            var byPlace = net.Buses.GroupBy(b => b.Place, StringComparer.OrdinalIgnoreCase).Select(g => g.ToList()).ToList();
            if (net.Buses.Any(b => b.X != 0)) return [.. byPlace.OrderBy(s => s.Average(b => b.X))];
            var of = new int[net.Buses.Count];
            for (var i = 0; i < byPlace.Count; i++) foreach (var b in byPlace[i]) of[b.Index] = i;
            var neighbours = byPlace.Select(_ => new List<int>()).ToArray();
            foreach (var e in net.Elements.Where(e => e.Kind != SupplyKind.Substation && of[e.From] != of[e.To]))
            {
                neighbours[of[e.From]].Add(of[e.To]);
                neighbours[of[e.To]].Add(of[e.From]);
            }
            var (result, seen, queue) = (new List<int>(), new HashSet<int>(), new Queue<int>());
            foreach (var start in net.Infeeds.Select(i => of[i.Bus]).Concat(Enumerable.Range(0, byPlace.Count)))
            {
                if (seen.Add(start)) queue.Enqueue(start);
                while (queue.TryDequeue(out var s))
                {
                    result.Add(s);
                    foreach (var n in neighbours[s]) if (seen.Add(n)) queue.Enqueue(n);
                }
            }
            return [.. result.Select(i => byPlace[i])];
        }

        /// <summary>A coupler between neighbouring sections is drawn between their ends and needs no place on them.</summary>
        private bool IsBetween(SupplyElement e) => e.Kind == SupplyKind.Coupler && net.Buses[e.From] is var a && net.Buses[e.To] is var b
            && a.Kv == b.Kv && string.Equals(a.Place, b.Place, StringComparison.OrdinalIgnoreCase)
            && net.Buses.Where(x => x.Kv == a.Kv && string.Equals(x.Place, a.Place, StringComparison.OrdinalIgnoreCase)).Select(x => x.Index).ToList() is var row
            && Math.Abs(row.IndexOf(a.Index) - row.IndexOf(b.Index)) == 1
            && net.Elements.First(x => x.Kind == SupplyKind.Coupler && (x.From, x.To) is var p && (p == (e.From, e.To) || p == (e.To, e.From))).Index == e.Index;

        private void Connect(int[] level, Func<int, double> place)
        {
            foreach (var bays in _top.Concat(_bottom)) bays.Clear();
            foreach (var e in net.Elements.Where(e => !IsBetween(e)))
            {
                if (e.Kind == SupplyKind.Substation) { _bottom[e.From].Add(new(e.Index, -1, 124, double.MaxValue)); continue; }
                var width = e.Kind == SupplyKind.Transformer ? 96 : 54;
                (level[e.From] < level[e.To] ? _bottom : _top)[e.From].Add(new(e.Index, -1, width, place(e.To)));
                (level[e.To] < level[e.From] ? _bottom : _top)[e.To].Add(new(e.Index, -1, width, place(e.From)));
            }
            foreach (var i in net.Infeeds) _top[i.Bus].Add(new(-1, i.Index, 70, double.MinValue));
        }

        private SupplyLayout Draw(int[] level, int levels, HashSet<int> firsts)
        {
            double X(int bus, int element) => _top[bus].Concat(_bottom[bus]).First(b => b.Element == element).X;
            var between = net.Elements.Where(IsBetween).Select(e => e.Index).ToHashSet();
            var routed = net.Elements.Where(e => e.Kind != SupplyKind.Substation && !between.Contains(e.Index)).ToList();
            // Short ones first: they then run close to the busbars and the long ones pass above them.
            List<(SupplyElement E, double From, double To)> Runs(Func<SupplyElement, bool> which) => [.. routed.Where(which)
                .Select(e => (E: e, From: X(e.From, e.Index), To: X(e.To, e.Index))).OrderBy(r => Math.Abs(r.From - r.To)).ThenBy(r => r.E.Index)];

            var track = new int[net.Elements.Count];
            var (lines, drops) = (new Tracks[levels], new Tracks[levels]);
            for (var l = 0; l < levels; l++)
            {
                (lines[l], drops[l]) = (new Tracks(), new Tracks());
                foreach (var r in Runs(e => level[e.From] == l && level[e.To] == l))
                    track[r.E.Index] = lines[l].Take(Math.Min(r.From, r.To), Math.Max(Math.Max(r.From, r.To), Math.Min(r.From, r.To) + LabelWidth));
                foreach (var r in Runs(e => Math.Min(level[e.From], level[e.To]) == l && level[e.From] != level[e.To]))
                    track[r.E.Index] = Math.Abs(r.From - r.To) < 1 ? 0 : drops[l].Take(Math.Min(r.From, r.To), Math.Max(r.From, r.To));
            }

            // What goes down runs below the names of the substations that hang from the same row.
            var bend = Enumerable.Range(0, levels).Select(l => net.Elements.Any(e => e.Kind == SupplyKind.Substation && level[e.From] == l) ? 130.0 : SymbolOffset + 34).ToArray();
            var row = new double[levels];
            for (var l = 0; l < levels; l++)
            {
                var above = l == 0 ? 0 : row[l - 1] + Math.Max(Below, bend[l - 1] + drops[l - 1].Count * 12);
                row[l] = above + lines[l].Count * Track + (net.Infeeds.Any(i => level[i.Bus] == l) ? 104 : 66);
            }
            foreach (var b in net.Buses) _y[b.Index] = row[level[b.Index]];

            var elements = new DiagramPoint[net.Elements.Count][];
            var symbols = new DiagramPoint?[net.Elements.Count];
            var labels = new DiagramPoint[net.Elements.Count];
            var switches = new DiagramPoint[net.Switches.Count];
            foreach (var e in net.Elements)
            {
                var y1 = _y[e.From];
                if (e.Kind == SupplyKind.Substation)
                {
                    var at = X(e.From, e.Index);
                    (elements[e.Index], symbols[e.Index]) = ([new(at, y1), new(at, y1 + SymbolOffset + 22)], new(at, y1 + SymbolOffset));
                    (labels[e.Index], switches[e.SwitchFrom]) = (new(at, y1 + SymbolOffset + 40), new(at, y1 + SwitchOffset));
                    continue;
                }
                if (between.Contains(e.Index))
                {
                    var (a, b) = _left[e.From] < _left[e.To] ? (e.From, e.To) : (e.To, e.From);
                    var (start, end) = (_left[a] + _width[a], _left[b]);
                    elements[e.Index] = e.From == a ? [new(start, y1), new(end, y1)] : [new(end, y1), new(start, y1)];
                    var both = net.Switches[e.SwitchFrom].IsOperable && net.Switches[e.SwitchTo].IsOperable;
                    switches[e.SwitchFrom] = new(e.From == a == both ? start + (both ? 16 : 30) : both ? end - 16 : start + 30, y1);
                    switches[e.SwitchTo] = new(both ? start + end - switches[e.SwitchFrom].X : start + 30, y1);
                    labels[e.Index] = new((start + end) / 2, y1 + 26);
                    continue;
                }
                var (x1, x2, y2) = (X(e.From, e.Index), X(e.To, e.Index), _y[e.To]);
                // Away from the busbar: lines go up, what leads to a lower voltage goes down.
                var (d1, d2) = (level[e.From] < level[e.To] ? 1 : -1, level[e.To] < level[e.From] ? 1 : -1);
                var upper = Math.Min(y1, y2);
                var turn = level[e.From] == level[e.To]
                    ? y1 - (net.Infeeds.Any(i => level[i.Bus] == level[e.From]) ? 94 : 56) - track[e.Index] * Track
                    : upper + bend[Math.Min(level[e.From], level[e.To])] + track[e.Index] * 12;
                elements[e.Index] = Math.Abs(x1 - x2) < 1 ? [new(x1, y1), new(x2, y2)] : [new(x1, y1), new(x1, turn), new(x2, turn), new(x2, y2)];
                (switches[e.SwitchFrom], switches[e.SwitchTo]) = (new(x1, y1 + d1 * SwitchOffset), new(x2, y2 + d2 * SwitchOffset));
                var same = level[e.From] == level[e.To];
                if (e.Kind == SupplyKind.Transformer) symbols[e.Index] = same ? new((x1 + x2) / 2, turn) : new(y1 < y2 ? x1 : x2, upper + SymbolOffset);
                labels[e.Index] = !same && symbols[e.Index] is { } s ? new(s.X + 16, s.Y) : new(Math.Min(x1, x2) + 6, turn - 6);
            }

            var infeeds = net.Infeeds.Select(i => new DiagramPoint(_top[i.Bus].First(b => b.Infeed == i.Index).X, _y[i.Bus] - 54)).ToArray();
            var bars = net.Buses.Select(b => new SupplyBar(_left[b.Index], _y[b.Index], _width[b.Index], firsts.Contains(b.Index) ? b.Place : null)).ToArray();
            var (right, bottom) = (bars.Max(b => b.X + b.Width), bars.Max(b => b.Y) + Below);
            right = Math.Max(right, net.Elements.Max(e => (double?)(labels[e.Index].X + LabelWidth)) ?? 0);
            // The view keeps the shape of the whole, and a part of a long network has to be as high as the network.
            var (width, height) = (right + 60, bottom + 20);
            var shape = Math.Max(height, width / Longest);
            return new SupplyLayout
            {
                Buses = bars, Elements = elements, Symbols = symbols, Labels = labels, Switches = switches, Infeeds = infeeds, Level = level,
                Bounds = new(-30, -10 - (shape - height) / 2, width, shape),
            };
        }
    }
}
