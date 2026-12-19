namespace SmartGrid.Core;

/// <summary>A battery of the utility whose inverter can form a network of its own (grid-forming).</summary>
/// <param name="SocPercent">State of charge as last known.</param>
/// <param name="Synchronizes">The inverter can follow the voltage of the network before the island is joined to it (or a synchronism check
/// relay guards the switch), so that the island goes back to the network without an interruption.</param>
public sealed record IslandSource(string Name, int Bus, double Kw, double Kwh, double SocPercent, bool Synchronizes = false);

/// <param name="Switch">Null for a step that is not switching, such as starting the battery.</param>
public sealed record IslandStep(string Text, int? Switch = null, bool Close = false);

/// <summary>The part without supply around one battery, and whether and how the battery can supply it alone.</summary>
/// <param name="Buses">Stations that get supply from the battery, in the order of switching on.</param>
/// <param name="Left">Customers of the part that stay without supply, because the battery is too weak for them.</param>
/// <param name="LoadKw">Demand of the stations that get supply, now.</param>
/// <param name="SolarKw">What the solar plants and roofs there could give now; it may stop with a cloud.</param>
/// <param name="UsableKwh">Energy above the reserve that is kept in the battery.</param>
/// <param name="Hours">How long the battery lasts with this demand and production, null when it gains energy.</param>
/// <param name="Boundary">Open switches between the part and the rest of the network. They stay open while the island works.</param>
public sealed record IslandCase(IslandSource Source, IReadOnlyList<int> Buses, int Customers, int Left, double LoadKw, double SolarKw, double UsableKwh, double? Hours,
    bool Fits, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes, IReadOnlyList<int> Boundary, IReadOnlyList<IslandStep> Start, IReadOnlyList<IslandStep> Return);

/// <summary>
/// Supplying a part of the network from a battery while the rest of the network cannot supply it. The part is what is
/// connected to the station of the battery through closed switches and has no supply now. It must not hold a fault, and
/// the battery must carry its demand (more than usual right after a long interruption) without counting on the sun, and
/// last long enough. Stations are switched on in steps, from the battery outwards, as long as the battery can start them.
/// </summary>
public static class IslandStudy
{
    /// <summary>Energy kept in the battery, in percent of its capacity.</summary>
    public const double ReservePercent = 20;
    /// <summary>Right after an interruption the demand is higher (heating, cooling and fridges all start): an assumption.</summary>
    public const double ColdLoad = 1.3;
    /// <summary>An island shorter than this is not worth the switching.</summary>
    public const double MinHours = 0.5;

    /// <param name="demandKw">Per bus, the demand now, also of buses without supply.</param>
    /// <param name="solarKw">Per bus, what its plants and roofs could give now with supply.</param>
    /// <param name="faulty">Nodes of faults that are not repaired, and buses of faults not located yet.</param>
    /// <param name="tags">Bans on switches, by switch: a ban inside the part may mean that people work there.</param>
    public static IReadOnlyList<IslandCase> Study(GridModel model, bool[] closed, Topology topology, double[] demandKw, double[] solarKw,
        IReadOnlyList<IslandSource> sources, IReadOnlySet<int> faulty, string?[]? tags = null)
    {
        var result = new List<IslandCase>();
        foreach (var source in sources)
        {
            if (topology.IsLive(source.Bus)) continue;
            result.Add(Case(model, closed, topology, demandKw, solarKw, source, faulty, tags ?? new string?[model.Switches.Count]));
        }
        return [.. result.OrderByDescending(c => c.Fits).ThenByDescending(c => c.Customers)];
    }

