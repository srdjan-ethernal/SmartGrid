namespace SmartGrid.Core;

/// <summary>Alarms that have one cause, told as one thing that is happening.</summary>
/// <param name="Alarms">The cause first, then what follows from it, the oldest first.</param>
/// <param name="Place">The feeder or the substation, empty when there is none.</param>
/// <param name="Customers">Without supply because of it, 0 when nobody is or it is not known.</param>
/// <param name="Next">What to do first.</param>
/// <param name="Link">The page on which it is done.</param>
public sealed record AlarmEvent(string Key, string Title, Severity Severity, DateTime From, IReadOnlyList<Alarm> Alarms, string Place, int Customers, string Next, string Link)
{
    public bool Active => Alarms.Any(a => a.Active);
    public bool Acknowledged => Alarms.All(a => a.Acknowledged);
}

/// <summary>
/// Joins the alarms by their cause: a trip of a breaker brings dozens of others with it, and the dispatcher needs the one behind them.
/// Plain rules over the network, so that everybody can check why two alarms are together. Nothing is hidden, only put in order.
/// </summary>
public static class AlarmEvents
{
    /// <summary>What follows from a cause can be noticed a little before it.</summary>
    private static readonly TimeSpan Before = TimeSpan.FromMinutes(2);

    private enum Family { Supply, Fault, Link, Earth, Island, Load, Position, Late, Plan, Sensor, Protection, Plant, Outage, Other }

    private sealed record Seen(Alarm Alarm, Family Family, int[] Feeders, int Substation);

    public static IReadOnlyList<AlarmEvent> Group(GridModel model, GridSnapshot s)
    {
        if (s.Alarms.Count == 0) return [];
        var normal = Topology.Trace(model, model.NormalState());
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index);
        var branches = model.Branches.ToDictionary(b => b.Id, b => b.Index);
        var switches = model.Switches.ToDictionary(x => x.Id, x => x.Index);
        var dead = model.Buses.Where(b => !b.IsSource && !s.Supplied(b.Index)).ToList();
        int SubstationOf(int feeder) => feeder >= 0 ? model.Feeders[feeder].Substation : -1;

        Seen Look(Alarm a)
        {
            var at = a.Key.IndexOf(':');
            var (kind, id) = at < 0 ? (a.Key, "") : (a.Key[..at], a.Key[(at + 1)..]);
            Seen Node(Family family, params int[] nodes)
            {
                int[] feeders = [.. nodes.SelectMany(n => new[] { normal.NodeFeeder[n], s.Topology.NodeFeeder[n] }).Where(f => f >= 0).Distinct()];
                return new(a, family, feeders, feeders.Length > 0 ? SubstationOf(feeders[0]) : nodes.Select(n => normal.NodeSubstation[n]).FirstOrDefault(-1));
            }
            Seen Substation(Family family) => new(a, family, [], int.TryParse(id, out var i) && i >= 0 && i < model.Substations.Count ? i : -1);
            Seen Switch(Family family) => switches.TryGetValue(id, out var sw) ? Node(family, model.Switches[sw].Bus, model.BranchNode(model.Switches[sw].Branch)) : new(a, family, [], -1);
            Seen Element(Family family) => branches.TryGetValue(id, out var b) ? Node(family, model.BranchNode(b)) : buses.TryGetValue(id, out var n) ? Node(family, n) : Switch(family);
            switch (kind)
            {
                case "fault":
                    if (s.Faults.FirstOrDefault(f => f.Id.ToString() == id) is not { } fault) return new(a, Family.Fault, [], -1);
                    var head = model.Feeders.FirstOrDefault(f => f.HeadSwitch == fault.TrippedBreaker);
                    var trip = model.Switches[fault.TrippedBreaker];
                    return head is not null ? new(a, Family.Fault, [head.Index], head.Substation) : Node(Family.Fault, model.BranchNode(trip.Branch));
                case "nosupply": return Substation(Family.Supply);
                case "supplytrip": return new(a, Family.Supply, [], -1);
                case "doubt": return Substation(Family.Position);
                case "trafo" or "thermal": return Substation(Family.Load);
                case "load" or "volt": return Element(Family.Load);
                case "ahead": return id.IndexOf(':') is >= 0 and var c && id[(c + 1)..] is var name && (branches.ContainsKey(name) || buses.ContainsKey(name))
                    ? branches.TryGetValue(name, out var br) ? Node(Family.Load, model.BranchNode(br)) : Node(Family.Load, buses[name]) : new(a, Family.Load, [], -1);
                case "command" or "work": return Switch(Family.Position);
                case "positions" or "loop": return new(a, Family.Position, [], -1);
                case "blind" or "group": return Switch(Family.Protection);
                case "link": return new(a, Family.Link, [], -1);
                case "earth": return new(a, Family.Earth, [], -1);
                case "island" or "island-back": return new(a, Family.Island, [], -1);
                case "plant" or "excess": return new(a, Family.Plant, [], -1);
                case "stuck": return new(a, Family.Late, [], -1);
                case "n1": return new(a, Family.Plan, [], -1);
                case "sensor": return new(a, Family.Sensor, [], -1);
                case "outage": return new(a, Family.Outage, [], -1);
                default: return new(a, Family.Other, [], -1);
            }
        }

