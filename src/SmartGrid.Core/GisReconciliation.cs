using System.Globalization;
using System.Text.Json;

namespace SmartGrid.Core;

/// <summary>A station or a section as the GIS has it.</summary>
/// <param name="Points">A station has one, a section its whole line, ends included. In the units of the network.</param>
public sealed record GisFeature(bool Station, string Id, string? Name, IReadOnlyList<DiagramPoint> Points, string? From, string? To, double? LengthKm);

public enum GisDifferenceKind
{
    /// <summary>In the GIS, not in the network.</summary>
    OnlyInGis,
    /// <summary>In the network, not in the GIS.</summary>
    OnlyInNetwork,
    Name,
    Position,
    Length,
    Route,
    /// <summary>A section connects other stations.</summary>
    Ends,
}

/// <param name="Data">What is taken over when the difference is accepted: a point, a length or a line, as numbers.</param>
/// <param name="CanApply">Can be taken into the network as it is; the rest needs a new import of the network.</param>
public sealed record GisDifference(GisDifferenceKind Kind, string Element, string Ours, string Theirs, double[] Data, bool CanApply)
{
    /// <summary>The same difference found again is the same row; a rejected one is not offered again.</summary>
    public string Key => $"{Kind}|{Element}|{Theirs}";
}

/// <summary>
/// Compares the network with an export of the GIS: which stations and sections exist, their names, places, lengths, routes and
/// ends. The GIS decides where things are; the DMS keeps the electrical data, which a GIS seldom has. Name, place, length and
/// route can be taken over from the GIS as they are. A missing element or other ends need a new import of the network, because
/// cable types, switches and loads come from there.
/// </summary>
public static class GisReconciliation
{
    /// <summary>Places closer than this are the same.</summary>
    public const double SameMetres = 5;
    /// <summary>Lengths that differ less than this share, or less than 10 m, are the same.</summary>
    public const double SameLength = 0.02;
    /// <summary>Below this share of the network found in the export, the export is taken to be of one area only.</summary>
    public const double Partial = 0.5;
    public const int MostDifferences = 5000;

