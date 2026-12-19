namespace SmartGrid.Core;

/// <summary>
/// Fictional 10 kV urban network: two 35/10 kV substations, four feeders, 28 stations and
/// five normally open points. Impedances are typical catalogue values for Al XLPE cables.
/// </summary>
public static class SampleGrid
{
    public const string Name = "Ogledna mreža";

    /// <summary>The name to show for a network: the sample networks in the installation's language, any other as it is.
    /// The stored name stays Serbian, because simulated records are kept under it.</summary>
    public static string Shown(string name) => name switch
    {
        Name => L("Ogledna mreža"),
        "Ogledna mreža sa napajanjem" => L("Ogledna mreža sa napajanjem"),
        "Ogledna mreža za probu" => L("Ogledna mreža za probu"),
        "Ogledna mreža sa zaštitom" => L("Ogledna mreža sa zaštitom"),
        "Ogledna mreža sa elektranama" => L("Ogledna mreža sa elektranama"),
        _ => name,
    };

    public static readonly CableType Al150 = new("XHE 49-A 3×(1×150)", 0.206, 0.112, 300);
    public static readonly CableType Al95 = new("XHE 49-A 3×(1×95)", 0.320, 0.121, 235);

    public static GridModel Create()
    {
        const LoadProfile R = LoadProfile.Residential, C = LoadProfile.Commercial, I = LoadProfile.Industrial;
        const double top = 70, up = 170, low = 400, bottom = 500;

        return OnMap(new GridBuilder(10.0, Name)
            .Source("TSZ", L("TS 35/10 Zapad"), 60, 285, 12.5, 7)
            .Source("TSI", L("TS 35/10 Istok"), 1340, 285, 12.5, 7)

            .Station("Z11", L("Lipa 1"), 200, up, 420, 310, R)
            .Station("Z12", L("Lipa 2"), 310, up, 460, 345, R)
            .Station("Z13", L("Pijaca"), 420, up, 520, 120, C, 250)
            .Station("Z14", L("Dom zdravlja"), 530, up, 380, 45, C, 180)
            .Station("Z15", L("Park"), 640, up, 400, 290, R)
            .Station("Z16", L("Breza 1"), 420, top, 350, 260, R, 60)
            .Station("Z17", L("Breza 2"), 530, top, 330, 245, R, 60)

            .Station("Z21", L("Mlin"), 200, low, 610, 18, I)
            .Station("Z22", L("Stadion"), 310, low, 340, 60, C, 300)
            .Station("Z23", L("Centar 1"), 420, low, 560, 210, C)
            .Station("Z24", L("Centar 2"), 530, low, 540, 235, C)
            .Station("Z25", L("Kej"), 640, low, 410, 300, R)
            .Station("Z26", L("Voćnjak 1"), 310, bottom, 280, 190, R, 120)
            .Station("Z27", L("Voćnjak 2"), 420, bottom, 260, 175, R, 120)

            .Station("I11", L("Železnička"), 1200, up, 480, 270, R)
            .Station("I12", L("Tržni centar"), 1090, up, 690, 85, C, 400)
            .Station("I13", L("Gimnazija"), 980, up, 370, 130, C, 150)
            .Station("I14", L("Kestenova 1"), 870, up, 430, 325, R)
            .Station("I15", L("Kestenova 2"), 760, up, 410, 305, R)
            .Station("I16", L("Brdo 1"), 1090, top, 300, 215, R, 80)
            .Station("I17", L("Brdo 2"), 980, top, 290, 205, R, 80)

            .Station("I21", L("Livnica"), 1200, low, 820, 9, I)
            .Station("I22", L("Hladnjača"), 1090, low, 640, 14, I)
            .Station("I23", L("Logistika"), 980, low, 450, 25, I, 500)
            .Station("I24", L("Naselje Istok 1"), 870, low, 390, 295, R)
            .Station("I25", L("Naselje Istok 2"), 760, low, 380, 285, R)
            .Station("I26", L("Servisna zona"), 980, bottom, 360, 40, C, 200)
            .Station("I27", L("Vodovod"), 870, bottom, 310, 6, I, 250)

            // Feeder Z1. Station Z13 is remote controlled.
            .Feeder("Z1", "TSZ", "Z11", 0.9, Al150)
            .Section("Z11", "Z12", 0.6, Al150)
            .Section("Z12", "Z13", 0.5, Al150, remoteTo: true)
            .Section("Z13", "Z14", 0.6, Al150, remoteFrom: true)
            .Section("Z14", "Z15", 0.7, Al150)
            .Section("Z13", "Z16", 0.5, Al95, remoteFrom: true)
            .Section("Z16", "Z17", 0.6, Al95)

            // Feeder Z2. Station Z23 is remote controlled.
            .Feeder("Z2", "TSZ", "Z21", 1.1, Al150)
            .Section("Z21", "Z22", 0.5, Al150)
            .Section("Z22", "Z23", 0.7, Al150, remoteTo: true)
            .Section("Z23", "Z24", 0.4, Al150, remoteFrom: true)
            .Section("Z24", "Z25", 0.8, Al150)
            .Section("Z22", "Z26", 0.6, Al95, remoteFrom: true)
            .Section("Z26", "Z27", 0.7, Al95)

            // Feeder I1. Station I13 is remote controlled.
            .Feeder("I1", "TSI", "I11", 0.8, Al150)
            .Section("I11", "I12", 0.5, Al150)
            .Section("I12", "I13", 0.6, Al150, remoteTo: true)
            .Section("I13", "I14", 0.7, Al150, remoteFrom: true)
            .Section("I14", "I15", 0.5, Al150)
            .Section("I12", "I16", 0.6, Al95, remoteFrom: true)
            .Section("I16", "I17", 0.5, Al95)

            // Feeder I2. Station I23 is remote controlled.
            .Feeder("I2", "TSI", "I21", 0.7, Al150)
            .Section("I21", "I22", 0.6, Al150)
            .Section("I22", "I23", 0.6, Al150, remoteTo: true)
            .Section("I23", "I24", 0.8, Al150, remoteFrom: true)
            .Section("I24", "I25", 0.5, Al150)
            .Section("I23", "I26", 0.5, Al95, remoteFrom: true)
            .Section("I26", "I27", 0.6, Al95)

            // Normally open points, all remote controlled.
            .Section("Z15", "I15", 0.6, Al150, remoteFrom: true, openFrom: true)
            .Section("Z25", "I25", 0.7, Al150, remoteTo: true, openTo: true)
            .Section("Z14", "Z24", 0.9, Al150, remoteTo: true, openTo: true)
            .Section("I14", "I24", 0.9, Al150, remoteFrom: true, openFrom: true)
            .Section("Z17", "I17", 1.4, Al95, remoteFrom: true, openFrom: true)

            .Plant("SE-Z21", L("Solarna elektrana Mlin"), "Z21", 500)
            .Plant("SE-I22", L("Solarna elektrana Hladnjača"), "I22", 600)
            .Build());
    }

