using SmartGrid.Core;

namespace SmartGrid.Import;

/// <summary>Checks the rows and turns them into a network model that the engine can run safely.</summary>
public static partial class NetworkBuilder
{
    private const int MaxStations = 40_000;
    public const string LowFeederSheet = "Izvodi 0,4 kV";
    public const string PlantSheet = "Elektrane";
    public const int MaxPlantId = 40;
    public const string ProtectionSheet = "Zaštita";
    public const string RouteSheet = "Trase";
    public const string CapacitorSheet = "Kondenzatori";
    public const string RegulatorSheet = "Regulatori napona";
    /// <summary>More would be a drawing of every bend of the street, which the map does not need.</summary>
    public const int MaxRoutePoints = 2000;
    internal const string SupplyMvaColumn = "Snaga kratkog spoja VN (MVA)", ShortTimeColumn = "Kratkotrajna struja 1 s (kA)";
    internal const string MapX = "Mapa X", MapY = "Mapa Y";
    /// <summary>Metering points, calls and outages keep it, see the database.</summary>
    public const int MaxLowFeederId = 40;

    public static ImportResult Build(NetworkFile file, List<ImportMessage> messages)
    {
        CheckRows(file, messages);
        if (HasErrors(messages)) return Result(null);

        var model = Create(file);
        FindBreakers(file, model, messages);
        var normal = NormalTrace(model);
        CheckVoltages(file, model, normal, messages);
        FindLoops(file, model, normal, messages);
        if (HasErrors(messages)) return Result(null);

        model = DropUnsupplied(file, model, normal, messages);
        CheckRouteLengths(file, model, messages);
        if (model.Branches.Count == 0)
            messages.Add(new(MessageLevel.Error, L("Mreža"), L("Nijedna stanica nema napajanje iz napojne TS.")));
        else
            CheckCalculation(model, messages);
        if (!HasErrors(messages)) CheckProtection(model, messages);
        return Result(HasErrors(messages) ? null : model);

        ImportResult Result(GridModel? result) => new(result, [.. messages.OrderBy(m => m.Level)]);
    }

    private static bool HasErrors(List<ImportMessage> messages) => messages.Any(m => m.Level == MessageLevel.Error);

    // ---- single rows -------------------------------------------------------------------------

