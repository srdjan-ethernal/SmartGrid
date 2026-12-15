namespace SmartGrid.Core;

public readonly record struct DiagramPoint(double X, double Y);

public readonly record struct DiagramRect(double X, double Y, double Width, double Height)
{
    /// <summary>This rectangle widened to proportions that suit a screen, with extra room at the top.</summary>
    public DiagramRect Framed(double topShare)
    {
        var room = Math.Max(Width, Height * 1.7) * topShare;
        var height = Height + room;
        var aspect = Math.Clamp(Width / height, 1.7, 2.8);
        var width = Math.Max(Width, height * aspect);
        return new(X - (width - Width) / 2, Y - room - (width / aspect - height) / 2, width, width / aspect);
    }

    /// <summary>The wanted view, kept inside the whole picture and in its proportions.</summary>
    public static DiagramRect View(DiagramRect whole, double x, double y, double width, double minWidth)
    {
        width = Math.Min(Math.Max(width, minWidth), whole.Width);
        if (width == whole.Width) return whole;
        var height = width * whole.Height / whole.Width;
        // Math.Clamp throws when rounding puts the upper limit a hair below the lower one.
        return new(Math.Max(whole.X, Math.Min(x, whole.X + whole.Width - width)),
            Math.Max(whole.Y, Math.Min(y, whole.Y + whole.Height - height)), width, height);
    }

    public bool Contains(DiagramPoint p) => p.X >= X && p.X <= X + Width && p.Y >= Y && p.Y <= Y + Height;
    public bool Touches(DiagramPoint a, DiagramPoint b) =>
        Math.Max(a.X, b.X) >= X && Math.Min(a.X, b.X) <= X + Width && Math.Max(a.Y, b.Y) >= Y && Math.Min(a.Y, b.Y) <= Y + Height;
}

/// <summary>Drawing of one cable. A tie between distant stations is drawn as two marked stubs instead of a long line.</summary>
public sealed record DiagramCable(IReadOnlyList<DiagramPoint[]> Lines, IReadOnlyList<DiagramLabel> Labels);

/// <param name="Bus">The busbar at the other end of the tie.</param>
public sealed record DiagramLabel(DiagramPoint Point, int Bus);

/// <param name="Top">Upper end of a substation busbar; equal to <paramref name="Bottom"/> when it is a point on a map.</param>
public sealed record DiagramSource(double X, double Top, double Bottom);

/// <summary>Where everything is drawn. Depends only on the model, so it never moves while the grid is being switched.</summary>
public sealed class DiagramLayout
{
    /// <summary>Distance between neighbouring stations in diagram units.</summary>
    public const double Column = 110;
    public const double Row = 125;
    public const int FeederColours = 4;
    private const double SwitchOffset = 26, SideStep = 22;

    public required DiagramPoint[] Buses { get; init; }
    public required DiagramCable[] Cables { get; init; }
    public required DiagramPoint[] Switches { get; init; }
    /// <summary>One entry per substation.</summary>
    public required DiagramSource[] Sources { get; init; }
    /// <summary>Colour class per feeder. Feeders that can be connected to each other get different ones.</summary>
    public required int[] FeederColour { get; init; }
    public required DiagramRect Bounds { get; init; }

    public static DiagramLayout Create(GridModel model) =>
        model.Diagram == DiagramKind.Automatic ? new TreeLayout(model).Build() : FromCoordinates(model);

    // ---- given coordinates -------------------------------------------------------------------