        var left = s.Alarms.OrderBy(a => a.RaisedAt).Select(Look).ToList();
        List<AlarmEvent> events = [];

        // First what the others can follow from: a substation without supply, then a tripped breaker.
        var causes = left.Where(x => x.Alarm.Active && (x.Family == Family.Supply && x.Substation >= 0 || x.Family == Family.Fault && x.Feeders.Length > 0))
            .OrderBy(x => x.Family).ThenBy(x => x.Alarm.RaisedAt).ToList();
        foreach (var cause in causes)
        {
            if (!left.Remove(cause)) continue;
            var supply = cause.Family == Family.Supply;
            HashSet<int> feeders = supply ? [.. model.Feeders.Where(f => f.Substation == cause.Substation).Select(f => f.Index)] : [.. cause.Feeders];
            // Neighbours that have taken over a part of it carry more because of it.
            var own = model.Buses.Where(b => normal.NodeFeeder[b.Index] is >= 0 and var f && feeders.Contains(f)).ToList();
            var helping = own.Select(b => s.Topology.NodeFeeder[b.Index]).Where(f => f >= 0).ToHashSet();
            var follow = left.Where(x => x.Alarm.RaisedAt >= cause.Alarm.RaisedAt - Before && x.Family is Family.Load or Family.Position or Family.Protection or Family.Fault or Family.Supply
                && (x.Family != Family.Fault && x.Feeders.Any(f => feeders.Contains(f) || helping.Contains(f))
                    || supply && (x.Substation == cause.Substation || x.Family == Family.Supply && x.Substation < 0))).ToList();
            // The number of all customers without supply belongs to the cause when there is only one.
            if (causes.Count == 1) follow.AddRange(left.Where(x => x.Family == Family.Outage));
            left.RemoveAll(follow.Contains);
            var where = supply ? model.Substations[cause.Substation].Name : model.Feeders[cause.Feeders[0]].Id;
            var customers = own.Where(b => !s.Supplied(b.Index)).Sum(b => b.Customers);
            events.Add(Make(cause.Alarm.Key, cause.Alarm.Text, cause.Family, [cause, .. follow], where, customers));
        }

        // The rest by the same kind of trouble at the same place.
        foreach (var g in left.GroupBy(x => x.Family is Family.Load or Family.Position or Family.Protection && x.Feeders.Length > 0 ? (x.Family, "f" + x.Feeders[0])
                     : x.Family is Family.Load or Family.Position && x.Substation >= 0 ? (x.Family, "s" + x.Substation)
                     : x.Family is Family.Late or Family.Link or Family.Sensor or Family.Plan or Family.Plant or Family.Protection ? (x.Family, "") : (x.Family, x.Alarm.Key)))
        {
            var all = g.ToList();
            var place = all[0].Feeders.Length > 0 ? model.Feeders[all[0].Feeders[0]].Id : all[0].Substation >= 0 ? model.Substations[all[0].Substation].Name : "";
            var title = all.Count == 1 ? all[0].Alarm.Text : Title(g.Key.Family, place, all.Count);
            events.Add(Make(g.Min(x => x.Alarm.Key)!, title, g.Key.Family, all, place, g.Key.Family == Family.Outage ? dead.Sum(b => b.Customers) : 0));
        }
        return [.. events.OrderByDescending(e => e.Active).ThenByDescending(e => e.Severity).ThenByDescending(e => e.Customers).ThenBy(e => e.From)];

