namespace SmartGrid.Core;

/// <summary>A square map tile of the Web Mercator grid, and where it lies in the picture.</summary>
public sealed record MapTile(int Zoom, int X, int Y, DiagramRect Area);

/// <summary>
/// Where the busbars are on a map. A section follows its route, or is a straight line between its ends when the route is not
/// known. Distances are kept in the picture, unlike in the one-line diagram. The 110 and 35 kV network is on it where its
/// places are known.
/// </summary>
public sealed class MapLayout
{
    /// <summary>A point of the picture is (Mercator or metres − left and top) × scale.</summary>
    private readonly double _scale, _left, _top;

    /// <summary>Tiles a view is about as wide as. Tiles are 256 pixels, the map a little more than a thousand.</summary>
    private const double TilesAcross = 5;
    public const int MaxZoom = 19;

    /// <summary>The turning points of each section, between its ends; empty for a straight one.</summary>
    private readonly DiagramPoint[][] _turns;

    private readonly DiagramPoint[][] _supplyTurns;

    private MapLayout(DiagramPoint[] buses, DiagramPoint[][] turns, DiagramPoint?[] supplyBuses, DiagramPoint[][] supplyTurns,
        DiagramRect bounds, bool degrees, double scale, double left, double top, double unitsPerMetre)
    {
        (Buses, _turns, SupplyBuses, _supplyTurns, Bounds, Degrees, _scale, _left, _top, UnitsPerMetre) =
            (buses, turns, supplyBuses, supplyTurns, bounds, degrees, scale, left, top, unitsPerMetre);
    }

    /// <summary>Busbars of the 110 and 35 kV network, null where the place is not known.</summary>
    public DiagramPoint?[] SupplyBuses { get; }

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
        DiagramPoint Project(DiagramPoint p) => degrees ? Mercator(p) : new DiagramPoint(p.X, -p.Y);
        var points = places.Select(p => Project(p!.Value)).ToArray();
        // A place in other units than the rest of the network would be somewhere else entirely.
        bool Fits(DiagramPoint p) => (Math.Abs(p.X) <= 180 && Math.Abs(p.Y) <= 85) == degrees;
        var above = model.SupplyPlaces.Select(p => p is { } x && Fits(x) ? Project(x) : (DiagramPoint?)null).ToArray();
        var all = points.Concat(above.OfType<DiagramPoint>()).ToList();

        // Short sections decide the scale, as in the diagram, so stations in a dense town do not cover each other.
        var lengths = model.Branches.Where(b => !b.Coupler).Select(b => Distance(points[b.From], points[b.To])).Where(d => d > 1e-12).Order().ToList();
        var (left, top) = (all.Min(p => p.X), all.Min(p => p.Y));
        var (width, height) = (all.Max(p => p.X) - left, all.Max(p => p.Y) - top);
        var scale = lengths.Count > 0 ? DiagramLayout.Column / lengths[lengths.Count / 4] : Math.Max(width, height) > 0 ? 1000 / Math.Max(width, height) : 1;
        DiagramPoint Picture(DiagramPoint p) => new((p.X - left) * scale, (p.Y - top) * scale);
        points = [.. points.Select(Picture)];
        var turns = new DiagramPoint[model.Branches.Count][];
        Array.Fill(turns, []);
        foreach (var r in model.Routes.Where(r => r.Branch >= 0 && r.Branch < turns.Length)) turns[r.Branch] = [.. r.Points.Select(p => Picture(Project(p)))];
        above = [.. above.Select(p => p is { } x ? Picture(x) : (DiagramPoint?)null)];
        var supplyTurns = new DiagramPoint[model.Supply?.Elements.Count ?? 0][];
        Array.Fill(supplyTurns, []);
        foreach (var r in model.SupplyRoutes.Where(r => r.Branch >= 0 && r.Branch < supplyTurns.Length && r.Points.All(Fits)))
            supplyTurns[r.Branch] = [.. r.Points.Select(p => Picture(Project(p)))];