    /// <summary>
    /// Invented places on a map, in degrees, near the drawn ones and a little scattered, so that the sample has a map too.
    /// A unit of the drawing is about 5,5 m, as the lengths of the sections say.
    /// </summary>
    private static GridModel OnMap(GridModel model)
    {
        model = model.WithBuses([.. model.Buses.Select(b => b with
        {
            MapX = Math.Round(20.905 + (b.X + Scatter(b.Id, 7)) * 5.5 / 78_900, 6),
            MapY = Math.Round(44.020 - (b.Y + Scatter(b.Id, 13)) * 5.5 / 111_200, 6),
        })]);
        // Longer sections bend around a block, as far as the length of the cable allows.
        return model.WithRoutes([.. model.Branches.Where(b => !b.Coupler && b.LengthKm >= 0.6).Select(b => Bend(model, b)).OfType<CableRoute>()]);
    }

    private static CableRoute? Bend(GridModel model, Branch b)
    {
        const double EastMetres = 78_900, NorthMetres = 111_200;
        var (from, to) = (model.MapPlace(model.Buses[b.From])!.Value, model.MapPlace(model.Buses[b.To])!.Value);
        var (dx, dy) = ((to.X - from.X) * EastMetres, (to.Y - from.Y) * NorthMetres);
        var straight = Math.Sqrt(dx * dx + dy * dy);
        // The cable has some reserve, so the route is a little shorter than the section. Where the invented places are
        // already that far apart, the route still bends a little.
        var metres = b.LengthKm * 1000;
        if (straight < 1 || straight > metres + 35) return null;
        var route = straight < metres * 0.8 ? metres * 0.95 : straight * 1.15;
        var aside = Math.Min(Math.Sqrt(route * route - straight * straight) / 2, straight / 2);
        var side = Scatter(b.Id, 3) >= 0 ? 1 : -1;
        var (east, north) = (dx / 2 - side * dy / straight * aside, dy / 2 + side * dx / straight * aside);
        return new(b.Index, [new(Math.Round(from.X + east / EastMetres, 6), Math.Round(from.Y + north / NorthMetres, 6))]);
    }

