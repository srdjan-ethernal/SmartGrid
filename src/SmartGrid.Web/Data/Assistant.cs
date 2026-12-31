using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public sealed record AssistantLine(string Text, string? Href = null);

/// <param name="Command">How the question was understood, so that a misunderstanding is seen at once.</param>
/// <param name="AnswerId">In the book of the models, to say whether it was understood well.</param>
public sealed record AssistantReply(string Question, AskCommand Command, string Title, IReadOnlyList<AssistantLine> Lines, string? Href, string HrefText, long AnswerId, double Confidence, bool ByRules, bool Unclear = false)
{
    /// <summary>What was searched for, with what was taken from the question before.</summary>
    public string Asked { get; init; } = Question;
    /// <summary>The question was understood together with the one before it.</summary>
    public bool Continued { get; init; }
}

/// <summary>
/// Answers questions of the control room in plain words. The language model only says what is being asked; every number comes from the
/// same calculations and records as the pages. It never switches anything: for that it shows what would happen and where to do it.
/// </summary>
public sealed class Assistant(AccessGuard guard, GridEngine engine, LanguageModel language, ModelBook book, OutageReports outages, WorkOrders orders, RiskDesk risk, StockDesk stock,
    MeterCheckDesk meters, ProposalDesk proposals, RecordSearch records, IDbContextFactory<DmsDb> factory)
{
    private const int Shown = 8;
    /// <summary>Below this the model was guessing.</summary>
    public const double Sure = 0.5;

    private GridModel Model => engine.Model;

    public static IReadOnlyList<string> Examples => [L("Ko je sada bez struje?"), L("Šta ako ispadne izvod Z1?"), L("Koliki je SAIDI ove godine?"), L("Koliko će biti opterećenje sutra?"), L("Odakle se napaja Dom zdravlja?"), L("Koja ekipa je slobodna?")];

    /// <summary>What people usually want to know next. Each already says what is asked, so it is understood in every language.</summary>
    public static IReadOnlyList<(string Text, AskCommand Command)> Next(AskCommand c) => c.Do switch
    {
        "load" => [(L("A sutra?"), c with { Do = "forecast", When = "tomorrow" })],
        "reliability" when c.When != "last_year" => [(L("A prošle godine?"), c with { When = "last_year" })],
        "outages" when c.When != "yesterday" => [(L("A juče?"), c with { When = "yesterday" }), c.Place == "" ? (L("Koje ekipe su slobodne?"), new("crews")) : (L("Ko je tamo zvao?"), new("calls", c.Place))],
        "calls" when c.When != "yesterday" => [(L("A juče?"), c with { When = "yesterday" })],
        "effect" or "supply" or "station" when c.Place != "" => [(L("Koliki je tamo napon?"), new("voltage", c.Place)), (L("Koji nalozi su tamo otvoreni?"), new("orders", c.Place))],
        "orders" => [(L("Koje ekipe su slobodne?"), new("crews"))],
        _ => [],
    };

    /// <summary>One of <see cref="Next"/>. Nobody has written it, so it is no example.</summary>
    public async Task<AssistantReply?> GoOnAsync(string text, AskCommand command) =>
        await guard.RequireAsync(Roles.All) is { } user ? (await DoAsync(text, command, 0, 1, false, user.Role, text)) with { Continued = true } : null;

    /// <param name="before">The last answer, so that "and tomorrow?" can be understood.</param>
    public async Task<AssistantReply?> AskAsync(string question, AssistantReply? before = null, CancellationToken cancel = default)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user) return null;
        question = OutageDesk.Clip(question, 300);
        if (question == "") return null;
        var model = Model;
        var read = await language.AskAsync(question, w => PlaceFinder.Find(model, w) is not null, cancel);
        var follow = before is null ? null : LanguageRules.Follow(question, read.Value, before.Command);
        var command = follow ?? read.Value;
        // Without the earlier question the example would teach that "and tomorrow?" means the load.
        var row = await book.RecordAsync(new()
        {
            Scope = engine.Scope, Model = LanguageTasks.Name, Task = "ask", User = user.UserName!, Input = follow is null ? question : $"{before!.Question}\n{question}", Answer = JsonSerializer.Serialize(command, ModelBook.Json), Confidence = read.Confidence, ByRules = read.ByRules,
        }, cancel);
        var asked = follow is { Do: "search" } ? Joined(before!, follow, question) : question;
        // What the lists of words have joined is not a guess of the model.
        return await DoAsync(question, command, row.Id, follow is null ? read.Confidence : 1, read.ByRules, user.Role, asked) is var reply && follow is not null ? reply with { Continued = true } : reply;
    }

    /// <summary>The earlier search with another place, or with a few words more.</summary>
    private static string Joined(AssistantReply before, AskCommand now, string question) =>
        before.Command.Place != "" && now.Place != "" && now.Place != before.Command.Place && before.Asked.Contains(before.Command.Place, StringComparison.OrdinalIgnoreCase)
            ? before.Asked.Replace(before.Command.Place, now.Place, StringComparison.OrdinalIgnoreCase) : $"{before.Asked} {question}";

    /// <summary>The person says what was really meant. The answer is given again, and the correction is kept for the next training.</summary>
    public async Task<AssistantReply?> CorrectAsync(AssistantReply reply, string command)
    {
        if (await guard.RequireAsync(Roles.All) is not { } user || !LanguageTasks.Commands.Contains(command)) return null;
        var right = reply.Command with { Do = command };
        await using (var db = await factory.CreateDbContextAsync())
            if (await db.ModelAnswers.FirstOrDefaultAsync(a => a.Id == reply.AnswerId && a.Task == "ask") is { } row && row.User == user.UserName)
            {
                var text = JsonSerializer.Serialize(right, ModelBook.Json);
                (row.Verdict, row.Correction, row.DecidedBy, row.DecidedAt) = (text == row.Answer ? ModelVerdict.Confirmed : ModelVerdict.Corrected, text == row.Answer ? "" : text, user.UserName!, DateTime.UtcNow);
                await db.SaveChangesAsync();
            }
        return await DoAsync(reply.Question, right, reply.AnswerId, 1, false, user.Role, reply.Asked);
    }

    /// <summary>The top of the list of proposals, in the same order.</summary>
    private async Task<Found> FirstAsync()
    {
        const int most = 5;
        if (await proposals.ViewAsync() is not { } view) return new(L("O tome šta je prvo odlučuje dispečer."), []);
        var all = view.Items;
        return new(all.Count == 0 ? L("Trenutno nema ničega što bi trebalo uraditi pre redovnog posla.") : L($"Prvo uradi ovo: {all[0].Title}"),
            [.. all.Take(most).Select(p => new AssistantLine($"{Proposals.LevelText(p.Level)}: {p.Title}. {p.Why.FirstOrDefault()}", p.Link))], "/predlozi", L("Svi predlozi"));
    }

    private async Task<Found> SearchAsync(string question)
    {
        const int most = 5;
        var link = "/trazi?q=" + Uri.EscapeDataString(question);
        if (await records.FindAsync(question, most) is not { Found.Count: > 0 } answer) return new(L("O tome ništa nije zapisano."), [], link, L("Traži drugim rečima"));
        return new(answer.Latest is { } last ? L($"Poslednji put {ShowDay(last.At)}: {last.Title}") : L("Ništa nema sve što si tražio, a ovo je najbliže:"),
            [.. answer.Found.Select(f => new AssistantLine($"{ShowDay(f.Record.At)}, {f.Record.Title}. {string.Concat(f.Snippet.Select(s => s.Text))}", f.Record.Href))], link, L("Svi nađeni zapisi"));
    }

    private sealed record Found(string Title, IReadOnlyList<AssistantLine> Lines, string? Href = null, string HrefText = "");

    private async Task<AssistantReply> DoAsync(string question, AskCommand c, long id, double confidence, bool byRules, string role, string asked)
    {
        var place = c.Place == "" ? null : PlaceFinder.Find(Model, c.Place);
        Found found;
        // The place may be a material of the store, which is not in the network.
        if (c.Place != "" && place is null && c.Do is not ("stock" or "search" or "first" or "none"))
        {
            var near = PlaceFinder.Similar(Model, c.Place);
            found = new(L($"U mreži nema ničega pod imenom „{c.Place}“."), [.. near.Select(b => new AssistantLine(L($"Možda: {b.Id} {b.Name}"), Select(b.Id)))]);
        }
        else found = c.Do switch
        {
            "outages" => await OutagesAsync(c, place),
            "reliability" => await ReliabilityAsync(c, place),
            "worst" => await WorstAsync(c),
            "calls" => await CallsAsync(c, place, role),
            "orders" => await OrdersAsync(place),
            "crews" => await CrewsAsync(),
            "alarms" => Alarms(place),
            "load" => Load(place),
            "forecast" => Forecast(c, place),
            "voltage" => Voltage(place),
            "supply" => Supply(place),
            "effect" => Effect(place),
            "station" => Station(place),
            "faults" => Faults(place),
            "risk" => await RiskAsync(place),
            "customers" => await CustomersAsync(place, c.When == "now"),
            "stock" => await StockAsync(c.Place),
            "losses" => Losses(),
            "theft" => await TheftAsync(place),
            "works" => await WorksAsync(c, place),
            "first" => await FirstAsync(),
            "search" => await SearchAsync(asked),
            "switch" => Switching(place),
            _ => new(L("Na to ne umem da odgovorim."), [new(L("Pitaj me o mreži: prekidima, opterećenju, naponu, ekipama, nalozima, pouzdanosti, magacinu ili gubicima."))]),
        };
        return new(question, c, found.Title, found.Lines, found.Href, found.HrefText, id, confidence, byRules, !byRules && confidence < Sure) { Asked = asked };
    }

    private static string Select(string id) => $"/?izbor={Uri.EscapeDataString(id)}";
    private static string Power(double kw) => Math.Abs(kw) >= 1000 ? $"{kw / 1000:0.00} MW" : $"{kw:0} kW";
    private static Found NeedPlace(string what) => new(L("Na šta se odnosi pitanje?"), [new(what)]);

    /// <summary>The feeder a place belongs to in the present state, -1 when there is none.</summary>
    private int FeederOf(NamedPlace? place)
    {
        if (place?.Feeder is { } f) return f.Index;
        var node = place?.Bus?.Index ?? (place?.Branch is { } b ? Model.BranchNode(b.Index) : place?.Switch?.Bus) ?? -1;
        return node < 0 ? -1 : engine.Snapshot.Topology.NodeFeeder[node];
    }

    private IReadOnlySet<string> StationsOf(NamedPlace place) => place.Bus is { } bus ? new HashSet<string> { bus.Id }
        : FeederOf(place) is >= 0 and var f ? Model.Buses.Where(b => engine.Snapshot.Topology.NodeFeeder[b.Index] == f).Select(b => b.Id).ToHashSet() : new HashSet<string>();

    private async Task<Found> OutagesAsync(AskCommand c, NamedPlace? place)
    {
        var now = engine.Snapshot.Time;
        bool Here(OutageRow o) => place is null || place.Feeder is { } f && o.Feeder == f.Id || o.Section == place.Id || o.Device == place.Id || place.Bus is { } b && o.Stations.Any(s => s.Station == b.Id);
        var lines = new List<AssistantLine>();
        if (c.When is "" or "now")
        {
            if (place?.Bus is { } bus) lines.Add(new(engine.Snapshot.Supplied(bus.Index) ? L($"Stanica {place.Text} ima napon.") : L($"Stanica {place.Text} je bez napona."), Select(bus.Id)));
            var running = (await outages.RunningAsync(engine.Scope)).Where(Here).OrderByDescending(o => o.CustomersOut).ToList();
            lines.AddRange(running.Take(Shown).Select(o => new AssistantLine(L($"Prekid {o.Id}, izvod {(o.Feeder == "" ? "–" : o.Feeder)}: {o.CustomersOut:N0} potrošača bez napona, traje {o.Duration(now).Text()}")
                + (o.EstimatedAt is { } back ? L($", povratak se očekuje {Labels.Time(back)}") : ""), $"/prekidi/{o.Id}")));
            return new(running.Count == 0 ? L("Nema prekida u toku.") : L($"Prekida u toku: {running.Count}, bez napona je {running.Sum(o => o.CustomersOut):N0} potrošača."), lines, "/prekidi", L("Prekidi"));
        }
        var (from, to, period) = LanguageTasks.Period(c.When, now, "today");
        var past = (await outages.ComputeAsync(engine.Scope, Model.TotalCustomers, from, to, now)).Outages.Where(Here).OrderByDescending(o => o.StartedAt).ToList();
        lines.AddRange(past.Take(Shown).Select(o => new AssistantLine(L($"Prekid {o.Id}, {Labels.Time(o.StartedAt)}, izvod {(o.Feeder == "" ? "–" : o.Feeder)}, {o.Customers:N0} potrošača, trajao {o.Duration(now).Text()}, uzrok: {o.Cause.Text()}"), $"/prekidi/{o.Id}")));
        return new(L($"Prekida za period „{period}“: {past.Count}."), lines, "/prekidi", L("Prekidi"));
    }

    private async Task<Found> ReliabilityAsync(AskCommand c, NamedPlace? place)
    {
        var (from, to, period) = LanguageTasks.Period(c.When, engine.Snapshot.Time, "year");
        var report = await outages.ComputeAsync(engine.Scope, Model.TotalCustomers, from, to, engine.Snapshot.Time);
        var (figures, what) = (report.Total, L("cela mreža"));
        if (place is not null && FeederOf(place) is >= 0 and var f)
        {
            var id = Model.Feeders[f].Id;
            var own = report.Outages.Where(o => o.Feeder == id).ToList();
            figures = own.Aggregate(new Reliability(Model.TotalCustomers, 0, 0, 0, 0), (sum, o) => report.Shares[o.Id].Figures is var x
                ? sum with { CustomerMinutes = sum.CustomerMinutes + x.CustomerMinutes, SustainedInterruptions = sum.SustainedInterruptions + x.SustainedInterruptions, MomentaryInterruptions = sum.MomentaryInterruptions + x.MomentaryInterruptions } : sum);
            what = L($"izvod {id}, kao deo cele mreže");
        }
        return new(L($"SAIDI je {figures.Saidi:0.0} min, SAIFI {figures.Saifi:0.00} ({period}, {what})."),
            [new(L($"CAIDI: {figures.Caidi:0.0} min")), new(L($"Kratkih prekida po potrošaču (MAIFI): {figures.Maifi:0.00}")), new(L($"Ukupno prekida: {report.Outages.Count}"))], "/prekidi", L("Prekidi i pouzdanost"));
    }

    private async Task<Found> WorstAsync(AskCommand c)
    {
        var (from, to, period) = LanguageTasks.Period(c.When, engine.Snapshot.Time, "year");
        var report = await outages.ComputeAsync(engine.Scope, Model.TotalCustomers, from, to, engine.Snapshot.Time);
        var worst = report.ByFeeder.Take(5).ToList();
        return new(worst.Count == 0 ? L($"Nema prekida za period „{period}“.") : L($"Najslabiji izvodi po minutima bez napajanja ({period}):"),
            [.. worst.Select(g => new AssistantLine(L($"{g.Name}: {g.Figures.Saidi:0.0} min SAIDI, dugih prekida {g.Count}")))], "/oprema/ulaganja", L("Plan ulaganja"));
    }

    private async Task<Found> CallsAsync(AskCommand c, NamedPlace? place, string role)
    {
        await using var db = await factory.CreateDbContextAsync();
        var query = db.Calls.AsNoTracking().Where(x => x.Scope == engine.Scope);
        var period = "";
        if (c.When is "" or "now") query = query.Where(x => x.ClosedAt == null);
        else
        {
            (var from, var to, period) = LanguageTasks.Period(c.When, engine.Snapshot.Time, "today");
            query = query.Where(x => x.ReceivedAt >= from && x.ReceivedAt < to);
        }
        var calls = await query.OrderByDescending(x => x.Id).Take(2000).ToListAsync();
        if (place is not null) { var stations = StationsOf(place); calls = [.. calls.Where(x => stations.Contains(x.Station))]; }
        // Whoever only watches the network sees no words of the customers.
        var personal = Roles.Operators.Contains(role);
        return new(period == "" ? L($"Otvorenih prijava: {calls.Count}.") : L($"Prijava za period „{period}“: {calls.Count}."),
            [.. calls.GroupBy(x => x.Kind).Select(g => new AssistantLine($"{g.Key.Text()}: {g.Count()}")), .. calls.OrderByDescending(x => x.Kind == CallKind.Danger).Take(Shown)
                .Select(x => new AssistantLine(L($"Prijava {x.Id}, {Labels.Time(x.ReceivedAt)}, stanica {x.Station}: {x.Kind.Text()}") + (personal && x.Note != "" ? $" – {x.Note}" : "")))], "/prijave", L("Prijave"));
    }

    private async Task<Found> OrdersAsync(NamedPlace? place)
    {
        var active = (await orders.ListAsync(active: true)).ToList();
        if (place is not null)
        {
            var around = StationsOf(place);
            active = [.. active.Where(o => o.Element == place.Id || around.Contains(o.Element) || place.Bus is null && Model.Branches.Any(b => b.Id == o.Element && engine.Snapshot.Topology.NodeFeeder[Model.BranchNode(b.Index)] == FeederOf(place)))];
        }
        return new(L($"Otvorenih naloga: {active.Count}."), [.. active.OrderByDescending(o => o.Priority).Take(Shown)
            .Select(o => new AssistantLine($"{L($"Nalog {o.Id}")}: {o.Title} ({o.Status.Text()}{(o.Crew is { } crew ? $", {crew.Name}" : "")})", $"/nalozi/{o.Id}"))], "/nalozi", L("Nalozi"));
    }

    private async Task<Found> CrewsAsync()
    {
        var active = await orders.ListAsync(active: true);
        var crews = (await orders.CrewsAsync()).Where(c => c.Active).ToList();
        var busy = active.Where(o => o.CrewId != null && o.Status is OrderStatus.EnRoute or OrderStatus.Working).GroupBy(o => o.CrewId!.Value).ToDictionary(g => g.Key, g => g.First());
        var given = active.Where(o => o.CrewId != null && o.Status == OrderStatus.Assigned).GroupBy(o => o.CrewId!.Value).ToDictionary(g => g.Key, g => g.Count());
        var free = crews.Where(c => !busy.ContainsKey(c.Id)).ToList();
        return new(L($"Slobodnih ekipa: {free.Count} od {crews.Count}."),
            [.. free.Select(c => new AssistantLine(c.Name + (given.TryGetValue(c.Id, out var n) ? L($": slobodna, dodeljenih naloga {n}") : L(": slobodna")))), .. crews.Where(c => busy.ContainsKey(c.Id)).Select(c => new AssistantLine(L($"{c.Name}: radi na nalogu {busy[c.Id].Id}"), $"/nalozi/{busy[c.Id].Id}"))],
            "/mapa", L("Ekipe na mapi"));
    }

    private Found Alarms(NamedPlace? place)
    {
        var all = engine.Snapshot.Alarms.Where(a => a.Active && (place is null || a.Text.Contains(place.Id, StringComparison.OrdinalIgnoreCase))).OrderByDescending(a => a.Severity).ThenByDescending(a => a.RaisedAt).ToList();
        return new(L($"Aktivnih alarma: {all.Count}, nepotvrđenih {all.Count(a => !a.Acknowledged)}."), [.. all.Take(Shown).Select(a => new AssistantLine($"{Labels.Time(a.RaisedAt)} {a.Text}"))], "/alarmi", L("Alarmi"));
    }

    private Found Load(NamedPlace? place)
    {
        var (s, flow) = (engine.Snapshot, engine.Snapshot.Flow);
        if (place?.Bus is { IsSource: false } bus)
            return new(s.Supplied(bus.Index) ? L($"Stanica {place.Text} sada uzima {Power(s.DemandKw[bus.Index])}.") : L($"Stanica {place.Text} je bez napona."), [new(L($"Najviše što obično uzima: {Power(bus.PeakKw)}"), Select(bus.Id))], "/opterecenje", L("Opterećenje"));
        if (place?.Branch is { } branch)
            return new(L($"Deonica {branch.Id}: {flow.CurrentA[branch.Index]:0} A, {flow.LoadingPercent[branch.Index]:0}% dozvoljene struje."), [], "/opterecenje", L("Opterećenje"));
        if (FeederOf(place) is >= 0 and var f)
        {
            var top = Model.Branches.Where(b => s.Topology.NodeFeeder[Model.BranchNode(b.Index)] == f).OrderByDescending(b => flow.LoadingPercent[b.Index]).FirstOrDefault();
            return new(L($"Izvod {Model.Feeders[f].Id} sada nosi {Power(flow.FeederKw[f])}."), top is null ? [] : [new(L($"Najopterećenija deonica: {top.Id}, {flow.LoadingPercent[top.Index]:0}%"), Select(top.Id))], "/opterecenje", L("Opterećenje"));
        }
        return new(L($"Mreža sada uzima {Power(flow.SubstationKw.Sum())}."),
            [.. Model.Substations.Select(x => new AssistantLine(L($"Transformator {x.Name}: {flow.SubstationLoadingPercent[x.Index]:0}%"))), .. Model.Feeders.OrderByDescending(x => flow.FeederKw[x.Index]).Take(5).Select(x => new AssistantLine(L($"Izvod {x.Id}: {Power(flow.FeederKw[x.Index])}")))], "/opterecenje", L("Opterećenje"));
    }

    private Found Forecast(AskCommand c, NamedPlace? place)
    {
        var now = engine.Snapshot.Time;
        var (from, to, text) = c.When == "week" ? (now, now.Date.AddDays(8), L("narednih sedam dana")) : c.When is "today" or "now" ? (now, now.Date.AddDays(1), L("danas")) : (now.Date.AddDays(1), now.Date.AddDays(2), L("sutra"));
        List<DateTime> times = [];
        for (var t = from; t < to; t = t.AddMinutes(30)) times.Add(t);
        if (times.Count == 0) times.Add(now);
        var one = place is null ? -1 : FeederOf(place);
        if (place is not null && one < 0) return NeedPlace(L("Prognoza postoji za izvode i za celu mrežu."));
        var forecast = engine.Forecast;
        var (total, high) = (new double[times.Count], new double[times.Count]);
        var (networks, simple, usual) = (0, 0, 0);
        foreach (var f in one >= 0 ? [Model.Feeders[one]] : Model.Feeders)
        {
            if (forecast?.Feeders.GetValueOrDefault(f.Id) is { Usable: true } x)
            {
                if (x.UsesNetwork) networks++; else simple++;
                for (var i = 0; i < times.Count; i++)
                {
                    var kw = x.Kw(times[i], forecast.Temperatures);
                    total[i] += kw;
                    high[i] += x.UsesNetwork && x.Network.TryGetValue(DateOnly.FromDateTime(times[i]), out var day) ? Math.Max(kw, day.High[times[i].Hour]) : kw * (1 + x.Check!.Margin);
                }
                continue;
            }
            usual++;
            var curve = engine.UsualKw(f.Index, times);
            for (var i = 0; i < times.Count; i++) (total[i], high[i]) = (total[i] + curve[i], high[i] + curve[i]);
        }
        var peak = Array.IndexOf(total, total.Max());
        List<AssistantLine> lines = [];
        if (high[peak] > total[peak] * 1.005) lines.Add(new(L($"Treba računati i sa {Power(high[peak])}.")));
        if (usual > 0) lines.Add(new(L($"Izvoda bez dovoljno merenja, za njih važe uobičajene krive: {usual}")));
        if (networks > 0) lines.Add(new(L($"Izvoda sa prognozom neuronske mreže: {networks}, sa jednostavnom: {simple}")));
        return new(L($"Najveće opterećenje za {(one >= 0 ? L($"izvod {Model.Feeders[one].Id}") : L("celu mrežu"))} ({text}) očekuje se oko {times[peak]:HH:mm}{(c.When == "week" ? " " + ShowShort(times[peak]) : "")}: {Power(total[peak])}."), lines, "/prognoza", L("Prognoza"));
    }

    private Found Voltage(NamedPlace? place)
    {
        var flow = engine.Snapshot.Flow;
        string Kv(Bus b) => $"{flow.VoltagePu[b.Index] * Model.Kv(b.Index):0.00} kV ({flow.VoltagePu[b.Index] * 100:0.0}%)";
        if (place?.Bus is { } bus)
            return new(double.IsNaN(flow.VoltagePu[bus.Index]) ? L($"Stanica {place.Text} je bez napona.") : L($"Napon u stanici {place.Text}: {Kv(bus)}."), [], "/napon", L("Napon"));
        var some = Model.Buses.Where(b => !b.IsSource && !double.IsNaN(flow.VoltagePu[b.Index]) && (place is null || engine.Snapshot.Topology.NodeFeeder[b.Index] == FeederOf(place))).OrderBy(b => flow.VoltagePu[b.Index]).ToList();
        if (some.Count == 0) return new(L("Nema stanica pod naponom."), []);
        return new(L($"Najniži napon je u stanici {some[0].Id} {some[0].Name}: {Kv(some[0])}."), [new(L($"Najviši: {some[^1].Id} {some[^1].Name}, {Kv(some[^1])}"), Select(some[^1].Id)), .. some.Skip(1).Take(3).Select(b => new AssistantLine($"{b.Id} {b.Name}: {Kv(b)}", Select(b.Id)))], "/napon", L("Napon"));
    }

    private Found Supply(NamedPlace? place)
    {
        if (place is null) return NeedPlace(L("Reci koju stanicu ili izvod."));
        var topology = engine.Snapshot.Topology;
        var f = FeederOf(place);
        if (f == Topology.Dead) return new(L($"{place.Text} trenutno nema napajanje."), []);
        if (f < 0) return new(L($"{place.Text} je na sabirnicama napojne trafostanice."), []);
        var feeder = Model.Feeders[f];
        // Open ends that touch another feeder: the way supply can come from elsewhere.
        var ties = Model.Switches.Where(s => !engine.Snapshot.Closed[s.Index]).Select(s => (Switch: s, Mine: topology.NodeFeeder[s.Bus], Other: topology.NodeFeeder[Model.BranchNode(s.Branch)]))
            .Where(t => t.Mine != t.Other && (t.Mine == f && t.Other >= 0 || t.Other == f && t.Mine >= 0)).Take(5).ToList();
        return new(L($"{place.Text} se napaja iz {Model.Substations[feeder.Substation].Name}, izvod {feeder.Id}."),
            ties.Count == 0 ? [new(L("Nema rezervnog napajanja sa drugog izvoda."))] : [.. ties.Select(t => new AssistantLine(L($"Rezerva preko aparata {t.Switch.Id} sa izvoda {Model.Feeders[t.Mine == f ? t.Other : t.Mine].Id}"), Select(t.Switch.Id)))], Select(place.Bus?.Id ?? Model.Switches[feeder.HeadSwitch].Id), L("Prikaži na šemi"));
    }

    private Found Effect(NamedPlace? place)
    {
        if (place is null) return NeedPlace(L("Reci koji izvod, stanicu, deonicu ili aparat."));
        var topology = engine.Snapshot.Topology;
        var sw = place.Switch?.Index ?? (place.Feeder is { } f ? f.HeadSwitch : topology.ParentSwitch[place.Bus?.Index ?? Model.BranchNode(place.Branch!.Index)]);
        if (sw < 0) return new(L($"{place.Text} trenutno nema napajanje ili je na sabirnicama napojne trafostanice."), []);
        var after = (bool[])engine.Snapshot.Closed.Clone();
        after[sw] = false;
        var then = Topology.Trace(Model, after, Model.Substations.Where(s => topology.IsLive(s.Bus)).Select(s => s.Index));
        var dark = Model.Buses.Where(b => topology.IsLive(b.Index) && !then.IsLive(b.Index) && !b.IsSource).ToList();
        return new(L($"Bez napajanja bi ostalo {dark.Sum(b => b.Customers):N0} potrošača u {dark.Count} stanica."),
            [new(L($"Aparat: {Model.Switches[sw].Id}"), Select(Model.Switches[sw].Id)), .. dark.OrderByDescending(b => b.Customers).Take(Shown).Select(b => new AssistantLine(L($"{b.Id} {b.Name}: {b.Customers:N0} potrošača"), Select(b.Id)))], "/n-1", L("Provera N-1"));
    }

    private Found Station(NamedPlace? place)
    {
        if (place is null) return NeedPlace(L("Reci koju stanicu ili izvod."));
        if (place.Bus is not { } b) return Load(place);
        var f = FeederOf(place);
        return new(place.Text, [new(L($"Potrošača: {b.Customers:N0}")), new(L($"Izvod: {(f >= 0 ? Model.Feeders[f].Id : "–")}")), new(L($"Najveća potrošnja: {Power(b.PeakKw)}")), .. b.PvKwp > 0 ? new[] { new AssistantLine(L($"Solarni paneli: {b.PvKwp:0} kWp")) } : [],
            new(engine.Snapshot.Supplied(b.Index) ? L($"Sada uzima {Power(engine.Snapshot.DemandKw[b.Index])}") : L("Sada je bez napona"))], Select(b.Id), L("Prikaži na šemi"));
    }

    private Found Faults(NamedPlace? place)
    {
        var s = engine.Snapshot;
        var faults = s.Faults.Where(f => place is null || f.Nodes.Contains(place.Bus?.Index ?? -1) || Model.Switches[f.TrippedBreaker].Branch is var b && Model.Feeders.Any(x => x.HeadSwitch == f.TrippedBreaker && x.Index == (place.Feeder?.Index ?? -1)) || place.Branch is { } br && f.Nodes.Contains(Model.BranchNode(br.Index))).ToList();
        return new(faults.Count == 0 ? L("Sistem trenutno ne vidi kvar.") : L($"Kvarova: {faults.Count}."), [.. faults.Take(Shown).Select(f => new AssistantLine(
            s.FaultPlaces.TryGetValue(f.Id, out var pinned) ? L($"Mesto kvara: {pinned.Text}") : f is { Located: true, Branch: >= 0 } ? L($"Kvar je na deonici {Model.Branches[f.Branch].Id}")
            : L($"Kvar je iza prekidača {Model.Switches[f.TrippedBreaker].Id}, mesto još nije određeno"), f is { Located: true, Branch: >= 0 } ? Select(Model.Branches[f.Branch].Id) : null))], "/kvar/lokacija", L("Lokacija kvara"));
    }

    private async Task<Found> RiskAsync(NamedPlace? place)
    {
        if (await risk.ViewAsync(new()) is not { } view) return new(L("Rizik trenutno ne može da se izračuna."), []);
        var r = view.Result;
        var feeder = place is null ? null : FeederOf(place) is >= 0 and var f ? Model.Feeders[f].Id : null;
        return new(L($"Za naredna dva dana očekuje se {r.ExpectedFaults:0.0} kvarova, a obično bi ih bilo {r.Usual:0.0}."),
            [.. r.Feeders.Where(x => feeder is null || x.Feeder == feeder).OrderByDescending(x => x.ExpectedFaults).Take(5).Select(x => new AssistantLine(L($"Izvod {x.Feeder}: verovatnoća kvara {x.Probability:0%}") + (x.Why == "" ? "" : $" ({x.Why})")))], "/rizik", L("Rizik od kvara"));
    }

    private async Task<Found> CustomersAsync(NamedPlace? place, bool dark)
    {
        await using var db = await factory.CreateDbContextAsync();
        var all = await db.KeyCustomers.AsNoTracking().OrderBy(k => k.Name).ToListAsync();
        if (place is not null) { var stations = StationsOf(place); all = [.. all.Where(k => stations.Contains(k.Station))]; }
        var off = all.Where(k => Model.Buses.FirstOrDefault(b => b.Id == k.Station) is { } b && !engine.Snapshot.Supplied(b.Index)).ToHashSet();
        if (dark) all = [.. all.Where(off.Contains)];
        return new(dark ? L($"Važnih potrošača bez napona: {all.Count}.") : L($"Važnih potrošača: {all.Count}, bez napona {off.Count}."),
            [.. all.OrderByDescending(off.Contains).Take(Shown).Select(k => new AssistantLine(L($"{k.Name}, stanica {k.Station}") + (off.Contains(k) ? L(": bez napona") : ""), Select(k.Station)))], "/veze", L("Važni potrošači"));
    }

    private async Task<Found> StockAsync(string material)
    {
        if (await stock.ViewAsync() is not { } view) return new(L("Magacin vide samo dispečeri."), []);
        var stem = LanguageTasks.Plain(material).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w[..Math.Min(w.Length, Math.Max(4, w.Length - 3))]).ToList();
        var items = view.Items.Where(i => stem.Count == 0 || stem.Any(w => LanguageTasks.Plain(i.Name).Contains(w, StringComparison.Ordinal))).ToList();
        var few = view.Items.Count(i => i.Quantity < i.Minimum);
        return new(material == "" ? L($"U magacinu je {view.Items.Count} stavki, ispod najmanje količine {few}.") : items.Count == 0 ? L($"U magacinu nema stavke „{material}“.") : L($"Nađeno stavki: {items.Count}."),
            [.. items.OrderBy(i => i.Minimum > 0 ? i.Quantity / i.Minimum : 9).Take(Shown).Select(i => new AssistantLine($"{i.Name}: {i.Quantity:0.##} {i.Unit}" + (i.Quantity < i.Minimum ? L($", najmanje treba {i.Minimum:0.##}") : "")))], "/magacin", L("Magacin"));
    }

    private Found Losses()
    {
        var flow = engine.Snapshot.Flow;
        var total = flow.SubstationKw.Sum();
        return new(L($"Gubici u mreži su sada {Power(flow.LossesKw)}, to jest {(total > 0 ? flow.LossesKw / total * 100 : 0):0.0}% preuzete snage."), [new(L("Gubici za duži period i po izvodima su na strani Gubici po mesecima."), "/gubici")], "/gubici", L("Gubici po mesecima"));
    }

    private async Task<Found> TheftAsync(NamedPlace? place)
    {
        if (await meters.ViewAsync() is not { } view) return new(L("Brojila trenutno ne mogu da se provere."), []);
        var stations = place is null ? null : StationsOf(place);
        var some = view.Suspects.Where(x => stations is null || stations.Contains(x.Station.Id)).ToList();
        return new(L($"Mernih mesta za kontrolu: {some.Count}."), [.. some.Take(Shown).Select(x => new AssistantLine($"{x.Number}, {x.Station.Id} {x.Station.Name}: {string.Join("; ", x.Reasons)}"))], "/brojila/kontrola", L("Neovlašćena potrošnja"));
    }

    private async Task<Found> WorksAsync(AskCommand c, NamedPlace? place)
    {
        var now = engine.Snapshot.Time;
        var (from, to, text) = c.When switch
        {
            "tomorrow" => (now.Date.AddDays(1), now.Date.AddDays(2), L("sutra")), "today" or "now" => (now.Date, now.Date.AddDays(1), L("danas")), "month" => (now.Date, now.Date.AddDays(30), L("narednih trideset dana")), _ => (now.Date, now.Date.AddDays(7), L("narednih sedam dana")),
        };
        var works = (await orders.PlannedAsync(from, to)).Where(w => place is null || w.Order.Element == place.Id || StationsOf(place).Contains(w.Order.Element)).ToList();
        return new(L($"Planiranih radova ({text}): {works.Count}."), [.. works.Take(Shown).Select(w => new AssistantLine($"{Labels.Time(w.Order.PlannedFrom)}: {w.Order.Title}", $"/nalozi/{w.Order.Id}"))], "/radovi", L("Planirani radovi"));
    }

    private Found Switching(NamedPlace? place)
    {
        if (place is null) return new(L("Pomoćnik ne upravlja aparatima. Komandu dispečer daje na šemi, uz proveru i potvrdu."), [], "/", L("Šema mreže"));
        var effect = Effect(place);
        var sw = place.Switch?.Id ?? (place.Feeder is { } f ? Model.Switches[f.HeadSwitch].Id : place.Id);
        return new(L("Pomoćnik ne upravlja aparatima. Komandu dispečer daje na šemi, uz proveru i potvrdu."), [new(L("Ako bi se isključilo:")), new(effect.Title), .. effect.Lines.Take(3)], Select(sw), L("Otvori na šemi"));
    }
}