        var latitude = degrees ? places.Average(p => p!.Value.Y) * Math.PI / 180 : 0;
        var perMetre = degrees ? scale / (EarthCircumference * Math.Cos(latitude)) : scale;
        // At least a kilometre around a single station, and room for the names at the edges.
        var (w, h) = (Math.Max(width * scale, 1000 * perMetre) + 2 * Margin, Math.Max(height * scale, 600 * perMetre) + 2 * Margin);
        var bounds = new DiagramRect(-(w - width * scale) / 2, -(h - height * scale) / 2, w, h).Framed(0.04);
        return new MapLayout(points, turns, above, supplyTurns, bounds, degrees, scale, left, top, perMetre);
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

    /// <summary>
    /// The coordinates of the network at a point of the picture, as the data hold them: degrees to seven decimals,
    /// about a centimetre, or metres to a centimetre.
    /// </summary>
    public DiagramPoint Place(DiagramPoint picture)
    {
        var (x, y) = (picture.X / _scale + _left, picture.Y / _scale + _top);
        if (!Degrees) return new(Math.Round(x, 2), Math.Round(-y, 2));
        var latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI;
        return new(Math.Round(x * 360 - 180, 7), Math.Round(latitude, 7));
    }

    /// <summary>A place in the coordinates of the network on the picture. Null when it is in other units than the network.</summary>
    public DiagramPoint? Picture(DiagramPoint place)
    {
        if (!double.IsFinite(place.X + place.Y) || (Math.Abs(place.X) <= 180 && Math.Abs(place.Y) <= 85) != Degrees) return null;
        var p = Degrees ? Mercator(place) : new DiagramPoint(place.X, -place.Y);
        return new((p.X - _left) * _scale, (p.Y - _top) * _scale);
    }

    /// <summary>A route much longer or shorter than the section says that one of them is wrong.</summary>
    public static bool Differs(double routeKm, double lengthKm) => routeKm > lengthKm * 1.2 + 0.05 || routeKm < lengthKm / 2 - 0.05;

    /// <summary>The length of a line of the picture, such as a route being drawn.</summary>
    public double Metres(IEnumerable<DiagramPoint> line) => Length([.. line]) / UnitsPerMetre;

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
        return Along(model.Branches[element.Index], 0.5);
    }

    /// <summary>The section on the map, from the station at its start through its turning points to the one at its end.</summary>
    public DiagramPoint[] Line(Branch b) => [Buses[b.From], .. _turns[b.Index], Buses[b.To]];

    /// <summary>The turning points alone, empty for a straight section.</summary>
    public IReadOnlyList<DiagramPoint> Turns(int branch) => _turns[branch];

    /// <summary>The point at this share of the length of the section on the map.</summary>
    public DiagramPoint Along(Branch b, double share)
    {
        var line = Line(b);
        var wanted = share * Length(line);
        for (var i = 1; i < line.Length; i++)
        {
            var step = Distance(line[i - 1], line[i]);
            if (step >= wanted && step > 0) return new(line[i - 1].X + (line[i].X - line[i - 1].X) * wanted / step, line[i - 1].Y + (line[i].Y - line[i - 1].Y) * wanted / step);
            wanted -= step;
        }
        return line[^1];
    }

    /// <summary>The first point of the section seen from one of its stations: the other station, or the nearest turning point.</summary>
    public DiagramPoint Toward(Branch b, int bus)
    {
        var turns = _turns[b.Index];
        return bus == b.From ? turns.Length > 0 ? turns[0] : Buses[b.To] : turns.Length > 0 ? turns[^1] : Buses[b.From];
    }

    /// <summary>A 110 or 35 kV line along its route, null when the place of one of its ends is not known.</summary>
    public DiagramPoint[]? SupplyLine(SupplyElement e) =>
        SupplyBuses.ElementAtOrDefault(e.From) is { } from && e.Kind != SupplyKind.Substation && SupplyBuses.ElementAtOrDefault(e.To) is { } to
            ? [from, .. _supplyTurns[e.Index], to] : null;

    /// <summary>Metres along the route, or as the crow flies between the stations when there is none.</summary>
    public double RouteMetres(Branch b) => Length(Line(b)) / UnitsPerMetre;

    private static double Length(DiagramPoint[] line)
    {
        var sum = 0.0;
        for (var i = 1; i < line.Length; i++) sum += Distance(line[i - 1], line[i]);
        return sum;
    }

    /// <summary>As the crow flies. Roads are longer.</summary>
    public double Metres(DiagramPoint a, DiagramPoint b) => Distance(a, b) / UnitsPerMetre;

    private static double Distance(DiagramPoint a, DiagramPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}
