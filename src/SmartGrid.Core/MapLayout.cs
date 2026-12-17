namespace SmartGrid.Core;

/// <summary>A square map tile of the Web Mercator grid, and where it lies in the picture.</summary>
public sealed record MapTile(int Zoom, int X, int Y, DiagramRect Area);

/// <summary>
/// Where the busbars are on a map. The routes of cables are not known, so a section is drawn as a straight line between its
/// ends. Distances are kept in the picture, unlike in the one-line diagram.
/// </summary>
public sealed class MapLayout
{
    /// <summary>A point of the picture is (Mercator or metres − left and top) × scale.</summary>
    private readonly double _scale, _left, _top;

    /// <summary>Tiles a view is about as wide as. Tiles are 256 pixels, the map a little more than a thousand.</summary>
    private const double TilesAcross = 5;
    public const int MaxZoom = 19;

    private MapLayout(DiagramPoint[] buses, DiagramRect bounds, bool degrees, double scale, double left, double top, double unitsPerMetre)
    {
        (Buses, Bounds, Degrees, _scale, _left, _top, UnitsPerMetre) = (buses, bounds, degrees, scale, left, top, unitsPerMetre);
    }

    public DiagramPoint[] Buses { get; }
    public DiagramRect Bounds { get; }
    /// <summary>The coordinates are degrees of WGS 84, so map tiles can be laid under the network. Metres of a national grid cannot.</summary>
    public bool Degrees { get; }
    /// <summary>For the scale bar.</summary>
    public double UnitsPerMetre { get; }

    /// <summary>Null when a busbar has no place on the map.</summary>
    public static MapLayout? Create(GridModel model)
    {
        var places = model.Buses.Select(model.MapPlace).ToArray();
        if (places.Length == 0 || places.Any(p => p is null)) return null;
        var degrees = places.All(p => Math.Abs(p!.Value.X) <= 180 && Math.Abs(p.Value.Y) <= 85);
        // Degrees go to Web Mercator in fractions of the width of the world, as tiles do. Metres stay as they are, north up.
        var points = places.Select(p => degrees ? Mercator(p!.Value) : new DiagramPoint(p!.Value.X, -p.Value.Y)).ToArray();

        // Short sections decide the scale, as in the diagram, so stations in a dense town do not cover each other.
        var lengths = model.Branches.Where(b => !b.Coupler).Select(b => Distance(points[b.From], points[b.To])).Where(d => d > 1e-12).Order().ToList();
        var (left, top) = (points.Min(p => p.X), points.Min(p => p.Y));
        var (width, height) = (points.Max(p => p.X) - left, points.Max(p => p.Y) - top);
        var scale = lengths.Count > 0 ? DiagramLayout.Column / lengths[lengths.Count / 4] : Math.Max(width, height) > 0 ? 1000 / Math.Max(width, height) : 1;
        points = [.. points.Select(p => new DiagramPoint((p.X - left) * scale, (p.Y - top) * scale))];

        var latitude = degrees ? places.Average(p => p!.Value.Y) * Math.PI / 180 : 0;
        var perMetre = degrees ? scale / (EarthCircumference * Math.Cos(latitude)) : scale;
        // At least a kilometre around a single station, and room for the names at the edges.
        var (w, h) = (Math.Max(width * scale, 1000 * perMetre) + 2 * Margin, Math.Max(height * scale, 600 * perMetre) + 2 * Margin);
        var bounds = new DiagramRect(-(w - width * scale) / 2, -(h - height * scale) / 2, w, h).Framed(0.04);
        return new MapLayout(points, bounds, degrees, scale, left, top, perMetre);
    }

    /// <summary>Map tiles that cover the area, of the zoom that suits a view of this width. None when the coordinates are not degrees.</summary>
    public IReadOnlyList<MapTile> Tiles(DiagramRect area, double viewWidth)
    {
        if (!Degrees) return [];
        var zoom = Math.Clamp((int)Math.Round(Math.Log2(TilesAcross * _scale / viewWidth)), 0, MaxZoom);
        var count = 1 << zoom;
        int Cell(double picture, double origin) => Math.Clamp((int)Math.Floor((picture / _scale + origin) * count), 0, count - 1);
        var size = _scale / count;
        var tiles = new List<MapTile>();
        for (var y = Cell(area.Y, _top); y <= Cell(area.Y + area.Height, _top); y++)
            for (var x = Cell(area.X, _left); x <= Cell(area.X + area.Width, _left); x++)
                tiles.Add(new(zoom, x, y, new(((double)x / count - _left) * _scale, ((double)y / count - _top) * _scale, size, size)));
        return tiles;
    }

    /// <summary>A length that is easy to read and takes about a sixth of the view.</summary>
    public (double Metres, double Units) ScaleBar(DiagramRect view)
    {
        var wanted = view.Width / 6 / UnitsPerMetre;
        var step = Math.Pow(10, Math.Floor(Math.Log10(wanted)));
        var metres = new[] { 1, 2, 5, 10 }.Select(f => f * step).Last(m => m <= wanted);
        return (metres, metres * UnitsPerMetre);
    }

    private const double EarthCircumference = 40_075_016.686;
    private const double Margin = 90;

    private static DiagramPoint Mercator(DiagramPoint degrees)
    {
        var latitude = degrees.Y * Math.PI / 180;
        return new((degrees.X + 180) / 360, (1 - Math.Log(Math.Tan(latitude) + 1 / Math.Cos(latitude)) / Math.PI) / 2);
    }

    /// <summary>Where work on the element happens: the station, the middle of the section, the station of the switch.</summary>
    public DiagramPoint At(GridModel model, GridElement element)
    {
        if (element.Kind == ElementKind.Station) return Buses[element.Index];
        if (element.Kind == ElementKind.Switch) return Buses[model.Switches[element.Index].Bus];
        var (from, to) = (Buses[model.Branches[element.Index].From], Buses[model.Branches[element.Index].To]);
        return new((from.X + to.X) / 2, (from.Y + to.Y) / 2);
    }

    /// <summary>As the crow flies. Roads are longer.</summary>
    public double Metres(DiagramPoint a, DiagramPoint b) => Distance(a, b) / UnitsPerMetre;

    private static double Distance(DiagramPoint a, DiagramPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