        AlarmEvent Make(string key, string title, Family family, List<Seen> all, string place, int customers)
        {
            var (next, link) = Next(family, all, s);
            var active = all.Where(x => x.Alarm.Active).ToList();
            return new(key, title, (active.Count > 0 ? active : all).Max(x => x.Alarm.Severity), all.Min(x => x.Alarm.RaisedAt), [.. all.Select(x => x.Alarm)], place, customers, next, link);
        }
    }

    private static string Title(Family family, string place, int count) => family switch
    {
        Family.Load => place == "" ? L("Opterećenje i napon van granica") : L($"{place}: opterećenje i napon van granica"),
        Family.Position => place == "" ? L("Položaji aparata nisu pouzdani") : L($"{place}: položaji aparata nisu pouzdani"),
        Family.Protection => place == "" ? L("Zaštita traži pažnju") : L($"{place}: zaštita traži pažnju"),
        Family.Late => L($"Posao koji kasni: {count}"),
        Family.Link => L($"Nema veze sa opremom na {count} mesta"),
        Family.Sensor => L($"Senzori u stanicama javljaju {count} alarma"),
        Family.Plan => L($"Provera N-1 našla je {count} slabih mesta"),
        _ => L($"Elektrane: {count} upozorenja"),
    };

    private static (string Next, string Link) Next(Family family, List<Seen> all, GridSnapshot s)
    {
        if (all.All(x => !x.Alarm.Active)) return (L("Uzrok je prestao. Pogledaj i potvrdi."), "/dnevnik");
        if (family is Family.Fault or Family.Supply && s.Plans.Any(p => p.Status == PlanStatus.Proposed)) return (L("Plan preklapanja čeka tvoje odobrenje."), "/");
        return family switch
        {
            Family.Fault when s.Plans.Any(p => p.IsActive) => (L("Plan se izvršava, prati korake."), "/"),
            Family.Fault when s.Faults.Any(f => "fault:" + f.Id == all[0].Alarm.Key && !f.Located) => (L("Odredi mesto kvara i pošalji ekipu."), "/kvar/lokacija"),
            Family.Fault => (L("Mesto kvara je poznato. Proveri da li je ekipa poslata."), "/prekidi"),
            Family.Supply => (L("Proveri mrežu iznad ove stanice i mogućnost prebacivanja."), "/napojna"),
            Family.Link => (L("Proveri vezu pre komandi: slika mreže je možda stara."), "/scada"),
            Family.Earth => (L("Nađi izvod sa zemljospojem."), "/kvar/zemljospoj"),
            Family.Island => (L("Prati ostrvo i povratak na mrežu."), "/ostrvo"),
            Family.Load when all.All(x => x.Alarm.Key.StartsWith("volt:", StringComparison.Ordinal)) => (L("Pogledaj predlog za napon."), "/napon"),
            Family.Load => (L("Napravi plan rasterećenja."), "/opterecenje"),
            Family.Position => (L("Proveri položaj aparata na terenu pre sledeće komande."), "/"),
            Family.Late => (L("Otvori naloge i prekide koji kasne."), "/nalozi"),
            Family.Plan => (L("Pogledaj šta bi ostalo bez rezerve."), "/n-1"),
            Family.Sensor => (L("Pogledaj koja stanica javlja alarm."), "/senzori"),
            Family.Protection => (L("Proveri podešenja zaštite."), "/zastita"),
            Family.Plant => (L("Pogledaj elektrane."), "/elektrane"),
            Family.Outage => (L("Pogledaj prekide u toku."), "/prekidi"),
            _ => (L("Pogledaj opis."), "/dnevnik"),
        };
    }
}