    /// <summary>Between −20 and 20, always the same for an identifier.</summary>
    private static int Scatter(string id, int salt) => id.Aggregate(salt, (sum, c) => (sum * 31 + c) % 10_007) % 41 - 20;

    /// <summary>
    /// The same 10 kV network with the 110 and 35 kV network above it: TS 110/35 Grad with two transformers on coupled
    /// 35 kV sections, and 35 kV lines that form a ring through both substations.
    /// </summary>
    public static GridModel CreateWithSupply()
    {
        var mv = Create();
        var supply = new SupplyBuilder()
            .Bus("G110", L("TS 110/35 Grad"), 110).Bus("G35-1", L("TS 110/35 Grad"), 35).Bus("G35-2", L("TS 110/35 Grad"), 35)
            .Bus("Z35", L("TS 35/10 Zapad"), 35).Bus("I35", L("TS 35/10 Istok"), 35)
            .Infeed("EMS", "G110", 2500)
            .Transformer("TR1", "G110", "G35-1", 31.5, 10.5, targetPu: 1.04).Transformer("TR2", "G110", "G35-2", 31.5, 10.5, targetPu: 1.04)
            .Coupler("SP35", "G35-1", "G35-2", closed: true)
            .Line("Grad-Zapad", "G35-1", "Z35", 1.6, 3.0, 400, 30).Line("Grad-Istok", "G35-2", "I35", 2.0, 3.6, 400, 35)
            .Line("Zapad-Istok", "Z35", "I35", 2.4, 4.4, 400, 40)
            .Substation("TSZ-VN", 0, "Z35").Substation("TSI-VN", 1, "I35")
            .Build();

        // TS 110/35 Grad stands north of the two substations, which give the 35 kV busbars their places. The line between
        // them goes around the town on the south.
        var (west, east) = (mv.MapPlace(mv.Buses[mv.Substations[0].Bus])!.Value, mv.MapPlace(mv.Buses[mv.Substations[1].Bus])!.Value);
        var town = new DiagramPoint(Math.Round((west.X + east.X) / 2, 6), Math.Round(Math.Max(west.Y, east.Y) + 0.012, 6));
        supply = supply.WithBuses([.. supply.Buses.Select(b => b.Station == L("TS 110/35 Grad") ? b with { MapX = town.X, MapY = town.Y } : b)]);
        var around = supply.Elements.First(e => e.Id == "Zapad-Istok").Index;
        return new GridModel
        {
            Name = "Ogledna mreža sa napajanjem", Diagram = mv.Diagram, NominalKv = mv.NominalKv, Buses = mv.Buses, Branches = mv.Branches,
            Switches = mv.Switches, Substations = mv.Substations, Feeders = mv.Feeders, Supply = supply, Plants = mv.Plants, Routes = mv.Routes,
            SupplyRoutes = [new(around, [new(west.X, Math.Round(Math.Min(west.Y, east.Y) - 0.009, 6)), new(east.X, Math.Round(Math.Min(west.Y, east.Y) - 0.009, 6))])],
        };
    }