    /// <summary>
    /// GeoJSON: points with <c>vrsta</c> "stanica", lines with <c>vrsta</c> "deonica", <c>od</c> and <c>do</c> (the stations at its ends),
    /// both with <c>sifra</c> and optionally <c>naziv</c>; a section may have <c>duzina_km</c>, otherwise its line is measured.
    /// Coordinates are in the units of the network: degrees when the network is in degrees, otherwise metres of its grid.
    /// </summary>
    public static (IReadOnlyList<GisFeature> Features, IReadOnlyList<string> Problems) Read(Stream stream)
    {
        var problems = new List<string>();
        var features = new List<GisFeature>();
        JsonDocument document;
        try { document = JsonDocument.Parse(stream); }
        catch (JsonException) { return ([], [L("Datoteka nije ispravan GeoJSON.")]); }
        using (document)
        {
            if (!document.RootElement.TryGetProperty("features", out var list) || list.ValueKind != JsonValueKind.Array)
                return ([], [L("U datoteci nema liste „features“.")]);
            var number = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in list.EnumerateArray())
            {
                number++;
                if (!f.TryGetProperty("properties", out var p) || p.ValueKind != JsonValueKind.Object) continue;
                var kind = Text(p, "vrsta")?.ToLowerInvariant();
                if (kind is not ("stanica" or "deonica")) continue; // other layers of the GIS
                var id = Text(p, "sifra");
                if (id is null) { problems.Add(L($"Objekat {number}: nema šifru.")); continue; }
                if (!seen.Add((kind == "stanica" ? "S|" : "D|") + id)) { problems.Add(L($"Šifra {id} je upisana dva puta.")); continue; }
                var points = Points(f);
                var station = kind == "stanica";
                if (station ? points.Count != 1 : points.Count < 2) { problems.Add(L($"{(station ? L("Stanica") : L("Deonica"))} {id}: nema ispravnu geometriju.")); continue; }
                double? km = p.TryGetProperty("duzina_km", out var l) && l.ValueKind == JsonValueKind.Number && l.GetDouble() > 0 ? l.GetDouble() : null;
                features.Add(new(station, id, Text(p, "naziv"), points, Text(p, "od"), Text(p, "do"), km));
            }
        }
        return (features, problems);
    }

    private static string? Text(JsonElement p, string name) => p.TryGetProperty(name, out var v) ? v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()?.Trim() is { Length: > 0 } s ? s : null,
        JsonValueKind.Number => v.GetRawText(),
        _ => null,
    } : null;

    private static List<DiagramPoint> Points(JsonElement feature)
    {
        if (!feature.TryGetProperty("geometry", out var g) || g.ValueKind != JsonValueKind.Object || !g.TryGetProperty("coordinates", out var c)) return [];
        static DiagramPoint? One(JsonElement e) => e.ValueKind == JsonValueKind.Array && e.GetArrayLength() >= 2
            && e[0].ValueKind == JsonValueKind.Number && e[1].ValueKind == JsonValueKind.Number ? new DiagramPoint(e[0].GetDouble(), e[1].GetDouble()) : null;
        var type = g.TryGetProperty("type", out var t) ? t.GetString() : null;
        return type switch
        {
            "Point" => One(c) is { } p ? [p] : [],
            "LineString" when c.ValueKind == JsonValueKind.Array => c.EnumerateArray().Select(One).OfType<DiagramPoint>().ToList(),
            // A line in parts is joined in order.
            "MultiLineString" when c.ValueKind == JsonValueKind.Array => c.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array)
                .SelectMany(x => x.EnumerateArray().Select(One).OfType<DiagramPoint>()).ToList(),
            _ => [],
        };
    }

    public static (IReadOnlyList<GisDifference> Differences, string? Note) Compare(GridModel model, IReadOnlyList<GisFeature> features)
    {
        var degrees = model.Map?.Degrees ?? features.SelectMany(f => f.Points).All(p => Math.Abs(p.X) <= 180 && Math.Abs(p.Y) <= 90);
        var differences = new List<GisDifference>();
        var stations = features.Where(f => f.Station).ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        var sections = features.Where(f => !f.Station).ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);
        var buses = model.Buses.Where(b => !b.IsSource).ToList();
        var branches = model.Branches.Where(b => !b.Coupler).ToList();

        foreach (var b in buses)
        {
            if (!stations.TryGetValue(b.Id, out var f)) continue;
            if (f.Name is { } name && name != b.Name) differences.Add(new(GisDifferenceKind.Name, b.Id, b.Name, name, [], true));
            var theirs = f.Points[0];
            if (model.MapPlace(b) is not { } ours || Metres(ours, theirs, degrees) > SameMetres)
                differences.Add(new(GisDifferenceKind.Position, b.Id, model.MapPlace(b) is { } o ? Place(o) : "nema mesta na mapi", Place(theirs), [theirs.X, theirs.Y], true));
        }
        foreach (var b in branches)
        {
            if (!sections.TryGetValue(b.Id, out var f)) continue;
            var (from, to) = (model.Buses[b.From].Id, model.Buses[b.To].Id);
            if (f.From is { } a && f.To is { } z && !(Same(a, from) && Same(z, to) || Same(a, to) && Same(z, from)))
            {
                differences.Add(new(GisDifferenceKind.Ends, b.Id, $"{from} – {to}", $"{a} – {z}", [], false));
                continue;
            }
            var line = f.Points.ToList();
            // The GIS may draw the line the other way.
            if (Same(f.From, to) || f.From is null && model.MapPlace(model.Buses[b.To]) is { } end && model.MapPlace(model.Buses[b.From]) is { } start
                && Metres(line[0], end, degrees) < Metres(line[0], start, degrees)) line.Reverse();
            var km = f.LengthKm ?? Length(line, degrees) / 1000;
            if (Math.Abs(km - b.LengthKm) > Math.Max(0.01, SameLength * b.LengthKm))
                differences.Add(new(GisDifferenceKind.Length, b.Id, Km(b.LengthKm), Km(km) + (f.LengthKm is null ? " po trasi" : ""), [km], true));
            var turns = line.Count > 2 ? line[1..^1] : [];
            var ours = model.RouteOf(b.Index);
            if (turns.Count > 0 && (ours.Count != turns.Count || ours.Zip(turns).Any(x => Metres(x.First, x.Second, degrees) > SameMetres)))
                differences.Add(new(GisDifferenceKind.Route, b.Id, ours.Count == 0 ? "prava linija" : $"{ours.Count} prelomnih tačaka", $"{turns.Count} prelomnih tačaka",
                    [.. turns.SelectMany(p => new[] { p.X, p.Y })], true));
        }

        var busIds = buses.Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var branchIds = branches.Select(b => b.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in features.Where(f => !(f.Station ? busIds : branchIds).Contains(f.Id)))
            differences.Add(new(GisDifferenceKind.OnlyInGis, f.Id, "", f.Station ? $"stanica {f.Name ?? f.Id}" : $"deonica {f.From} – {f.To}", [], false));
        var found = buses.Count(b => stations.ContainsKey(b.Id)) + branches.Count(b => sections.ContainsKey(b.Id));
        string? note = null;
        if (found < Partial * (buses.Count + branches.Count))
            note = L($"Izvoz sadrži samo {found} od {buses.Count + branches.Count} stanica i deonica mreže, pa se smatra izvozom jedne oblasti: ono čega u njemu nema se ne prijavljuje.");
        else
        {
            foreach (var b in buses.Where(b => !stations.ContainsKey(b.Id))) differences.Add(new(GisDifferenceKind.OnlyInNetwork, b.Id, $"stanica {b.Name}", "", [], false));
            foreach (var b in branches.Where(b => !sections.ContainsKey(b.Id)))
                differences.Add(new(GisDifferenceKind.OnlyInNetwork, b.Id, $"deonica {model.Buses[b.From].Id} – {model.Buses[b.To].Id}", "", [], false));
        }
        if (differences.Count > MostDifferences)
        {
            note = (note is null ? "" : note + " ") + L($"Razlika je {differences.Count}; prikazano je prvih {MostDifferences}. Verovatno se šifre u GIS-u i u mreži ne poklapaju.");
            differences = differences.Take(MostDifferences).ToList();
        }
        return (differences, note);

        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The network with the accepted differences that can be taken over. Everything else stays as it is.</summary>
    public static GridModel Apply(GridModel model, IReadOnlyCollection<GisDifference> accepted)
    {
        var buses = model.Buses.ToArray();
        var branches = model.Branches.ToArray();
        var routes = model.Routes.ToDictionary(r => r.Branch);
        var busOf = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        var branchOf = model.Branches.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        var geographic = model.Diagram == DiagramKind.Geographic;
        foreach (var d in accepted.Where(d => d.CanApply))
        {
            switch (d.Kind)
            {
                case GisDifferenceKind.Name when busOf.TryGetValue(d.Element, out var i):
                    buses[i] = buses[i] with { Name = d.Theirs };
                    break;
                case GisDifferenceKind.Position when busOf.TryGetValue(d.Element, out var i) && d.Data.Length == 2:
                    buses[i] = geographic ? buses[i] with { X = d.Data[0], Y = d.Data[1] } : buses[i] with { MapX = d.Data[0], MapY = d.Data[1] };
                    break;
                case GisDifferenceKind.Length when branchOf.TryGetValue(d.Element, out var i) && d.Data.Length == 1:
                    branches[i] = branches[i] with { LengthKm = d.Data[0] };
                    break;
                case GisDifferenceKind.Route when branchOf.TryGetValue(d.Element, out var i) && d.Data.Length % 2 == 0:
                    routes[i] = new(i, [.. d.Data.Chunk(2).Select(p => new DiagramPoint(p[0], p[1]))]);
                    break;
            }
        }
        return model.WithBuses(buses).WithBranches(branches).WithRoutes([.. routes.Values.OrderBy(r => r.Branch)]);
    }

    /// <summary>On the ground: degrees as on a sphere, grids as they are.</summary>
    public static double Metres(DiagramPoint a, DiagramPoint b, bool degrees)
    {
        if (!degrees) return Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
        const double earth = 6_371_000;
        var (la1, la2) = (a.Y * Math.PI / 180, b.Y * Math.PI / 180);
        var x = (b.X - a.X) * Math.PI / 180 * Math.Cos((la1 + la2) / 2);
        return Math.Sqrt(x * x + (la2 - la1) * (la2 - la1)) * earth;
    }

    private static double Length(IReadOnlyList<DiagramPoint> line, bool degrees)
    {
        var sum = 0.0;
        for (var i = 1; i < line.Count; i++) sum += Metres(line[i - 1], line[i], degrees);
        return sum;
    }

    private static string Place(DiagramPoint p) => string.Create(CultureInfo.InvariantCulture, $"{p.X:0.######}, {p.Y:0.######}");
    private static string Km(double km) => km < 1 ? $"{km * 1000:0} m" : $"{km:0.000} km";
}