    private static DiagramLayout FromCoordinates(GridModel model)
    {
        var drawn = model.Diagram == DiagramKind.Drawn;
        var points = model.Buses.Select(b => new DiagramPoint(b.X, drawn ? b.Y : -b.Y)).ToArray();
        if (!drawn && model.Buses.All(b => Math.Abs(b.X) <= 180 && Math.Abs(b.Y) <= 90))
        {
            // Degrees: a degree of longitude is shorter than a degree of latitude.
            var shrink = Math.Cos(model.Buses.Average(b => b.Y) * Math.PI / 180);
            points = points.Select(p => p with { X = p.X * shrink }).ToArray();
        }

        // Short sections decide the scale, otherwise stations in a dense town would cover each other.
        var lengths = model.Branches.Select(b => Distance(points[b.From], points[b.To])).Where(d => d > 1e-9).Order().ToList();
        var scale = lengths.Count == 0 ? 1 : Column / lengths[lengths.Count / 4];
        var (left, top) = (points.Min(p => p.X), points.Min(p => p.Y));
        points = points.Select(p => new DiagramPoint((p.X - left) * scale, (p.Y - top) * scale)).ToArray();

        var sources = model.Substations.Select(s =>
        {
            var p = points[s.Bus];
            if (!drawn) return new DiagramSource(p.X, p.Y, p.Y);
            // A coupler joins the next section of the busbar, it is not a feeder that makes this one longer.
            var ends = model.SwitchesAt(s.Bus).Select(sw => model.Branches[model.Switches[sw].Branch]).Where(b => !b.Coupler)
                .Select(b => points[Other(b, s.Bus)].Y).DefaultIfEmpty(p.Y).ToList();
            return new DiagramSource(p.X, ends.Min() - 20, ends.Max() + 20);
        }).ToArray();

        var cables = model.Branches.Select(b =>
        {
            var (start, end) = (points[b.From], points[b.To]);
            if (drawn && b.Coupler && Coupling(b) is { } coupling) return coupling;
            // Feeders leave a drawn busbar at the height of their first station.
            if (drawn && model.Buses[b.From].IsSource) start = start with { Y = end.Y };
            else if (drawn && model.Buses[b.To].IsSource) end = end with { Y = start.Y };
            if (Distance(start, end) < 1) end = new DiagramPoint(start.X + 20, start.Y + 20);
            return new DiagramCable([[start, end]], []);
        }).ToArray();

        var switches = new DiagramPoint[model.Switches.Count];
        foreach (var b in model.Branches)
        {
            var line = cables[b.Index].Lines[0];
            var t = Math.Min(SwitchOffset / Distance(line[0], line[1]), 0.35);
            switches[b.SwitchFrom] = Between(line[0], line[1], t);
            switches[b.SwitchTo] = Between(line[0], line[1], 1 - t);
            if (line.Length == 4) switches[b.SwitchFrom] = switches[b.SwitchTo] = Between(line[1], line[2], 0.5);
        }
        return Finish(model, points, cables, switches, sources);

        // Sections drawn one under the other are joined end to end, sections side by side at mid height.
        DiagramCable? Coupling(Branch b)
        {
            if (!model.Buses[b.From].IsSource || !model.Buses[b.To].IsSource) return null;
            var (from, to) = (sources[model.Substations.First(s => s.Bus == b.From).Index], sources[model.Substations.First(s => s.Bus == b.To).Index]);
            // Beside the busbars, so it does not cross the name and voltage written above the lower one.
            if (Math.Abs(from.X - to.X) < 1)
            {
                var (y1, y2) = from.Top < to.Top ? (from.Bottom, to.Top) : (from.Top, to.Bottom);
                var x = from.X - 40;
                return new DiagramCable([[new(from.X, y1), new(x, y1), new(x, y2), new(to.X, y2)]], []);
            }
            var y = (Math.Max(from.Top, to.Top) + Math.Min(from.Bottom, to.Bottom)) / 2;
            return new DiagramCable([[new(from.X, y), new(to.X, y)]], []);
        }
    }

    // ---- automatic ---------------------------------------------------------------------------

    /// <summary>
    /// Every substation is a vertical busbar with its feeders as rows on both sides. The longest path of a
    /// feeder is a straight row, laterals drop to the rows below it.
    /// </summary>
    private sealed class TreeLayout(GridModel model)
    {
        private const double FirstColumn = 150;

        private readonly Topology _normal = Topology.Trace(model, model.NormalState());
        private readonly List<(int Bus, int Branch)>[] _children = new List<(int, int)>[model.Buses.Count];
        private readonly int[] _depth = new int[model.Buses.Count];
        private readonly int[] _column = new int[model.Buses.Count];
        private readonly int[] _row = new int[model.Buses.Count];
        private readonly int[] _side = new int[model.Buses.Count];
        private readonly bool[] _inTree = new bool[model.Branches.Count];
        private readonly DiagramPoint[] _points = new DiagramPoint[model.Buses.Count];
        private readonly DiagramCable[] _cables = new DiagramCable[model.Branches.Count];
        private readonly DiagramPoint[] _switches = new DiagramPoint[model.Switches.Count];

        public DiagramLayout Build()
        {
            for (var i = 0; i < _children.Length; i++) _children[i] = [];
            var order = _normal.Order.Where(n => !model.IsBranchNode(n)).ToList();
            foreach (var bus in order)
            {
                if (_normal.ParentSwitch[bus] is not (>= 0 and var sw)) continue;
                var branch = model.Branches[model.Switches[sw].Branch];
                _children[Other(branch, bus)].Add((bus, branch.Index));
                _inTree[branch.Index] = true;
            }
            for (var i = order.Count - 1; i >= 0; i--)
                _depth[order[i]] = _children[order[i]].Select(c => _depth[c.Bus] + 1).DefaultIfEmpty(0).Max();
            foreach (var list in _children) list.Sort((a, b) => (_depth[b.Bus], a.Branch).CompareTo((_depth[a.Bus], b.Branch)));

            var blocks = model.Substations.Select(Place).ToList();
            var sources = Pack(blocks);
            var ties = model.Branches.Where(b => !_inTree[b.Index]).ToList();
            foreach (var b in model.Branches.Where(b => _inTree[b.Index])) DrawTreeCable(b);
            DrawTies(ties, sources);
            return Finish(model, _points, _cables, _switches, sources);
        }