    /// <summary>The network with its supply, protection settings, large plants and a few 0.4 kV feeders, as an example of data for a trial.</summary>
    public static GridModel CreateForTrial()
    {
        var (model, plants) = (CreateWithSupply(), CreateWithPlants().Plants);
        Protection[] protections = [.. model.Feeders.Select(f => f.HeadSwitch).Distinct().Select(sw => new Protection(sw, 450, 0.8, 3000, 0.1, 20))];
        LowFeeder[] low = [.. new[] { "Z11", "Z12" }.SelectMany(id => Enumerable.Range(1, 3).Select(i => new LowFeeder(id, $"NN{i}")))];
        return new GridModel
        {
            Name = "Ogledna mreža za probu", Diagram = model.Diagram, NominalKv = model.NominalKv, Buses = model.Buses, Branches = model.Branches, Switches = model.Switches,
            Substations = model.Substations, Feeders = model.Feeders, Supply = model.Supply, Plants = plants, Protections = protections, LowFeeders = low,
            Routes = model.Routes, SupplyRoutes = model.SupplyRoutes,
        };
    }

    /// <summary>
    /// Rural 10 kV network with long overhead lines, small substations and the settings of its protection. A feeder that
    /// takes over the whole neighbour becomes so long that its protection does not see a short circuit at the end.
    /// </summary>
    public static GridModel CreateWithProtection()
    {
        CableType al50 = new("Al/Fe 50/8", 0.595, 0.38, 170, 4.4), al35 = new("Al/Fe 35/6", 0.835, 0.39, 145, 3.2);
        var builder = new GridBuilder(10.0, "Ogledna mreža sa zaštitom", DiagramKind.Automatic)
            .Source("TSB", "TS 35/10 Brdo", 0, 0, 4, 6, supplyMva: 150)
            .Source("TSD", "TS 35/10 Dolina", 0, 0, 4, 6, supplyMva: 150);
        foreach (var (side, names) in new[] { ("B", new[] { "Vrelo", "Jasen", "Crkvina", "Zaselak", "Bukvik", "Raskrsnica" }), ("D", ["Vodenica", "Luka", "Polje", "Salaš", "Vrbak", "Most"]) })
        {
            for (var i = 0; i < 6; i++) builder.Station($"{side}1{i + 1}", $"{names[i]} 1", 0, 0, 40 + 5 * i, 60 + 4 * i, LoadProfile.Residential);
            for (var i = 0; i < 4; i++) builder.Station($"{side}2{i + 1}", $"{names[i]} 2", 0, 0, 110, 90, LoadProfile.Residential);
            builder.Feeder($"{side}1", $"TS{side}", $"{side}11", 2.5, al50);
            for (var i = 1; i < 6; i++) builder.Section($"{side}1{i}", $"{side}1{i + 1}", 2.5, al50, remoteFrom: i == 3);
            builder.Feeder($"{side}2", $"TS{side}", $"{side}21", 1.5, al50)
                .Section($"{side}21", $"{side}22", 2, al50).Section($"{side}22", $"{side}23", 2, al35, remoteFrom: true, headBreaker: true).Section($"{side}23", $"{side}24", 2, al35);
        }
        var model = builder.Section("B16", "D16", 2, al50, remoteFrom: true, openFrom: true).Section("B24", "D24", 1.5, al35, remoteFrom: true, openFrom: true).Build();
        return model.WithProtections([.. new[] { "B", "D" }.SelectMany(side => new Protection[]
        {
            new(model.SwitchById($"TS{side}/{side}11").Index, 180, 0.8, 900, 0.1, 12.5),
            new(model.SwitchById($"TS{side}/{side}21").Index, 200, 0.8, 1900, 0.1, 12.5),
            new(model.SwitchById($"{side}22/{side}23").Index, 100, 0.4, null, 0, 12.5),
        })]);
    }

    /// <summary>The same 10 kV network with two large solar plants. The network can take them in its normal state, but not from a reserve supply.</summary>
    public static GridModel CreateWithPlants()
    {
        var mv = Create();
        return new GridModel
        {
            Name = "Ogledna mreža sa elektranama", Diagram = mv.Diagram, NominalKv = mv.NominalKv, Buses = mv.Buses, Branches = mv.Branches,
            Switches = mv.Switches, Substations = mv.Substations, Feeders = mv.Feeders, Routes = mv.Routes,
            Plants =
            [
                .. mv.Plants,
                new(mv.Plants.Count, "SE-Z17", "Solarna elektrana Z17", mv.BusById("Z17").Index, 5200, 4000),
                new(mv.Plants.Count + 1, "SE-I17", "Solarna elektrana I17", mv.BusById("I17").Index, 5200, 4000),
            ],
        };
    }
}
