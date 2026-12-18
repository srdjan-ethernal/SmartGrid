using System.Globalization;
using System.Text;
using SmartGrid.Core;

namespace SmartGrid.Web.Components.Grid;

/// <summary>
/// The paths of a large network seen whole. Points are rounded to about a pixel, and what then falls on the same place is drawn once:
/// a whole utility would otherwise send tens of thousands of short lines that nobody can tell apart at that size. The paths are kept
/// until the view or the drawn elements change, because the state changes often and the shape of the network seldom.
/// </summary>
public sealed class OverviewPaths
{
    public const double Pixels = 1600, CrowdedPixels = 400;
    /// <summary>From so many stations in view the overview is drawn coarser still, about four pixels a step.</summary>
    public const int ManyInView = 5000;
    private const int Kept = 64;

    private readonly Dictionary<(DiagramRect View, string Kind, long Hash, int Count), string> _paths = [];

    public static double Grain(DiagramRect view, int inView) => view.Width / (inView > ManyInView ? CrowdedPixels : Pixels);

    /// <param name="ids">What is drawn, to know when it changes.</param>
    public string Memo(DiagramRect view, string kind, IEnumerable<int> ids, Func<string> build)
    {
        var (hash, count) = (17L, 0);
        foreach (var id in ids) (hash, count) = (unchecked(hash * 31 + id), count + 1);
        var key = (view, kind, hash, count);
        if (_paths.TryGetValue(key, out var path)) return path;
        if (_paths.Count > Kept) _paths.Clear();
        return _paths[key] = build();
    }

    public static string Lines(IEnumerable<DiagramPoint[]> lines, double grain)
    {
        var seen = new HashSet<(long, long, long, long)>();
        var path = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            var last = Cell(line[0], grain);
            var open = false;
            for (var i = 1; i < line.Length; i++)
            {
                var next = Cell(line[i], grain);
                if (next == last) continue;
                var key = last.CompareTo(next) < 0 ? (last.X, last.Y, next.X, next.Y) : (next.X, next.Y, last.X, last.Y);
                if (seen.Add(key))
                {
                    if (!open) path.Append('M').Append(N(last.X * grain)).Append(' ').Append(N(last.Y * grain));
                    path.Append('L').Append(N(next.X * grain)).Append(' ').Append(N(next.Y * grain));
                    open = true;
                }
                else open = false;
                last = next;
            }
        }
        return path.ToString();
    }

    public static string Dots(IEnumerable<DiagramPoint> points, double grain)
    {
        var seen = new HashSet<(long, long)>();
        var path = new StringBuilder();
        foreach (var p in points)
            if (Cell(p, grain) is var c && seen.Add(c)) path.Append('M').Append(N(c.X * grain)).Append(' ').Append(N(c.Y * grain)).Append("h0");
        return path.ToString();
    }

    private static (long X, long Y) Cell(DiagramPoint p, double grain) => ((long)Math.Round(p.X / grain), (long)Math.Round(p.Y / grain));

    private static string N(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