        private sealed record Block(Substation Substation, double Left, double Right, int Rows, int Ties)
        {
            public double Height => Math.Max(Rows, 1) * Row + Ties * 40 + 110;
        }

        private Block Place(Substation s)
        {
            int[] rows = [0, 0], columns = [0, 0];
            var feeders = _children[s.Bus].OrderBy(c => c.Branch).ToList();
            foreach (var (root, _) in feeders)
            {
                // Three feeders or fewer stay on one side, otherwise both sides are filled evenly.
                var side = feeders.Count > 3 && rows[1] < rows[0] ? 1 : 0;
                var skyline = new int[_depth[root] + 1];
                Array.Fill(skyline, rows[side] - 1);
                PlaceChain(root, 0, rows[side], side, skyline);
                rows[side] = skyline.Max() + 1;
                columns[side] = Math.Max(columns[side], skyline.Length);
            }
            var ties = model.SwitchesAt(s.Bus).Count(sw => !_inTree[model.Switches[sw].Branch]);
            return new Block(s, columns[1] == 0 ? 70 : FirstColumn + columns[1] * Column, FirstColumn + columns[0] * Column, rows.Max(), ties);
        }

        /// <param name="skyline">Lowest used row per column.</param>
        private void PlaceChain(int first, int column, int row, int side, int[] skyline)
        {
            var chain = new List<int>();
            for (var bus = first; ; bus = _children[bus][0].Bus)
            {
                (_column[bus], _row[bus], _side[bus]) = (column + chain.Count, row, side);
                skyline[column + chain.Count] = Math.Max(skyline[column + chain.Count], row);
                chain.Add(bus);
                if (_children[bus].Count == 0) break;
            }
            // From the far end backwards: a lateral then never crosses one that starts further out.
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                foreach (var (lateral, _) in _children[chain[i]].Skip(1))
                {
                    var below = skyline.Skip(column + i).Take(_depth[lateral] + 1).Max() + 1;
                    PlaceChain(lateral, column + i, below, side, skyline);
                }
            }
        }

        /// <summary>Puts the substations on shelves so that the whole drawing is about twice as wide as high.</summary>
        private DiagramSource[] Pack(List<Block> blocks)
        {
            const double gap = 120;
            var width = Math.Max(blocks.Max(b => b.Left + b.Right), Math.Sqrt(2 * blocks.Sum(b => (b.Left + b.Right + gap) * (b.Height + gap))));
            var sources = new DiagramSource[model.Substations.Count];
            double x = 0, y = 0, shelf = 0;
            foreach (var block in blocks)
            {
                if (x > 0 && x + block.Left + block.Right > width) (x, y, shelf) = (0, y + shelf + gap, 0);
                var bar = x + block.Left;
                var top = y + 80;
                foreach (var bus in Subtree(block.Substation.Bus))
                {
                    var sign = _side[bus] == 0 ? 1 : -1;
                    _points[bus] = new DiagramPoint(bar + sign * (FirstColumn + _column[bus] * Column), top + _row[bus] * Row);
                }
                var feeders = _children[block.Substation.Bus].Select(c => _points[c.Bus].Y).DefaultIfEmpty(top).ToList();
                sources[block.Substation.Index] = new DiagramSource(bar, top - 20, feeders.Max() + 20 + block.Ties * 40);
                _points[block.Substation.Bus] = new DiagramPoint(bar, (top + feeders.Max()) / 2);
                x += block.Left + block.Right + gap;
                shelf = Math.Max(shelf, block.Height);
            }
            return sources;
        }

        private IEnumerable<int> Subtree(int root)
        {
            var stack = new Stack<int>(_children[root].Select(c => c.Bus));
            while (stack.TryPop(out var bus))
            {
                yield return bus;
                foreach (var (child, _) in _children[bus]) stack.Push(child);
            }
        }

        private void DrawTreeCable(Branch b)
        {
            var parent = _children[b.From].Any(c => c.Branch == b.Index) ? b.From : b.To;
            var child = Other(b, parent);
            var (p, c) = (_points[parent], _points[child]);
            var (near, far) = parent == b.From ? (b.SwitchFrom, b.SwitchTo) : (b.SwitchTo, b.SwitchFrom);
            var index = _children[parent].FindIndex(x => x.Branch == b.Index);
            DiagramPoint[] line;
            if (model.Buses[parent].IsSource || index == 0)
            {
                if (model.Buses[parent].IsSource) p = p with { Y = c.Y };
                line = [p, c];
                var sign = Math.Sign(c.X - p.X);
                _switches[near] = p with { X = p.X + sign * SwitchOffset };
                _switches[far] = c with { X = c.X - sign * SwitchOffset };
            }
            else
            {
                // Further laterals of the same station run beside the first one.
                var step = Math.Min(SideStep, 80.0 / _children[parent].Count);
                var x = p.X - (_side[parent] == 0 ? 1 : -1) * step * (index - 1);
                line = index == 1 ? [p, c] : [p, new(x, p.Y + 18), new(x, c.Y - 18), c];
                _switches[near] = new(x, p.Y + SwitchOffset);
                _switches[far] = new(x, c.Y - SwitchOffset);
            }
            _cables[b.Index] = new DiagramCable([line], []);
        }