    private static void CheckRows(NetworkFile file, List<ImportMessage> messages)
    {
        // Values the reader could not understand are reported already and must not be reported as missing too.
        var unreadable = messages.Select(m => m.Place + "|" + m.Text.Split(": „")[0]).ToHashSet();

        if (file.NominalKv is null or < 1 or > 40) Error("Mreža", 2, L("Napon (kV): upiši nazivni napon mreže, na primer 10 ili 20."));
        foreach (var (sheet, count) in new[] { ("Napojne TS", file.Sources.Count), ("Stanice", file.Stations.Count), ("Deonice", file.Sections.Count) })
            if (count == 0) messages.Add(new(MessageLevel.Error, L(sheet), L("List je prazan.")));
        if (file.Stations.Count > MaxStations)
            messages.Add(new(MessageLevel.Error, L("Stanice"), L($"Mreža ima {file.Stations.Count} stanica, a podržano je do {MaxStations}.")));

        Unique("Napojne TS", "Šifra", file.Sources.Select(s => (s.Row, s.Id)));
        foreach (var s in file.Sources)
        {
            Number("Napojne TS", s.Row, "Snaga (MVA)", s.RatedMva, 0.1, 500, 1, 130);
            Number("Napojne TS", s.Row, "Napon kratkog spoja (%)", s.ShortCircuitPercent, 0.1, 50, 3, 20);
            if (s.SupplyMva is not null) Number("Napojne TS", s.Row, SupplyMvaColumn, s.SupplyMva, 1, 100_000, 50, 10_000);
        }

        var sources = file.Sources.Where(s => s.Id is not null).Select(s => s.Id!).ToHashSet();
        Unique("Stanice", "Šifra", file.Stations.Select(s => (s.Row, s.Id)));
        foreach (var s in file.Stations)
        {
            if (s.Id is not null && sources.Contains(s.Id)) Error("Stanice", s.Row, L($"Šifra „{s.Id}“ postoji i među napojnim TS."));
            Number("Stanice", s.Row, "Vršna snaga (kW)", s.PeakKw, 0, 100_000, 0, 5000);
            Number("Stanice", s.Row, "Cos φ", s.PowerFactor, 0.1, 1, 0.7, 1);
            Number("Stanice", s.Row, "Potrošača", s.Customers, 0, 100_000, 0, 2000);
            Number("Stanice", s.Row, "Solarna snaga (kWp)", s.PvKwp, 0, 100_000, 0, 10_000);
        }

        if (file.Diagram != DiagramKind.Automatic)
        {
            var without = file.Stations.Where(s => s.X is null || s.Y is null).Select(s => L($"{L("Stanice")}, red {s.Row}"))
                .Concat(file.Sources.Where(s => s.X is null || s.Y is null).Select(s => L($"{L("Napojne TS")}, red {s.Row}"))).ToList();
            if (without.Count > 0)
                messages.Add(new(MessageLevel.Error, without[0],
                    L($"Za izabranu šemu nedostaju koordinate (ukupno redova: {without.Count}). Dopuni ih ili izaberi šemu Automatska.")));
        }
        if (file.Diagram == DiagramKind.Geographic && (file.Sources.Any(s => s.MapX is not null || s.MapY is not null) || file.Stations.Any(s => s.MapX is not null || s.MapY is not null)))
            messages.Add(new(MessageLevel.Warning, L("Stanice"), L($"Kolone „{L(MapX)}“ i „{L(MapY)}“ se ne koriste uz geografsku šemu, jer su X i Y već mesta na mapi.")));
        else if (file.Diagram != DiagramKind.Geographic && file.MapPlaces.Count(p => p.X is not null && p.Y is not null) is > 0 and var placed && placed < file.Sources.Count + file.Stations.Count)
            messages.Add(new(MessageLevel.Warning, L("Stanice"),
                L($"Mesto na mapi ima {placed} od {file.Sources.Count + file.Stations.Count} napojnih TS i stanica, pa mapa mreže neće moći da se prikaže. Dopuni kolone „{L(MapX)}“ i „{L(MapY)}“.")));

        Unique("Vodovi", "Naziv", file.Cables.Select(c => (c.Row, c.Name)));
        foreach (var c in file.Cables)
        {
            Number("Vodovi", c.Row, "R (Ω/km)", c.ROhmPerKm, 0, 20, 0.02, 3);
            Number("Vodovi", c.Row, "X (Ω/km)", c.XOhmPerKm, 0, 5, 0.05, 0.6);
            Number("Vodovi", c.Row, "Dozvoljena struja (A)", c.AmpacityA, 1, 5000, 50, 1000);
            if (c.ShortTimeKa is not null) Number("Vodovi", c.Row, ShortTimeColumn, c.ShortTimeKa, 0.1, 200, 0.5, 60);
        }

        var cables = file.Cables.Where(c => c.Name is not null).Select(c => c.Name!).ToHashSet();
        var buses = file.Stations.Where(s => s.Id is not null).Select(s => s.Id!).Concat(sources).ToHashSet();
        foreach (var s in file.Sections)
        {
            foreach (var (column, id) in new[] { ("Od", s.From), ("Do", s.To) })
            {
                if (id is null) Missing("Deonice", s.Row, column);
                else if (!buses.Contains(id)) Error("Deonice", s.Row, L($"{L(column)}: stanica „{id}“ ne postoji."));
            }
            if (s.From is not null && s.From == s.To) Error("Deonice", s.Row, L($"Deonica počinje i završava se u istoj stanici „{s.From}“."));
            if (s.Cable is null) Missing("Deonice", s.Row, "Vod");
            else if (!cables.Contains(s.Cable)) Error("Deonice", s.Row, L($"Vod: tip „{s.Cable}“ ne postoji na listu Vodovi."));
            Number("Deonice", s.Row, "Dužina (km)", s.LengthKm, 0, 200, 0.001, 30);
            foreach (var (name, bus, end) in new[] { ("Početak", s.From, s.Start), ("Kraj", s.To, s.End) })
            {
                if (end.Kind is null) Missing("Deonice", s.Row, $"{name}: aparat");
                else if (bus is not null && sources.Contains(bus) && end.Kind != SwitchKind.CircuitBreaker)
                    Error("Deonice", s.Row, L($"{L(name)}: izvod iz napojne TS „{bus}“ mora da ima prekidač."));
                if (end.Kind == SwitchKind.Fixed && (end.Remote || !end.Closed))
                    Error("Deonice", s.Row, L($"{L(name)}: kraj bez aparata ne može da bude isključen ni daljinski upravljan."));
            }
        }
        CheckLowFeeders();
        CheckPlants();
        CheckVoltageControl();
        CheckProtections();
        CheckRoutes();
        if (HasErrors(messages)) return;

        Unique("Deonice", "Šifra", file.Sections.Select(s => (s.Row, (string?)SectionId(s))));
        var ids = SwitchIds(file);
        Unique("Deonice", "Oznaka aparata", file.Sections.SelectMany((s, i) => new[] { (s.Row, (string?)ids[i].Start), (s.Row, ids[i].End) }));
        Unique("Deonice", "Izvod", Heads(file).Select(h => (h.Section.Row, (string?)h.Feeder)));
        CheckSupplyRows(file, messages, Error, Missing, Number, Unique, ids);

        void CheckPlants()
        {
            Unique(PlantSheet, "Šifra", (file.Plants ?? []).Select(p => (p.Row, p.Id)));
            var stations = file.Stations.Where(s => s.Id is not null).Select(s => s.Id!).Concat(sources).ToHashSet();
            foreach (var p in file.Plants ?? [])
            {
                if (p.Id?.Length > MaxPlantId) Error(PlantSheet, p.Row, L($"Šifra: duža je od {MaxPlantId} znakova."));
                if (p.Station is null) Missing(PlantSheet, p.Row, "Stanica");
                else if (!stations.Contains(p.Station)) Error(PlantSheet, p.Row, L($"Stanica: „{p.Station}“ ne postoji."));
                Number(PlantSheet, p.Row, "Instalisana snaga (kWp)", p.Kwp, 1, 100_000, 30, 20_000);
                if (p.Kw is not null) Number(PlantSheet, p.Row, "Odobrena snaga (kW)", p.Kw, 1, 100_000, 30, 20_000);
            }
        }

        void CheckVoltageControl()
        {
            Unique(CapacitorSheet, "Šifra", (file.Capacitors ?? []).Select(c => (c.Row, c.Id)));
            var stations = file.Stations.Where(s => s.Id is not null).Select(s => s.Id!).Concat(sources).ToHashSet();
            foreach (var c in file.Capacitors ?? [])
            {
                if (c.Id?.Length > MaxPlantId) Error(CapacitorSheet, c.Row, L($"Šifra: duža je od {MaxPlantId} znakova."));
                if (c.Station is null) Missing(CapacitorSheet, c.Row, "Stanica");
                else if (!stations.Contains(c.Station)) Error(CapacitorSheet, c.Row, L($"Stanica: „{c.Station}“ ne postoji."));
                Number(CapacitorSheet, c.Row, "Snaga (kvar)", c.Kvar, 1, 50_000, 50, 10_000);
            }
            Unique(RegulatorSheet, "Šifra", (file.Regulators ?? []).Select(r => (r.Row, r.Id)));
            var sections = file.Sections.Select(SectionId).ToHashSet();
            var taken = new Dictionary<string, int>();
            foreach (var r in file.Regulators ?? [])
            {
                if (r.Id?.Length > MaxPlantId) Error(RegulatorSheet, r.Row, L($"Šifra: duža je od {MaxPlantId} znakova."));
                if (r.Section is null) Missing(RegulatorSheet, r.Row, "Deonica");
                else if (!sections.Contains(r.Section)) Error(RegulatorSheet, r.Row, L($"Deonica: „{r.Section}“ ne postoji."));
                else if (!taken.TryAdd(r.Section, r.Row)) Error(RegulatorSheet, r.Row, L($"Deonica „{r.Section}“ već ima regulator u redu {taken[r.Section]}."));
                if (r.TargetPercent is not null) Number(RegulatorSheet, r.Row, "Ciljni napon (%)", r.TargetPercent, 90, 110, 95, 105);
                if (r.RangePercent is not null) Number(RegulatorSheet, r.Row, "Opseg (%)", r.RangePercent, 1, 20, 5, 15);
                if (r.Steps is { } n && (n != Math.Floor(n) || n < 1 || n > 32)) Error(RegulatorSheet, r.Row, L("Broj položaja na svaku stranu: ceo broj od 1 do 32."));
            }
        }

        void CheckRoutes()
        {
            var ids = file.Sections.Select(SectionId).ToHashSet();
            var lines = (file.Supply?.Lines ?? []).Select(LineId).ToHashSet();
            foreach (var r in file.Routes ?? [])
            {
                if (r.Section is null) Missing(RouteSheet, r.Row, "Deonica");
                else if (ids.Contains(r.Section) && lines.Contains(r.Section))
                    Error(RouteSheet, r.Row, L($"Deonica: „{r.Section}“ je i deonica i VN vod, pa se ne zna čija je trasa."));
                else if (!ids.Contains(r.Section) && !lines.Contains(r.Section)) Error(RouteSheet, r.Row, L($"Deonica: „{r.Section}“ ne postoji ni na listu Deonice ni na listu VN vodovi."));
                if (r.X is null) Missing(RouteSheet, r.Row, "X");
                if (r.Y is null) Missing(RouteSheet, r.Row, "Y");
            }
            foreach (var g in (file.Routes ?? []).Where(r => r.Section is not null).GroupBy(r => r.Section!).Where(g => g.Count() > MaxRoutePoints))
                Error(RouteSheet, g.First().Row, L($"Deonica „{g.Key}“ ima {g.Count()} tačaka trase, a najviše može {MaxRoutePoints}."));
        }

        // Whether the apparatus exists and is a breaker is known only when all designations are.
        void CheckProtections()
        {
            Unique(ProtectionSheet, "Prekidač", (file.Protections ?? []).Select(p => (p.Row, p.Breaker)));
            foreach (var p in file.Protections ?? [])
            {
                Number(ProtectionSheet, p.Row, "I> (A)", p.PickupA, 1, 20_000, 30, 2000);
                Number(ProtectionSheet, p.Row, "t> (s)", p.TimeS, 0, 30, 0.05, 5);
                if (p.HighA is not null)
                {
                    Number(ProtectionSheet, p.Row, "I>> (A)", p.HighA, 1, 100_000, 100, 20_000);
                    Number(ProtectionSheet, p.Row, "t>> (s)", p.HighTimeS, 0, 30, 0, 2);
                    if (p.HighA <= p.PickupA) Error(ProtectionSheet, p.Row, L("I>> (A): mora da bude veće od I>."));
                    if (p.HighTimeS > p.TimeS) Error(ProtectionSheet, p.Row, L("t>> (s): ne može da bude duže od t>."));
                }
                else if (p.HighTimeS is not null) Missing(ProtectionSheet, p.Row, "I>> (A)");
                if (p.BreakingKa is not null) Number(ProtectionSheet, p.Row, "Moć prekidanja (kA)", p.BreakingKa, 0.5, 200, 5, 63);
                if (p.PickupA2 is null && p.TimeS2 is null && p.HighA2 is null && p.HighTimeS2 is null) continue;
                Number(ProtectionSheet, p.Row, "I> grupa 2 (A)", p.PickupA2, 1, 20_000, 30, 2000);
                Number(ProtectionSheet, p.Row, "t> grupa 2 (s)", p.TimeS2, 0, 30, 0.05, 5);
                if (p.HighA2 is not null)
                {
                    Number(ProtectionSheet, p.Row, "I>> grupa 2 (A)", p.HighA2, 1, 100_000, 100, 20_000);
                    Number(ProtectionSheet, p.Row, "t>> grupa 2 (s)", p.HighTimeS2, 0, 30, 0, 2);
                    if (p.HighA2 <= p.PickupA2) Error(ProtectionSheet, p.Row, L("I>> grupa 2 (A): mora da bude veće od I> grupe 2."));
                    if (p.HighTimeS2 > p.TimeS2) Error(ProtectionSheet, p.Row, L("t>> grupa 2 (s): ne može da bude duže od t> grupe 2."));
                }
                else if (p.HighTimeS2 is not null) Missing(ProtectionSheet, p.Row, "I>> grupa 2 (A)");
            }
        }

        void CheckLowFeeders()
        {
            var stations = file.Stations.Where(s => s.Id is not null).Select(s => s.Id!).ToHashSet();
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in file.LowFeeders ?? [])
            {
                if (f.Station is null) Missing(LowFeederSheet, f.Row, "Stanica");
                else if (!stations.Contains(f.Station)) Error(LowFeederSheet, f.Row, L($"Stanica: „{f.Station}“ ne postoji na listu Stanice."));
                if (f.Id is null) Missing(LowFeederSheet, f.Row, "Izvod");
                else if (f.Id.Length > MaxLowFeederId) Error(LowFeederSheet, f.Row, L($"Izvod: oznaka je duža od {MaxLowFeederId} znakova."));
                else if (f.Station is not null && !seen.TryAdd($"{f.Station}\n{f.Id}", f.Row))
                    Error(LowFeederSheet, f.Row, L($"Izvod „{f.Id}“ stanice „{f.Station}“ već postoji u redu {seen[$"{f.Station}\n{f.Id}"]}."));
                if (f.FuseA is not null) Number(LowFeederSheet, f.Row, "Osigurač (A)", f.FuseA, 1, 6300, 16, 1600);
            }
        }