    private static IslandCase Case(GridModel model, bool[] closed, Topology topology, double[] demandKw, double[] solarKw, IslandSource source, IReadOnlySet<int> faulty, string?[] tags)
    {
        // The part: from the battery through closed switches. Switches on its edge are open; any that is closed and leads to supply would mean the part is live.
        var parent = new Dictionary<int, int> { [source.Bus] = -1 };
        var order = new List<int> { source.Bus };
        var boundary = new List<int>();
        for (var i = 0; i < order.Count; i++)
        {
            var node = order[i];
            foreach (var sw in model.SwitchesAt(node))
            {
                if (sw >= model.Switches.Count) continue;
                var next = model.OtherNode(sw, node);
                if (parent.ContainsKey(next)) continue;
                if (!closed[sw]) { if (!boundary.Contains(sw)) boundary.Add(sw); continue; }
                parent[next] = sw;
                order.Add(next);
            }
        }
        var problems = new List<string>();
        var notes = new List<string>();
        var buses = order.Where(n => !model.IsBranchNode(n)).ToList();
        if (order.Any(faulty.Contains)) problems.Add(L("U ovom delu je kvar koji nije otklonjen ili još nije lociran, pa se deo ne sme napajati."));
        // A ban inside the part: it may have been switched off so that people can work in it.
        foreach (var sw in parent.Values.Where(sw => sw >= 0 && tags[sw] is not null).Distinct())
            problems.Add(L($"Na {model.Switches[sw].Id} u ovom delu je zabrana „{tags[sw]}“: deo je možda isključen zbog radova, pa se ne sme napajati."));
        foreach (var sw in boundary.Where(sw => tags[sw] is not null))
            notes.Add(L($"Na graničnom aparatu {model.Switches[sw].Id} je zabrana „{tags[sw]}“: proveri da niko ne radi u ovom delu."));

        // Segments between switches that can be operated: each is switched on as a whole, nearest first.
        var segmentOf = new Dictionary<int, int>();
        var segments = new List<(int Switch, List<int> Nodes)>();
        foreach (var node in order)
        {
            var sw = parent[node];
            if (sw < 0 || model.Switches[sw].IsOperable)
            {
                segmentOf[node] = segments.Count;
                segments.Add((sw, [node]));
            }
            else
            {
                var s = segmentOf[model.OtherNode(sw, node)];
                segmentOf[node] = s;
                segments[s].Nodes.Add(node);
            }
        }
        double Load(IEnumerable<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => Math.Max(0, demandKw[n]));
        double Sun(IEnumerable<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => solarKw[n]);
        int Customers(IEnumerable<int> nodes) => nodes.Where(n => !model.IsBranchNode(n)).Sum(n => model.Buses[n].Customers);

        // Stations are switched on in stages: as much at once as the battery can start, with the cold load of the new stage on top
        // of what already works. A segment the battery cannot start stays off, and so does everything behind it.
        var stageOf = Enumerable.Repeat(-1, segments.Count).ToArray();
        int Parent(int s) => segmentOf[model.OtherNode(segments[s].Switch, segments[s].Nodes[0])];
        double running = 0, current = 0;
        var (stage, members) = (0, 0);
        for (var s = 0; s < segments.Count; s++)
        {
            if (s > 0 && stageOf[Parent(s)] < 0) continue;
            var load = Load(segments[s].Nodes);
            if (running + (current + load) * ColdLoad <= source.Kw) { stageOf[s] = stage; current += load; members++; continue; }
            if (s == 0) break;
            (running, current, stage, members) = (running + current, 0, stage + 1, 0);
            if (running + load * ColdLoad <= source.Kw) { stageOf[s] = stage; current = load; members = 1; }
        }
        var taken = Enumerable.Range(0, segments.Count).Where(s => stageOf[s] >= 0).OrderBy(s => stageOf[s]).ThenBy(s => s).SelectMany(s => segments[s].Nodes).ToList();
        // Where a stage begins, or the part the battery cannot carry: the switch there is opened before the battery starts.
        var cuts = Enumerable.Range(1, segments.Count - 1).Where(s => stageOf[Parent(s)] >= 0 && stageOf[s] != stageOf[Parent(s)]).ToList();
        string Stations(int cut)
        {
            var under = new HashSet<int> { cut };
            for (var s = cut + 1; s < segments.Count; s++)
                if (stageOf[s] == stageOf[cut] && under.Contains(Parent(s))) under.Add(s);
            return string.Join(", ", under.Order().SelectMany(s => segments[s].Nodes).Where(n => !model.IsBranchNode(n)).Select(n => model.Buses[n].Id).DefaultIfEmpty(L("samo deonica")));
        }
        var supplied = taken.Where(n => !model.IsBranchNode(n)).ToList();
        var (loadKw, sunKw) = (Load(taken), Sun(taken));
        var left = Customers(order) - Customers(taken);
        if (stageOf[0] < 0) problems.Add(L($"Baterija od {source.Kw:N0} kW ne može da pokrene ni stanicu na kojoj je ({Load(segments[0].Nodes) * ColdLoad:N0} kW sa potrošnjom posle prekida)."));
        else if (left > 0) notes.Add(L($"Baterija ne može da pokrene ceo deo: {left:N0} potrošača ostaje bez napona."));

        var usable = source.Kwh * Math.Max(0, source.SocPercent - ReservePercent) / 100;
        var net = loadKw - sunKw;
        double? hours = net > 1e-6 ? usable / net : null;
        if (usable <= 0) problems.Add(L($"Baterija je napunjena {source.SocPercent:0}%, a ispod {ReservePercent:0}% se ne prazni."));
        else if (hours < MinHours) problems.Add(L($"Baterija bi trajala samo {hours * 60:0} min."));
        if (sunKw > 0)
        {
            notes.Add(L($"Solari u delu mogu da daju {sunKw:N0} kW, ali oblak to može da prekine, pa baterija mora da nosi sve sama."));
            if (sunKw > loadKw + source.Kw) notes.Add(L($"Solari daju više nego što deo troši i baterija prima: ograniči ih na najviše {loadKw + source.Kw:N0} kW pre uključivanja."));
        }
        notes.Add(L("Struja kratkog spoja iz baterije je mala, pa zaštita izvoda ne vidi kvar u ostrvu: ostrvo radi uz nadzor, a kvar isključuje sama baterija."));

        // The open switches on the edge that lead to the rest of the network.
        var edge = boundary.Where(sw => model.Switches[sw].IsOperable).ToList();
        var start = new List<IslandStep>();
        foreach (var sw in edge) start.Add(new(L($"Proveri da je {model.Switches[sw].Id} isključen i stavi tablicu „ostrvo“, da ga niko ne uključi dok ostrvo radi."), sw, false));
        foreach (var cut in Enumerable.Reverse(cuts))
            start.Add(new(stageOf[cut] < 0
                ? L($"Isključi {model.Switches[segments[cut].Switch].Id}: baterija ne može da nosi i deo iza njega ({Stations(cut)}).")
                : L($"Isključi {model.Switches[segments[cut].Switch].Id}, da se deo uključuje u koracima."), segments[cut].Switch, false));
        start.Add(new(L($"Pokreni bateriju {source.Name} u režimu formiranja mreže (grid-forming): napaja {Stations(0)}.")));
        foreach (var cut in cuts.Where(c => stageOf[c] > 0).OrderBy(c => stageOf[c]).ThenBy(c => c))
            start.Add(new(L($"Kada se napon smiri, uključi {model.Switches[segments[cut].Switch].Id}: {Stations(cut)}."), segments[cut].Switch, true));
        start.Add(new(L("Prati napunjenost baterije; kada padne na rezervu, isključi ostrvo.")));

        // Back: where the supply will come from, preferably through a switch that is closed in the normal state.
        var back = edge.Where(sw => topology.IsLive(model.OtherNode(sw, parent.ContainsKey(model.Switches[sw].Bus) ? model.Switches[sw].Bus : model.BranchNode(model.Switches[sw].Branch))))
            .OrderByDescending(sw => model.NormalPositions[sw]).FirstOrDefault(-1);
        var @return = new List<IslandStep>();
        if (source.Synchronizes)
        {
            // The inverter matches voltage, frequency and angle to the network, so the part never goes dark.
            @return.Add(new(L($"Kada se napajanje vrati do granice ostrva: naloži invertoru baterije {source.Name} da se sinhronizuje sa mrežom.")));
            @return.Add(back >= 0
                ? new(L($"Skini tablicu i uključi {model.Switches[back].Id} kada je sinhronizam potvrđen: deo prelazi na mrežu bez prekida."), back, true)
                : new(L("Skini tablice i uključi granični aparat prema delu koji ima napon, kada je sinhronizam potvrđen: deo prelazi na mrežu bez prekida.")));
        }
        else
        {
            @return.Add(new(L("Kada se napajanje vrati do granice ostrva: isključi bateriju (ostrvo kratko ostaje bez napona; invertor ove baterije ne može da se sinhronizuje sa mrežom).")));
            @return.Add(back >= 0 ? new(L($"Skini tablicu i uključi {model.Switches[back].Id}: deo dobija napajanje iz mreže."), back, true)
                : new(L("Skini tablice i uključi granični aparat prema delu koji ima napon.")));
        }
        foreach (var cut in cuts.Where(c => closed[segments[c].Switch]))
            @return.Add(new(L($"Uključi {model.Switches[segments[cut].Switch].Id}, isključen zbog ostrva, kada deo ispred njega ima napon iz mreže."), segments[cut].Switch, true));
        @return.Add(new(L($"Vrati bateriju {source.Name} u rad sa mrežom (grid-following) i skini preostale tablice „ostrvo“.")));

        return new(source, supplied, Customers(taken), left, loadKw, sunKw, usable, hours, problems.Count == 0, problems, notes, edge, start, @return);
    }
}