        private void DrawTies(List<Branch> ties, DiagramSource[] sources)
        {
            var count = new int[model.Buses.Count];
            foreach (var b in ties) { count[b.From]++; count[b.To]++; }
            var used = new int[model.Buses.Count];
            foreach (var b in ties)
            {
                var (first, label1) = Stub(b.From, b.SwitchFrom);
                var (second, label2) = Stub(b.To, b.SwitchTo);
                _cables[b.Index] = new DiagramCable([first, second], [new(label1, b.To), new(label2, b.From)]);
            }

            (DiagramPoint[] Line, DiagramPoint Label) Stub(int bus, int sw)
            {
                var k = used[bus]++;
                if (model.Buses[bus].IsSource)
                {
                    var s = sources[_normal.NodeSubstation[bus]];
                    var y = s.Bottom - 20 - (count[bus] - 1 - k) * 40;
                    _switches[sw] = new(s.X + SwitchOffset, y);
                    return ([new(s.X, y), new(s.X + 50, y)], new(s.X + 56, y + 4));
                }
                var p = _points[bus];
                var step = Math.Min(SideStep, 80.0 / count[bus]);
                var x = p.X + (_side[bus] == 0 ? 1 : -1) * step * (k + 1);
                // Labels run to the right, so each passes above the stubs on its right.
                var top = p.Y - 44 - Math.Min(3, _side[bus] == 0 ? count[bus] - 1 - k : k) * 14;
                _switches[sw] = new(x, p.Y - SwitchOffset);
                return ([p, new(x, p.Y - 16), new(x, top)], new(x + 5, top + 5));
            }
        }
    }

    // ---- common ------------------------------------------------------------------------------

    private static DiagramLayout Finish(GridModel model, DiagramPoint[] buses, DiagramCable[] cables, DiagramPoint[] switches, DiagramSource[] sources)
    {
        var all = cables.SelectMany(c => c.Lines).SelectMany(l => l).Concat(buses)
            .Concat(sources.SelectMany(s => new[] { new DiagramPoint(s.X, s.Top - 30), new DiagramPoint(s.X, s.Bottom) })).ToList();
        double left = all.Min(p => p.X) - 70, top = all.Min(p => p.Y) - 30, right = all.Max(p => p.X) + 70, bottom = all.Max(p => p.Y) + 50;
        return new DiagramLayout
        {
            Buses = buses, Cables = cables, Switches = switches, Sources = sources,
            FeederColour = ColourFeeders(model), Bounds = new(left, top, right - left, bottom - top),
        };
    }

    /// <summary>Greedy map colouring, most constrained feeder first.</summary>
    private static int[] ColourFeeders(GridModel model)
    {
        var n = model.Feeders.Count;
        var colour = new int[n];
        if (n <= FeederColours) return [.. Enumerable.Range(0, n)];

        var normal = Topology.Trace(model, model.NormalState());
        var neighbours = Enumerable.Range(0, n).Select(_ => new HashSet<int>()).ToArray();
        foreach (var s in model.Switches)
        {
            var (a, b) = (normal.NodeFeeder[s.Bus], normal.NodeFeeder[model.BranchNode(s.Branch)]);
            if (a < 0 || b < 0 || a == b) continue;
            neighbours[a].Add(b);
            neighbours[b].Add(a);
        }

        Array.Fill(colour, -1);
        for (var i = 0; i < n; i++)
        {
            var next = Enumerable.Range(0, n).Where(f => colour[f] < 0)
                .MaxBy(f => (neighbours[f].Select(x => colour[x]).Where(c => c >= 0).Distinct().Count(), neighbours[f].Count, -f));
            // Where four colours are not enough, the least disturbing repetition wins. Then spread evenly.
            colour[next] = Enumerable.Range(0, FeederColours).MinBy(c =>
                (neighbours[next].Count(x => colour[x] == c), next > 0 && colour[next - 1] == c ? 1 : 0, colour.Count(x => x == c)));
        }
        return colour;
    }

    private static int Other(Branch b, int bus) => b.From == bus ? b.To : b.From;
    private static double Distance(DiagramPoint a, DiagramPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
    private static DiagramPoint Between(DiagramPoint a, DiagramPoint b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
}