        void Error(string sheet, int row, string text) => messages.Add(new(MessageLevel.Error, L($"{L(sheet)}, red {row}"), text));

        void Missing(string sheet, int row, string column)
        {
            if (!unreadable.Contains(L($"{L(sheet)}, red {row}") + "|" + L(column))) Error(sheet, row, L($"{L(column)}: nedostaje vrednost."));
        }

        // Outside the first range the calculation makes no sense, outside the second the unit is probably wrong.
        void Number(string sheet, int row, string column, double? value, double min, double max, double usualMin, double usualMax)
        {
            if (value is not { } v) Missing(sheet, row, column);
            else if (v < min || v > max) Error(sheet, row, L($"{L(column)}: vrednost {v:0.###} nije moguća."));
            else if (v < usualMin || v > usualMax)
                messages.Add(new(MessageLevel.Warning, L($"{L(sheet)}, red {row}"), L($"{L(column)}: vrednost {v:0.####} je neuobičajena. Proveri jedinicu.")));
        }

        void Unique(string sheet, string what, IEnumerable<(int Row, string? Id)> rows)
        {
            var seen = new Dictionary<string, int>();
            foreach (var (row, id) in rows)
            {
                if (id is null) Missing(sheet, row, what);
                else if (!seen.TryAdd(id, row)) Error(sheet, row, L($"{L(what)} „{id}“ već postoji u redu {seen[id]}."));
            }
        }
    }

    internal static string SectionId(SectionRow s) => s.Id ?? $"{s.From}-{s.To}";

    /// <summary>
    /// Missing designations are made from station codes. Parallel sections also need the section code, so
    /// that an apparatus is never recognised as another one when the order of rows changes.
    /// </summary>
    internal static (string Start, string End)[] SwitchIds(NetworkFile file)
    {
        var parallel = file.Sections.GroupBy(s => string.CompareOrdinal(s.From, s.To) < 0 ? (s.From, s.To) : (s.To, s.From))
            .Where(g => g.Count() > 1).SelectMany(g => g).Select(s => s.Row).ToHashSet();
        return [.. file.Sections.Select(s => parallel.Contains(s.Row)
            ? (s.Start.Id ?? $"{s.From}/{SectionId(s)}", s.End.Id ?? $"{s.To}/{SectionId(s)}")
            : (s.Start.Id ?? $"{s.From}/{s.To}", s.End.Id ?? $"{s.To}/{s.From}"))];
    }

    /// <summary>Every section end at a substation is the head of a feeder.</summary>
    internal static IEnumerable<(SectionRow Section, int Index, bool AtStart, string Feeder)> Heads(NetworkFile file)
    {
        var sources = file.Sources.Select(s => s.Id).ToHashSet();
        for (var i = 0; i < file.Sections.Count; i++)
        {
            var s = file.Sections[i];
            var (start, end) = (sources.Contains(s.From), sources.Contains(s.To));
            if (start) yield return (s, i, true, (s.Feeder ?? SectionId(s)) + (end ? $" ({s.From})" : ""));
            if (end) yield return (s, i, false, (s.Feeder ?? SectionId(s)) + (start ? $" ({s.To})" : ""));
        }
    }

    // ---- whole network -----------------------------------------------------------------------

    /// <summary>A cable is a little longer than its route, because of bends and reserve. Much more or much less is a mistake in one of them.</summary>
    private static void CheckRouteLengths(NetworkFile file, GridModel model, List<ImportMessage> messages)
    {
        if (file.Routes is not { Count: > 0 }) return;
        if (model.Map is not { } map)
        {
            messages.Add(new(MessageLevel.Warning, L(RouteSheet), L("Mreža nema mesta stanica na mapi, pa trase ne mogu da se prikažu.")));
            return;
        }
        var odd = model.Routes.Select(r => model.Branches[r.Branch]).Select(b => (b.Id, Km: map.RouteMetres(b) / 1000, b.LengthKm))
            .Where(x => MapLayout.Differs(x.Km, x.LengthKm)).ToList();
        if (odd.Count > 0)
            messages.Add(new(MessageLevel.Warning, L(RouteSheet),
                L($"Trasa na mapi i dužina deonice se mnogo razlikuju: {List(odd.Select(x => L($"{x.Id} trasa {x.Km:0.###} km, deonica {x.LengthKm:0.###} km")))}. Proveri trasu ili dužinu.")));
    }

    private static IReadOnlyList<CableRoute> CreateRoutes(NetworkFile file, List<Branch> branches)
    {
        if (file.Routes is not { Count: > 0 } rows) return [];
        var index = branches.Where(b => !b.Coupler).ToDictionary(b => b.Id, b => b.Index);
        // A section behind a part without supply goes with that part.
        return [.. rows.Where(r => index.ContainsKey(r.Section!)).GroupBy(r => r.Section!)
            .Select(g => new CableRoute(index[g.Key], [.. g.OrderBy(r => r.Number ?? double.MaxValue).ThenBy(r => r.Row).Select(r => new DiagramPoint(r.X!.Value, r.Y!.Value))]))
            .OrderBy(r => r.Branch)];
    }

    /// <summary>Lines come first among the elements of the supply network, in the order of their rows.</summary>
    private static IReadOnlyList<CableRoute> CreateSupplyRoutes(NetworkFile file)
    {
        if (file.Routes is not { Count: > 0 } rows || file.Supply is not { } supply) return [];
        var index = supply.Lines.Select((l, i) => (Id: LineId(l), i)).ToDictionary(x => x.Id, x => x.i);
        return [.. rows.Where(r => index.ContainsKey(r.Section!)).GroupBy(r => r.Section!)
            .Select(g => new CableRoute(index[g.Key], [.. g.OrderBy(r => r.Number ?? double.MaxValue).ThenBy(r => r.Row).Select(r => new DiagramPoint(r.X!.Value, r.Y!.Value))]))
            .OrderBy(r => r.Branch)];
    }

    private static void FindBreakers(NetworkFile file, GridModel model, List<ImportMessage> messages)
    {
        if (file.Protections is not { Count: > 0 } rows) return;
        var kinds = model.Switches.ToDictionary(s => s.Id, s => s.Kind);
        foreach (var p in rows)
            if (!kinds.TryGetValue(p.Breaker!, out var kind)) messages.Add(new(MessageLevel.Error, L($"{L(ProtectionSheet)}, red {p.Row}"), L($"Prekidač: aparat „{p.Breaker}“ ne postoji.")));
            else if (kind != SwitchKind.CircuitBreaker) messages.Add(new(MessageLevel.Error, L($"{L(ProtectionSheet)}, red {p.Row}"), L($"Prekidač: aparat „{p.Breaker}“ nije prekidač, pa ne može da prekine struju kvara.")));
    }

    private static IReadOnlyList<Protection> CreateProtections(NetworkFile file, List<Switch> switches)
    {
        if (file.Protections is not { Count: > 0 } rows) return [];
        var index = switches.ToDictionary(s => s.Id, s => s.Index);
        // An unknown one is reported by FindBreakers, and one behind a part without supply goes with that part.
        return [.. rows.Where(p => index.ContainsKey(p.Breaker!)).Select(p => new Protection(index[p.Breaker!], p.PickupA!.Value, p.TimeS!.Value, p.HighA, p.HighA is null ? 0 : p.HighTimeS ?? 0, p.BreakingKa,
            p.PickupA2 is { } pickup && p.TimeS2 is { } time ? new Protection(index[p.Breaker!], pickup, time, p.HighA2, p.HighA2 is null ? 0 : p.HighTimeS2 ?? 0) : null))];
    }

    /// <summary>A station without its own voltage takes the voltage of the substation that supplies it in the normal state.</summary>
    private static GridModel Create(NetworkFile file)
    {
        var model = Create(file, null);
        if (model.IsSingleVoltage) return model;
        var normal = NormalTrace(model);
        var kv = model.Buses.Select(b => b.IsSource || b.Kv > 0 || normal.NodeSubstation[b.Index] < 0 ? b.Kv
            : model.Buses[model.Substations[normal.NodeSubstation[b.Index]].Bus].Kv).ToArray();
        return Create(file, kv);
    }

    private static GridModel Create(NetworkFile file, double[]? voltages)
    {
        var nominal = file.NominalKv!.Value;
        double Own(double? kv) => kv is { } value && value != nominal ? value : 0;
        // Only all of them make a map.
        var map = file.Diagram != DiagramKind.Geographic && file.MapPlaces.All(p => p.X is not null && p.Y is not null);
        double? Map(double? value) => map ? value : null;
        var buses = new List<Bus>();
        foreach (var s in file.Sources)
            buses.Add(new Bus(buses.Count, s.Id!, s.Name ?? s.Id!, s.X ?? 0, s.Y ?? 0, true, Kv: Own(s.Kv), MapX: Map(s.MapX), MapY: Map(s.MapY)));
        foreach (var s in file.Stations)
            buses.Add(new Bus(buses.Count, s.Id!, s.Name ?? "", s.X ?? 0, s.Y ?? 0, false, s.PeakKw!.Value, s.PowerFactor,
                (int)Math.Round(s.Customers!.Value), s.Profile, s.PvKwp, voltages?[buses.Count] ?? Own(s.Kv), Map(s.MapX), Map(s.MapY)));
        var index = buses.ToDictionary(b => b.Id, b => b.Index);
        var cables = file.Cables.ToDictionary(c => c.Name!, c => new CableType(c.Name!, c.ROhmPerKm!.Value, c.XOhmPerKm!.Value, c.AmpacityA!.Value, c.ShortTimeKa ?? 0));

        var ids = SwitchIds(file);
        var switches = new List<Switch>();
        var branches = new List<Branch>();
        foreach (var s in file.Sections)
        {
            var i = branches.Count;
            var (from, to) = (index[s.From!], index[s.To!]);
            switches.Add(new Switch(2 * i, ids[i].Start, from, i, s.Start.Kind!.Value, s.Start.Remote, s.Start.Closed));
            switches.Add(new Switch(2 * i + 1, ids[i].End, to, i, s.End.Kind!.Value, s.End.Remote, s.End.Closed));
            branches.Add(new Branch(i, SectionId(s), from, to, s.LengthKm!.Value, cables[s.Cable!], 2 * i, 2 * i + 1));
        }
        foreach (var c in MediumCouplers(file))
        {
            var i = branches.Count;
            var (from, to) = (index[c.From!], index[c.To!]);
            switches.Add(new Switch(switches.Count, CouplerSwitchId(c), from, i, c.End.Kind ?? SwitchKind.CircuitBreaker, c.End.Remote, c.End.Closed));
            switches.Add(new Switch(switches.Count, $"{c.To}/{c.From}", to, i, SwitchKind.Fixed, false, true));
            branches.Add(new Branch(i, CouplerId(c), from, to, 0, new CableType("Spojno polje", 0, 0, c.RatedA ?? DefaultCouplerA), switches.Count - 2, switches.Count - 1, Coupler: true));
        }

        return new GridModel
        {
            Name = file.Name ?? "", NominalKv = file.NominalKv!.Value, Diagram = file.Diagram,
            Buses = buses, Branches = branches, Switches = switches,
            Supply = CreateSupply(file),
            LowFeeders = [.. (file.LowFeeders ?? []).Select(f => new LowFeeder(f.Station!, f.Id!, f.Name ?? "", f.FuseA))],
            Plants = [.. (file.Plants ?? []).Select((p, i) => new PowerPlant(i, p.Id!, p.Name ?? "", index[p.Station!], p.Kwp!.Value, p.Kw ?? p.Kwp.Value))],
            Capacitors = [.. (file.Capacitors ?? []).Select((c, i) => new Capacitor(i, c.Id!, index[c.Station!], c.Kvar!.Value, c.Switched ?? false))],
            Regulators = [.. (file.Regulators ?? []).Select((r, i) => new LineRegulator(i, r.Id!, branches.First(b => b.Id == r.Section).Index,
                (r.TargetPercent ?? 100) / 100, r.RangePercent ?? 10, (int)(r.Steps ?? 16)))],
            Protections = CreateProtections(file, switches),
            Routes = CreateRoutes(file, branches),
            SupplyRoutes = CreateSupplyRoutes(file),
            Substations = [.. file.Sources.Select((s, i) => new Substation(i, i, s.Name ?? s.Id!, s.RatedMva!.Value, s.ShortCircuitPercent!.Value, s.SupplyMva ?? 0))],
            Feeders = [.. Heads(file).Select((h, i) => new Feeder(i, h.Feeder, 2 * h.Index + (h.AtStart ? 0 : 1),
                index[h.AtStart ? h.Section.From! : h.Section.To!]))],
        };
    }

    private static void FindLoops(NetworkFile file, GridModel model, Topology normal, List<ImportMessage> messages)
    {
        if (normal.IsRadial) return;
        foreach (var b in model.Branches)
        {
            if (!model.NormalPositions[b.SwitchFrom] || !model.NormalPositions[b.SwitchTo] || !normal.IsLive(b.From) || !normal.IsLive(b.To)) continue;
            if (normal.ParentSwitch[b.From] == b.SwitchFrom || normal.ParentSwitch[b.To] == b.SwitchTo) continue;

            // This section closes the loop. What the two paths to the source share is not part of it.
            var left = normal.PathToSource(model, b.From).Select(sw => model.Switches[sw].Branch).Distinct().ToList();
            var right = normal.PathToSource(model, b.To).Select(sw => model.Switches[sw].Branch).Distinct().ToList();
            var loop = left.Except(right).Reverse().Append(b.Index).Concat(right.Except(left)).Select(i => model.Branches[i].Id).ToList();
            var list = loop.Count <= 14 ? string.Join(", ", loop) : L($"{string.Join(", ", loop.Take(7))} … {string.Join(", ", loop.TakeLast(7))} (ukupno {loop.Count})");
            var (s1, s2) = (normal.NodeSubstation[b.From], normal.NodeSubstation[b.To]);
            var what = s1 == s2 ? L("Petlja u osnovnom stanju") : L($"Paralelno napajanje iz {model.Substations[s1].Name} i {model.Substations[s2].Name}");
            messages.Add(new(MessageLevel.Error, Place(file, b.Index),
                L($"{what}: {list}. Jedan aparat na tom putu mora da bude Isključen.")));
        }
    }

    /// <summary>
    /// The engine treats a station without supply as an outage. Parts that are not supplied even in the
    /// normal state would be a permanent false alarm, so they stay out and are listed.
    /// </summary>
    private static GridModel DropUnsupplied(NetworkFile file, GridModel model, Topology normal, List<ImportMessage> messages)
    {
        var dead = model.Buses.Where(b => !normal.IsLive(b.Index)).ToList();
        if (dead.Count == 0) return model;
        var ids = dead.Select(b => b.Id).ToHashSet();
        messages.Add(new(MessageLevel.Warning, L("Stanice"),
            L($"Bez napajanja u osnovnom stanju, pa neće biti uvezeno: {List(ids)}. Potrošača na njima: {dead.Sum(b => b.Customers)}.")));
        return Create(file with
        {
            Stations = [.. file.Stations.Where(s => !ids.Contains(s.Id!))],
            Sections = [.. file.Sections.Where(s => !ids.Contains(s.From!) && !ids.Contains(s.To!))],
            Couplers = file.Couplers?.Where(c => !ids.Contains(c.From!) && !ids.Contains(c.To!)).ToList(),
            LowFeeders = file.LowFeeders?.Where(f => !ids.Contains(f.Station!)).ToList(),
            Plants = file.Plants?.Where(p => !ids.Contains(p.Station!)).ToList(),
            Capacitors = file.Capacitors?.Where(c => !ids.Contains(c.Station!)).ToList(),
            Regulators = file.Regulators?.Where(r => file.Sections.Any(s => SectionId(s) == r.Section && !ids.Contains(s.From!) && !ids.Contains(s.To!))).ToList(),
        });
    }

    private static void CheckCalculation(GridModel model, List<ImportMessage> messages)
    {
        void Warn(string place, string text) => messages.Add(new(MessageLevel.Warning, place, text));
        if (model.Supply is not null) { CheckWithSupply(model, messages); return; }
        var topology = Topology.Trace(model, model.NormalState());
        var loads = Demand.ForecastPeak(model, new DateTime(2026, 1, 15), TimeSpan.FromHours(24));
        foreach (var s in model.Substations)
        {
            var place = L($"Napojna {s.Name}");
            var flow = VoltageRegulator.SolveSettled(model, topology, loads, new int[model.Substations.Count], onlySubstation: s.Index);
            if (!flow.Converged)
            {
                messages.Add(new(MessageLevel.Error, place,
                    L("Proračun tokova snaga nema rešenje za vršnu potrošnju. Najčešći uzrok je pogrešna jedinica za dužinu, otpor ili snagu.")));
                continue;
            }
            if (flow.SubstationLoadingPercent[s.Index] > 100)
                Warn(place, L($"Vršna potrošnja opterećuje transformator {flow.SubstationLoadingPercent[s.Index]:0}%."));
            var overloaded = model.Branches.Where(b => flow.LoadingPercent[b.Index] > 100).OrderByDescending(b => flow.LoadingPercent[b.Index]).ToList();
            if (overloaded.Count > 0)
                Warn(place, L($"Pri vršnoj potrošnji su preopterećene deonice: {List(overloaded.Select(b => $"{b.Id} {flow.LoadingPercent[b.Index]:0}%"))}."));
            var low = model.Buses.Where(b => flow.VoltagePu[b.Index] < SwitchingPlanner.MinVoltagePu).OrderBy(b => flow.VoltagePu[b.Index]).ToList();
            if (low.Count > 0)
                Warn(place, L($"Pri vršnoj potrošnji je napon ispod {SwitchingPlanner.MinVoltagePu * 100:0}%: {List(low.Select(b => $"{b.Id} {flow.VoltagePu[b.Index] * 100:0}%"))}."));
        }

        if (model.TotalCustomers == 0) Warn(L("Stanice"), L("Nijedna stanica nema potrošače, pa FLISR ne zna koga prvo da napaja."));
        var heads = model.Feeders.Select(f => f.HeadSwitch).ToHashSet();
        if (!model.Switches.Any(s => s.Remote && !heads.Contains(s.Index)))
            Warn(L("Deonice"), L("Van napojnih TS nema daljinskih aparata, pa FLISR ne može sam da izoluje kvar."));
    }

    /// <summary>Settings that do not suit even the normal state are either wrong in the file or wrong in the network.</summary>
    private static void CheckProtection(GridModel model, List<ImportMessage> messages)
    {
        if (model.Protections.Count == 0) return;
        void Warn(string text) => messages.Add(new(MessageLevel.Warning, L(ProtectionSheet), text));
        var checks = ProtectionStudy.Normal(model, Demand.ForecastPeak(model, new DateTime(2026, 1, 15), TimeSpan.FromHours(24)));
        foreach (var c in checks) foreach (var i in c.Issues.Where(i => i.Serious)) Warn($"{c.Id}: {i.Text}.");
        if (checks.Where(c => c.Settings is null).Select(c => c.Id).ToList() is { Count: > 0 } without)
            Warn(L($"Bez podešenja su prekidači: {List(without)}. Zaštita iza njih se ne proverava."));
        if (model.Substations.Where(s => s.SupplyMva <= 0 && !(model.Supply is { } net && net.ElementOf(s.Index) >= 0)).Select(s => s.Name).ToList() is { Count: > 0 } strong)
            Warn(L($"Bez snage kratkog spoja na VN strani su: {List(strong)}. Stvarne struje kvara su manje od izračunatih."));
    }

    internal static string List(IEnumerable<string> items)
    {
        var all = items.ToList();
        return string.Join(", ", all.Take(15)) + (all.Count > 15 ? L($" i još {all.Count - 15}") : "");
    }
}
