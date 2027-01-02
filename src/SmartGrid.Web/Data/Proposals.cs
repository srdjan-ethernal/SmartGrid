using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>When it has to be done.</summary>
public enum ProposalLevel { Now, Today, Week }

public enum ProposalDecision { Accepted, Later, Rejected }

/// <summary>What a person has decided about a proposal. Kept as an example for a later training, with what was known at that moment.</summary>
public sealed class ProposalRow
{
    public long Id { get; set; }
    public string Scope { get; set; } = "";
    public string Kind { get; set; } = "";
    /// <summary>The same thing proposed again has the same key.</summary>
    public string Key { get; set; } = "";
    public ProposalLevel Level { get; set; }
    public string Title { get; set; } = "";
    public string Why { get; set; } = "";
    /// <summary>JSON: the numbers behind it.</summary>
    public string Facts { get; set; } = "{}";
    public ProposalDecision Decision { get; set; }
    /// <summary>One of <see cref="Proposals.Reasons"/> for a rejected one, otherwise empty.</summary>
    public string Reason { get; set; } = "";
    public string Note { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>Time in the grid.</summary>
    public DateTime At { get; set; }
    /// <summary>The order that came of it.</summary>
    public int? OrderId { get; set; }
}

/// <param name="Why">Every fact it rests on, one a line.</param>
/// <param name="Effect">What is gained, or what may happen without it.</param>
/// <param name="Customers">For the order of the list.</param>
/// <param name="Payload">What the service behind it needs to carry it out.</param>
public sealed record Proposal(string Kind, string Key, ProposalLevel Level, string Title, IReadOnlyList<string> Why, string Effect, string Link, int Customers)
{
    /// <summary>The order that an acceptance opens. Null when the work is done on the page behind the link.</summary>
    public OrderInput? Draft { get; init; }
    public object? Payload { get; init; }
    public IReadOnlyDictionary<string, object> Facts { get; init; } = new Dictionary<string, object>();
}

/// <param name="More">Kinds with more of them than are shown.</param>
/// <param name="Unread">Sources that could not be read this time.</param>
public sealed record ProposalView(IReadOnlyList<Proposal> Items, IReadOnlyList<(string Kind, int Count)> More, IReadOnlyList<string> Unread, DateTime At)
{
    /// <summary>Kinds that were wrong too often lately.</summary>
    public IReadOnlyList<ProposalStat> Quiet { get; init; } = [];
}

/// <param name="Right">It was done, or what it warned of has happened.</param>
/// <param name="Wrong">A person said that it was not true or not worth it, or cancelled the order.</param>
public sealed record ProposalStat(string Kind, int Accepted, int Later, int Rejected, string? Reason, int Right = 0, int Wrong = 0)
{
    /// <summary>Wrong so often that only one of the kind is shown at a time. Danger to people is never put aside.</summary>
    public bool Quiet => Kind is not ("danger" or "medical") && Right + Wrong >= ProposalTrack.Enough && Right < ProposalTrack.Poor * (Right + Wrong);
}

public static class Proposals
{
    /// <summary>So many of one kind at once, so that forty old inspections do not cover a wire on the ground.</summary>
    public const int OfAKind = 5;
    public const int StatDays = 90;
    public static readonly IReadOnlyList<string> Reasons = ["known", "wrong", "minor", "no_means", "other"];

    /// <summary>How long a decision holds before the same thing may be proposed again.</summary>
    public static TimeSpan HiddenFor(ProposalRow row) => row.Decision switch
    {
        ProposalDecision.Later => TimeSpan.FromHours(12),
        ProposalDecision.Rejected when row.Reason == "no_means" => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(30),
    };

    public static string KindText(string kind) => kind switch
    {
        "danger" => L("Opasnost"), "medical" => L("Medicinski uređaj"), "follow" => L("Trajna popravka"), "cable" => L("Kabl koji najavljuje kvar"), "repeated" => L("Kvarovi se ponavljaju"),
        "job" => L("Zakasnelo održavanje"), "stock" => L("Magacin"), "meter" => L("Provera brojila"), "place" => L("Brojilo na pogrešnoj stanici"), "pattern" => L("Zajedničko kvarovima"), "again" => L("Prijava koja se vraća"), "promise" => L("Obećano u belešci"), "omen" => L("Kratki prekidi"), "twin" => L("Dva naloga za isti posao"), "late" => L("Neće stići"), "unseen" => L("Prekid koji nije upisan"), "sequel" => L("Alarm pred prekid"), "volts" => L("Pritužbe na napon"), "stale" => L("Zastarela provera priključenja"), "rest" => L("Umorna ekipa"), "key" => L("Važan potrošač"), "clock" => L("Vreme prekida"), "grown" => L("Nagli porast potrošnje"), "ban" => L("Zaboravljena zabrana"), "normal" => L("Uklopno stanje"), "remote" => L("Daljinski aparat"), "phase" => L("Neravnoteža faza"), "storm" => L("Priprema za nevreme"),
        "alarm" => L("Alarm koji se ponavlja"), "day" => L("Plan dana"), "check" => L("Nepotpun nalog"), "merge" => L("Spajanje radova"), "risk" => L("Rizik od kvara"), "overload" => L("Očekivano preopterećenje"), "cause" => L("Uzrok prekida"), "load" => L("Neuobičajena potrošnja"), _ => kind,
    };

    public static string LevelText(ProposalLevel level) => level switch { ProposalLevel.Now => L("Odmah"), ProposalLevel.Today => L("Danas"), _ => L("Ove nedelje") };

    public static string ReasonText(string reason) => reason switch
    {
        "known" => L("već se radi"), "wrong" => L("podatak nije tačan"), "minor" => L("nije dovoljno važno"), "no_means" => L("nema ljudi ili materijala"), _ => L("drugo"),
    };

    public static string AcceptText(Proposal p) => p.Kind switch { "cause" => L("Upiši uzrok"), "check" => L("Dopuni nalog"), "twin" => L("Zatvori drugi nalog"), "normal" => L("Pripremi povratak"), "unseen" => L("Upiši prekid"), "stale" => L("Proveri ponovo"), "clock" => L("Ispravi vreme"), "merge" => p.Payload is WorkMerge { Join: true } ? L("Spoji naloge") : L("Pomeri u isti termin"), _ when p.Draft is null && p.Payload is null => L("Preuzimam"), _ => L("Otvori nalog") };

    /// <summary>Proposals that are not on the list but on the page they belong to: the plan of the day, a form read from a sentence, the story of an outage, a warning before a command, a switching plan, a search, a review of the last days, an order read from a sentence, what a job needs.</summary>
    public static readonly IReadOnlySet<string> Elsewhere = new HashSet<string> { "plan", "fill", "story", "look", "flisr", "search", "summary", "draft", "needs", "when", "site", "length", "reply", "near" };

    public static string AgainKey(ReturningCall r) => $"again:{r.Calls[^1].Id}";

    /// <summary>What a person did with such a proposal.</summary>
    /// <param name="kept">Taken as it was.</param>
    public static ProposalRow Kept(GridEngine engine, string user, string kind, string key, string title, string why, object facts, bool kept, int? order = null, string otherwise = "changed") => new()
    {
        Scope = engine.Scope, Kind = kind, Key = OutageDesk.Clip(key, 120), Level = ProposalLevel.Today, Title = OutageDesk.Clip(title, 200), Why = OutageDesk.Clip(why, 2000), Facts = JsonSerializer.Serialize(facts, ModelBook.Json),
        Decision = kept ? ProposalDecision.Accepted : ProposalDecision.Rejected, Reason = kept ? "" : otherwise, User = user, At = engine.Snapshot.Time, OrderId = order,
    };

    /// <summary>Where all of one kind are.</summary>
    public static string PageOf(string kind) => kind switch
    {
        "danger" or "medical" => "/prijave", "again" => "/prijave#vracaju-se", "promise" or "twin" => "/nalozi", "late" => "/nalozi#nece-stici", "normal" or "ban" => "/", "unseen" => "/prekidi#nezabelezeni", "sequel" => "/alarmi#sledi", "volts" => "/napon/kvalitet#prituzbe", "stale" => "/prikljucenja", "rest" => "/nalozi", "key" => "/prekidi/analiza#vazni", "clock" => "/prekidi", "grown" => "/brojila/kontrola#porast", "remote" => "/oprema/poslovi#daljinski", "omen" => "/rizik#kratki", "follow" or "check" => "/nalozi", "cable" => "/kvar/zapisi", "repeated" => "/oprema/poslovi", "job" => "/oprema/poslovi", "stock" => "/magacin", "meter" => "/brojila/kontrola", "place" => "/brojila/kontrola#mesto", "pattern" => "/oprema/poslovi#zajednicko",
        "alarm" => "/alarmi", "merge" => "/radovi", "day" => "/nalozi/plan", "phase" => "/brojila/faze", "storm" => "/nevreme", "risk" => "/rizik", "overload" => "/opterecenje", "cause" => "/prekidi", _ => "/prognoza",
    };
}

/// <summary>What was found last, so that ten open pages do not read everything ten times.</summary>
public sealed class ProposalCache
{
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2), AtLeast = TimeSpan.FromSeconds(20);
    private (GridEngine Engine, long Version, DateTime Read, IReadOnlyList<Proposal> All, IReadOnlyList<string> Unread, DateTime At)? _last;

    public SemaphoreSlim Gate { get; } = new(1, 1);
    /// <summary>Held while a decision is made, so that two people do not open the same order.</summary>
    public SemaphoreSlim Decide { get; } = new(1, 1);

    internal (IReadOnlyList<Proposal> All, IReadOnlyList<string> Unread, DateTime At)? Of(GridEngine engine, long version)
    {
        if (_last is not { } l || l.Engine != engine) return null;
        var age = DateTime.UtcNow - l.Read;
        return age < AtLeast || age < Fresh && l.Version == version ? (l.All, l.Unread, l.At) : null;
    }

    internal void Keep(GridEngine engine, long version, IReadOnlyList<Proposal> all, IReadOnlyList<string> unread) => _last = (engine, version, DateTime.UtcNow, all, unread, engine.Snapshot.Time);
    public void Forget() => _last = null;
}

/// <summary>
/// Reads everything the system knows, puts what should be done first at the top and says why. It never does anything by itself: a person
/// accepts, puts off or rejects, and each of these decisions is kept as an example.
/// </summary>
public sealed class ProposalDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, WorkFeed feed, ModelBook book, ProposalCache cache, AssetReports assets,
    WorkOrders orders, OutageDesk outages, AssetDesk equipment, RiskDesk risks, MeterCheckDesk meters, MeterCheckCache meterCache, MisplacedMeterCache placeCache, PhaseBalanceDesk phases, PhaseBalanceCache phaseCache, UnseenLossCache unseen, Connections connections, ILogger<ProposalDesk> logger)
{
    private const int FollowDays = 90, CauseDays = 30, CheckDays = 14;
    private static CommandResult Denied => new(false, L("O predlozima odlučuje dispečer ili administrator."));

    public async Task<ProposalView?> ViewAsync(bool again = false)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        var (all, unread, at) = await ReadAsync(again);
        var hidden = await HiddenAsync();
        var open = all.Where(p => !hidden.Contains(p.Key)).ToList();
        var quiet = (await TrackAsync()).Kinds.Where(k => k.Quiet).ToDictionary(k => k.Kind);
        int Most(string kind) => quiet.ContainsKey(kind) ? 1 : Proposals.OfAKind;
        var shown = open.GroupBy(p => p.Kind).SelectMany(g => g.Take(Most(g.Key))).OrderBy(p => p.Level).ThenBy(p => p.Kind is not ("danger" or "medical")).ThenBy(p => quiet.ContainsKey(p.Kind)).ThenByDescending(p => p.Customers).ToList();
        return new(shown, [.. open.GroupBy(p => p.Kind).Where(g => g.Count() > Most(g.Key)).Select(g => (g.Key, g.Count() - Most(g.Key)))], unread, at) { Quiet = [.. quiet.Values.Where(k => open.Any(p => p.Kind == k.Kind))] };
    }

    private async Task<HashSet<string>> HiddenAsync()
    {
        var (scope, now) = (engine.Scope, engine.Snapshot.Time);
        var since = now.AddDays(-31);
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Proposals.AsNoTracking().Where(r => r.Scope == scope && r.At >= since).ToListAsync();
        return [.. rows.GroupBy(r => r.Key).Select(g => g.MaxBy(r => r.Id)!).Where(r => now - r.At < Proposals.HiddenFor(r)).Select(r => r.Key)];
    }

    private async Task<(IReadOnlyList<Proposal> All, IReadOnlyList<string> Unread, DateTime At)> ReadAsync(bool again)
    {
        if (!again && cache.Of(engine, feed.Version) is { } kept) return kept;
        await cache.Gate.WaitAsync();
        try
        {
            if (!again && cache.Of(engine, feed.Version) is { } meanwhile) return meanwhile;
            var version = feed.Version;
            List<Proposal> all = [];
            List<string> unread = [];
            var supply = Feeders(engine.Model);
            // One source that fails must not take the others with it.
            async Task Read(string kind, Func<Task<IEnumerable<Proposal>>> source)
            {
                try { all.AddRange(await source()); }
                catch (Exception ex) when (!DatabaseSetup.IsDatabaseFailure(ex))
                {
                    logger.LogError(ex, "The proposals of kind {Kind} could not be read", kind);
                    unread.Add(Proposals.KindText(kind));
                }
            }
            await Read("danger", CallsAsync);
            await Read("follow", FollowAsync);
            await Read("cable", () => CablesAsync(supply));
            await Read("repeated", RepeatedAsync);
            await Read("job", JobsAsync);
            await Read("risk", () => RiskAsync(supply));
            await Read("meter", MetersAsync);
            await Read("phase", PhasesAsync);
            await Read("pattern", PatternsAsync);
            await Read("place", PlacesAsync);
            await Read("again", AgainAsync);
            await Read("promise", PromisesAsync);
            await Read("omen", () => OmensAsync(supply));
            await Read("twin", TwinsAsync);
            await Read("late", LateAsync);
            await Read("normal", ForgottenAsync);
            await Read("remote", RemotesAsync);
            await Read("unseen", UnseenAsync);
            await Read("ban", BansAsync);
            await Read("sequel", SequelsAsync);
            await Read("volts", VoltsAsync);
            await Read("stale", OutdatedAsync);
            await Read("rest", RestAsync);
            await Read("key", KeysAsync);
            await Read("clock", ClocksAsync);
            await Read("grown", GrownAsync);
            // The same order, once with the day that was promised.
            var promised = all.Where(p => p.Kind == "promise").Select(p => p.Key.Split('.')[0]).ToHashSet();
            all.RemoveAll(p => p.Kind == "follow" && promised.Contains("promise:o" + p.Key["follow:".Length..]));
            await Read("overload", OverloadAsync);
            await Read("cause", CausesAsync);
            await Read("load", () => LoadAsync(supply));
            await Read("alarm", AlarmsAsync);
            await Read("day", DayAsync);
            await Read("check", async () => await ChecksAsync());
            await Read("merge", MergesAsync);
            cache.Keep(engine, version, all, unread);
            return (all, unread, engine.Snapshot.Time);
        }
        finally { cache.Gate.Release(); }
    }

    /// <summary>By feeder in the normal state: customers.</summary>
    private static Dictionary<string, int> Feeders(GridModel model)
    {
        var normal = Topology.Trace(model, model.NormalState());
        return model.Buses.Where(b => normal.NodeFeeder[b.Index] >= 0).GroupBy(b => normal.NodeFeeder[b.Index]).ToDictionary(g => model.Feeders[g.Key].Id, g => g.Sum(b => b.Customers));
    }

    private string HeadOf(string feeder) => engine.Model.Feeders.FirstOrDefault(f => f.Id == feeder) is { } f ? engine.Model.Switches[f.HeadSwitch].Id : "";
    private static string Quote(string text) => "„" + OutageDesk.Clip(text, 300) + "“";
    private static string Affected(int customers) => L($"Zavisi {customers:N0} potrošača.");

    // ---- how the work itself goes ----------------------------------------------------------------------

    /// <summary>Alarms that nobody reads any more, because they come every day.</summary>
    private async Task<IEnumerable<Proposal>> AlarmsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var result = await AlarmHabitReader.FindAsync(db, engine, host.World.Mode);
        return result.Habits.Take(Proposals.OfAKind).Select(h =>
        {
            var place = AlarmHabitReader.ElementOf(engine.Model, h.Text);
            List<string> why = [L($"„{h.Text}“ se za {AlarmHabits.Days} dana pojavio {h.Count} puta.")];
            if (h.Usual is { } usual) why.Add(L($"Obično traje {Math.Max(1, usual.TotalMinutes):0} min."));
            why.Add(AlarmHabitReader.Advice(h));
            return new Proposal("alarm", OutageDesk.Clip($"alarm:{h.Pattern}", 120), ProposalLevel.Week, L($"Reši alarm koji se ponavlja: {place?.Name ?? OutageDesk.Clip(h.Pattern, 80)}"), why,
                L("Kad isti alarm stiže svaki dan, niko ne primeti onaj koji je važan."), "/alarmi", 0)
            {
                Facts = new Dictionary<string, object> { ["count"] = h.Count, ["minutes"] = h.Usual?.TotalMinutes ?? -1, ["share"] = Math.Round((double)h.Count / Math.Max(1, result.Total), 3) },
                Draft = place is null ? null : new() { Kind = OrderKind.Inspection, Element = place.Id, Title = L($"Provera alarma: {place.Name}"), Description = string.Join(" ", why) },
            };
        });
    }

    /// <summary>Several orders without a crew: worth one plan instead of one by one.</summary>
    private async Task<IEnumerable<Proposal>> DayAsync()
    {
        const int least = 3;
        var until = engine.Snapshot.Time.AddHours(8);
        var waiting = (await orders.ListAsync(active: true)).Where(o => o.Status == OrderStatus.Open && !(o.PlannedFrom >= until)).ToList();
        if (waiting.Count < least || !(await orders.CrewsAsync()).Any(c => c.Active)) return [];
        var urgent = waiting.Count(o => o.Priority >= OrderPriority.High);
        return [new("day", $"day:{engine.Snapshot.Time:yyyy-MM-dd}", ProposalLevel.Today, L($"Podeli naloge ekipama, čeka ih {waiting.Count}"),
            [L($"Bez ekipe: {string.Join(", ", waiting.Take(8).Select(o => o.Id))}{(waiting.Count > 8 ? "…" : "")}."), L($"Od toga visoke hitnosti ili hitno: {urgent}.")],
            L("Sistem predlaže ko, kojim redom i kada, a ti pomeriš šta treba i prihvatiš."), "/nalozi/plan", 0) { Facts = new Dictionary<string, object> { ["waiting"] = waiting.Count, ["urgent"] = urgent } }];
    }

    /// <summary>A series, a type or an age of equipment that fails more often than the rest.</summary>
    private async Task<IEnumerable<Proposal>> PatternsAsync() => (await CommonFaults.FindAsync(assets, engine)).Where(p => p.Waiting.Count > 0).Select(p =>
    {
        var customers = p.Waiting.Sum(i => i.Customers);
        return new Proposal("pattern", OutageDesk.Clip($"pattern:{p.Key}", 120), ProposalLevel.Week, L($"Pregledaj grupu koja otkazuje: {CommonFaults.Name(p)}"), [.. CommonFaults.Why(p), L($"Još nisu otkazali ({p.Waiting.Count}):") + " " + string.Join(", ", p.Waiting.Take(8).Select(i => i.Code)) + (p.Waiting.Count > 8 ? "…" : "")],
            L("Sledeći kvar je verovatno u istoj grupi, a pregled košta manje od prekida."), "/oprema/poslovi#zajednicko", customers)
        {
            Draft = CommonFaults.Draft(p), Facts = new Dictionary<string, object> { ["kind"] = p.Kind.ToString(), ["items"] = p.Items, ["failed"] = p.Failed, ["others"] = p.Others, ["others_failed"] = p.OthersFailed, ["times"] = Math.Round(p.Times ?? -1, 1) },
        };
    }).ToList();

    /// <summary>Meters that lose supply together with another station than the one on the list.</summary>
    private async Task<IEnumerable<Proposal>> PlacesAsync() => (await placeCache.OfAsync(factory, engine)).Groups.Select(g => new Proposal("place", g.Key, ProposalLevel.Week,
        L($"Proveri mesto brojila: {g.Meters.Count}, u spisku {g.Station}, verovatno {g.PlaceText}"), MisplacedMeters.Why(g),
        L("Dok je spisak pogrešan, poruke o prekidu idu pogrešnim ljudima, a gubici po stanicama se računaju pogrešno."), "/brojila/kontrola#mesto", g.Meters.Count)
    {
        Draft = MisplacedMeters.Draft(g), Facts = new Dictionary<string, object> { ["meters"] = g.Meters.Count, ["agree"] = g.Meters[0].Agree, ["silent"] = g.Meters[0].Silent, ["strange"] = g.Meters[0].Strange, ["places"] = g.Places.Count },
    }).ToList();

    /// <summary>Reports that were closed and came back.</summary>
    private async Task<IEnumerable<Proposal>> AgainAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await CallReturns.FindAsync(db, engine.Scope, engine.Snapshot.Time)).Where(r => GridElement.Find(engine.Model, r.Station) is not null).Select(r =>
            new Proposal("again", Proposals.AgainKey(r), r.Calls[^1].Closed is null ? ProposalLevel.Today : ProposalLevel.Week, CallReturns.Title(r), CallReturns.Why(r),
                L("Svaki dolazak bez pravog uzroka je još jedna vožnja, a potrošač čeka."), "/prijave#vracaju-se", 1)
            {
                Draft = CallReturns.Draft(r), Facts = new Dictionary<string, object> { ["calls"] = r.Calls.Count, ["returns"] = r.Returns, ["what"] = r.Kind, ["solved"] = r.Solved.Count },
            })];
    }

    /// <summary>For the page of calls, without those somebody has already decided about.</summary>
    public async Task<IReadOnlyList<Proposal>> ReturningAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        var hidden = await HiddenAsync();
        return [.. (await AgainAsync()).Where(p => !hidden.Contains(p.Key))];
    }

    /// <summary>For the page where such things belong, without those somebody has already decided about.</summary>
    public async Task<IReadOnlyList<Proposal>> OfKindAsync(string kind)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        var hidden = await HiddenAsync();
        return [.. (await ReadAsync(false)).All.Where(p => p.Kind == kind && !hidden.Contains(p.Key))];
    }

    /// <summary>Short interruptions that have become frequent on a feeder.</summary>
    private async Task<IEnumerable<Proposal>> OmensAsync(Dictionary<string, int> supply)
    {
        var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await FaultSigns.FindAsync(db, engine)).Where(o => !busy.ContainsKey(HeadOf(o.Feeder))).Select(o =>
        {
            var (why, customers) = (FaultSigns.Why(o), supply.GetValueOrDefault(o.Feeder));
            return new Proposal("omen", $"omen:{o.Feeder}:{o.Days.Count}", ProposalLevel.Today, L($"Obiđi izvod {o.Feeder}, kratki prekidi su sve češći"), why, Affected(customers), "/rizik#kratki", customers)
            {
                Facts = new Dictionary<string, object> { ["days"] = o.Days.Count, ["usual"] = Math.Round(o.Usual, 2), ["before"] = o.Before, ["followed"] = o.Followed },
                Draft = new()
                {
                    Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = HeadOf(o.Feeder), Title = L($"Obilazak izvoda {o.Feeder} zbog kratkih prekida"),
                    Description = why[0] + " " + L("Proveri grane uz vod, izolatore, spojnice i kablovske završetke."),
                },
            };
        })];
    }

    /// <summary>Two open orders for the same work.</summary>
    private async Task<IEnumerable<Proposal>> TwinsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await WorkOrders.TwinsAsync(db, engine.Scope)).Select(t => new Proposal("twin", $"twin:{t.Keep.Id}:{t.Drop.Id}", ProposalLevel.Week, L($"Nalozi {t.Keep.Id} i {t.Drop.Id} su možda isti posao, {t.Keep.Element}"),
            [L($"Nalog {t.Keep.Id}, ostaje: {t.Keep.Title}"), L($"Nalog {t.Drop.Id}, zatvara se: {t.Drop.Title}"), L($"Isto mesto, ista vrsta i iste reči: {string.Join(", ", t.Common)}.")],
            L("Bez ovoga bi dve ekipe išle na isti posao. Prijave i opis prelaze u nalog koji ostaje."), $"/nalozi/{t.Drop.Id}", 0)
        {
            Payload = t, Facts = new Dictionary<string, object> { ["common"] = t.Common.Count, ["days_apart"] = Math.Abs((int)(t.Keep.CreatedAt - t.Drop.CreatedAt).TotalDays) },
        })];
    }

    /// <summary>The network is not in its normal state, and the reason for that is over.</summary>
    private async Task<IEnumerable<Proposal>> ForgottenAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await ForgottenState.FindAsync(db, engine, host.World.Mode) is not { Count: > 0 } moved) return [];
        var (now, since) = (engine.Snapshot.Time, moved.Min(m => m.Since)!.Value);
        return [new("normal", OutageDesk.Clip($"normal:{string.Join(",", moved.Select(m => m.Switch.Id).Order(StringComparer.Ordinal))}", 120), ProposalLevel.Today, L($"Vrati mrežu u osnovno stanje, van njega je od {ShowDay(since)}"), ForgottenState.Why(moved, now),
            L("Plan se samo priprema, a ti ga pregledaš i odobriš na šemi. Dok je mreža ovakva, sledeći kvar može da pogodi više ljudi, a rezervni pravac je možda već zauzet."), "/", 0)
        {
            Facts = new Dictionary<string, object> { ["switches"] = moved.Count, ["hours"] = (int)(now - since).TotalHours },
        }];
    }

    /// <summary>What the meters saw and nobody wrote down.</summary>
    private async Task<IEnumerable<Proposal>> UnseenAsync() => (await unseen.OfAsync(factory, engine)).Select(u => new Proposal("unseen", UnseenLosses.Key(u), ProposalLevel.Today,
        L($"Upiši prekid koji su videla samo brojila: {UnseenLosses.Place(u)}"), UnseenLosses.Why(u),
        L("Bez toga su pokazatelji pouzdanosti bolji nego što jesu, a potrošaču koji se žali kaže se da prekida nije bilo."), "/prekidi#nezabelezeni", u.Meters)
    {
        Payload = u, Facts = new Dictionary<string, object> { ["meters"] = u.Meters, ["known"] = u.Known, ["minutes"] = (int)(u.To - u.From).TotalMinutes, ["part"] = u.LowFeeder != "" },
    }).ToList();

    private async Task<CommandResult> RecordUnseenAsync(UnseenOutage u)
    {
        var result = await outages.RecordPastAsync(u);
        if (result.Ok) unseen.Forget();
        return result;
    }

    /// <summary>Alarms that last now and were often followed by an outage before.</summary>
    private async Task<IEnumerable<Proposal>> SequelsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await AlarmWarnings.FindAsync(db, engine, host.World.Mode, engine.Snapshot.Alarms)).Where(w => w.Before.Warns).Select(w => new Proposal("sequel", OutageDesk.Clip($"sequel:{w.Alarm.RaisedAt:yyyyMMddHHmm}:{w.Pattern}", 120), ProposalLevel.Now,
            OutageDesk.Clip(L($"Ne čekaj sa ovim alarmom: {w.Alarm.Text}"), 200), AlarmWarnings.Why(w), AlarmWarnings.Text(w), $"/?izbor={Uri.EscapeDataString(w.Element)}", 0)
        {
            Facts = new Dictionary<string, object> { ["cases"] = w.Before.Cases, ["followed"] = w.Before.Followed, ["expected"] = Math.Round(w.Before.Expected, 2) },
        })];
    }

    /// <summary>Several customers of one station complain about the voltage.</summary>
    private async Task<IEnumerable<Proposal>> VoltsAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await VoltageTroubles.FindAsync(db, engine)).Select(t => new Proposal("volts", $"volts:{t.Complaint.Station}:{t.Complaint.Calls[^1].Id}", ProposalLevel.Today, VoltageTroubles.Title(t), VoltageTroubles.Why(t),
            VoltageTroubles.Advice(t), "/napon/kvalitet#prituzbe", engine.Model.Buses.First(b => b.Id == t.Complaint.Station).Customers)
        {
            Draft = VoltageTroubles.Draft(t), Facts = new Dictionary<string, object> { ["customers"] = t.Complaint.Customers, ["samples"] = t.Samples, ["below"] = t.Below, ["above"] = t.Above },
        })];
    }

    /// <summary>Connections that were checked before another one took a part of the free capacity.</summary>
    private async Task<IEnumerable<Proposal>> OutdatedAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await PromisedPower.OutdatedAsync(db, engine)).Select(x => new Proposal("stale", $"stale:{x.Request.Id}:{x.Since.Max(r => r.Id)}", ProposalLevel.Week, L($"Ponovo proveri mrežu za zahtev za priključenje {x.Request.Id}"),
            [L($"{x.Request.Applicant}, {x.Request.Kw:N0} kW kod {x.Request.Station}, provereno {ShowDay(x.Request.CheckedAt!.Value.ToLocalTime())}."), L($"Posle te provere odobreni su zahtevi iza istog transformatora: {PromisedPower.List(x.Since)}.")],
            L("Bez nove provere isti slobodan kapacitet može da se obeća dva puta."), $"/prikljucenja/{x.Request.Id}", 0)
        {
            Payload = x.Request.Id, Facts = new Dictionary<string, object> { ["approved"] = x.Since.Count, ["kw"] = Math.Round(x.Since.Sum(PromisedPower.Kw)) },
        })];
    }

    /// <summary>Crews at work for longer than a day of work may last.</summary>
    private async Task<IEnumerable<Proposal>> RestAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await CrewRest.FindAsync(db, engine.Scope, engine.Snapshot.Time)).Where(c => c.Order is not null && c.Hours >= CrewHours.Most).Select(c => new Proposal("rest", $"rest:{c.Crew.Id}:{c.Order}", ProposalLevel.Now,
            L($"Smeni ekipu {c.Crew.Name}, na poslu je {c.Hours:0} h"), [L($"U poslednja 24 sata bila je na putu i na poslu {c.Hours:0.0} sati."), L($"Sada radi na nalogu {c.Order}: {c.Title}.")],
            L("Umorni ljudi greše, a uz napon greška košta života."), $"/nalozi/{c.Order}", 0)
        {
            Facts = new Dictionary<string, object> { ["hours"] = Math.Round(c.Hours, 1) },
        })];
    }

    /// <summary>Important customers that lose the supply more often than the others.</summary>
    private async Task<IEnumerable<Proposal>> KeysAsync()
    {
        var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
        var model = engine.Model;
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await KeyTroubles.FindAsync(db, engine.Scope, engine.Snapshot.Time, model.Buses.Count(b => !b.IsSource))).Where(k => k.Section == "" || !busy.ContainsKey(k.Section)).Select(k => new Proposal("key", $"key:{k.Station}:{k.Outages[^1]}", ProposalLevel.Week,
            OutageDesk.Clip(L($"Važan potrošač prečesto ostaje bez struje: {KeyTroubles.Name(k)}"), 200), KeyTroubles.Why(k), KeyTroubles.Advice(k), "/prekidi/analiza#vazni", model.Buses.FirstOrDefault(b => b.Id == k.Station)?.Customers ?? 0)
        {
            Draft = GridElement.Find(model, k.Section) is null ? null : KeyTroubles.Draft(k), Facts = new Dictionary<string, object> { ["outages"] = k.Outages.Count, ["usual"] = Math.Round(k.Usual, 2), ["same_section"] = k.FromSection },
        })];
    }

    /// <summary>Outages whose times the meters know better than the person who wrote them down.</summary>
    private async Task<IEnumerable<Proposal>> ClocksAsync() => (await unseen.ClocksAsync(factory, engine)).Select(c => new Proposal("clock", UnseenLosses.Key(c), ProposalLevel.Week,
        L($"Ispravi vreme prekida {c.Outage} prema brojilima"), UnseenLosses.Why(c), L("Od tačnog vremena zavise pokazatelji pouzdanosti i odgovor potrošaču koji se žali."), $"/prekidi/{c.Outage}", 0)
    {
        Payload = c, Facts = new Dictionary<string, object> { ["meters"] = c.Meters, ["start"] = (int)(c.RealFrom - c.From).TotalMinutes, ["end"] = (int)(c.RealTo - c.To).TotalMinutes },
    }).ToList();

    private async Task<CommandResult> CorrectAsync(ClockFix fix)
    {
        var result = await outages.CorrectTimesAsync(fix);
        if (result.Ok) unseen.Forget();
        return result;
    }

    /// <summary>Use that went up at once, by station.</summary>
    private async Task<IEnumerable<Proposal>> GrownAsync()
    {
        if (!meterCache.Fresh(engine) || await meters.ViewAsync() is not { Grown.Count: > 0 } view) return [];
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddYears(-1));
        await using var db = await factory.CreateDbContextAsync();
        var requests = (await db.ConnectionRequests.AsNoTracking().Where(r => r.Scope == scope && r.ReceivedAt >= since && r.Kind != ConnectionKind.Plant && r.Status != ConnectionStatus.Rejected).Select(r => r.Station).ToListAsync()).ToLookup(s => s, StringComparer.OrdinalIgnoreCase);
        return [.. view.Grown.GroupBy(g => g.Station.Id).Select(g => g.ToList()).OrderByDescending(g => g.Sum(m => m.More)).Select(g => (Points: g, Asked: requests[g[0].Station.Id].Count())).Select(x => new Proposal("grown", $"grown:{x.Points[0].Station.Id}", ProposalLevel.Week,
            MeterGrowths.Title(x.Points), MeterGrowths.Why(x.Points, x.Asked), MeterGrowths.Advice, "/brojila/kontrola#porast", 0)
        {
            Draft = MeterGrowths.Draft(x.Points, x.Asked), Facts = new Dictionary<string, object> { ["points"] = x.Points.Count, ["more"] = Math.Round(x.Points.Sum(m => m.More), 1), ["requests"] = x.Asked },
        })];
    }

    /// <summary>Bans whose reason is over.</summary>
    private async Task<IEnumerable<Proposal>> BansAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var now = engine.Snapshot.Time;
        return [.. (await OldBans.FindAsync(db, engine, host.World.Mode)).Select(b => new Proposal("ban", OutageDesk.Clip($"ban:{b.Switch}:{b.Since:yyyyMMddHHmm}", 120), ProposalLevel.Today,
            L($"Proveri da li zabrana na {b.Switch} još treba"), OldBans.Why(b),
            L("Dok zabrana stoji, aparat ne može da pomogne kada treba vratiti napon. Skini je na šemi tek kada proveriš da na mestu nema ljudi ni uzemljenja."), $"/?izbor={Uri.EscapeDataString(b.Switch)}", 0)
        {
            Facts = new Dictionary<string, object> { ["days"] = b.Since is { } since ? (int)(now - since).TotalDays : -1, ["order_closed"] = b.Closed is not null },
        })];
    }

    /// <summary>Remote switches that may not obey.</summary>
    private async Task<IEnumerable<Proposal>> RemotesAsync()
    {
        var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
        await using var db = await factory.CreateDbContextAsync();
        var found = (await RemoteTrust.FindAsync(db, engine, host.World.Mode)).Where(d => !busy.ContainsKey(d.Switch)).ToList();
        var unused = found.Where(d => !d.Fails).ToList();
        List<Proposal> all = [.. found.Where(d => d.Fails).Select(d => new Proposal("remote", $"remote:{d.Switch}:{d.Failed}", ProposalLevel.Week,
            L($"Proveri daljinsko upravljanje {d.Switch}, često ne izvrši komandu"), RemoteTrust.Why(d),
            L("Kada dođe kvar, na ovaj aparat se računa. Bez njega ekipa mora da ode na teren."), "/oprema/poslovi#daljinski", 0)
        {
            Draft = RemoteTrust.Draft(d), Facts = new Dictionary<string, object> { ["tries"] = d.Tries, ["failed"] = d.Failed, ["usual"] = Math.Round(d.Usual, 3) },
        })];
        if (unused.Count > 0) all.Add(new("remote", "remote:unused", ProposalLevel.Week, L($"Probaj daljinsko upravljanje, godinu dana bez komande je aparata: {unused.Count}"), RemoteTrust.Why(unused, engine.Model),
            L("Bolje je da se kvar pogona vidi na probi nego usred prekida. Probaj ih kada mreža to dozvoljava."), "/oprema/poslovi#daljinski", 0) { Facts = new Dictionary<string, object> { ["unused"] = unused.Count } });
        return all;
    }

    public async Task<BacklogView?> BacklogAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await WorkBacklog.FindAsync(db, engine);
    }

    /// <summary>Orders that are not late yet, but will be.</summary>
    private async Task<IEnumerable<Proposal>> LateAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await WorkBacklog.FindAsync(db, engine) is not { Late.Count: > 0 } v) return [];
        var monday = engine.Snapshot.Time.Date.AddDays(-(((int)engine.Snapshot.Time.DayOfWeek + 6) % 7));
        return [new("late", $"late:{monday:yyyyMMdd}", ProposalLevel.Week, L($"Ovim tempom na vreme neće stići naloga: {v.Late.Count}"),
            [.. WorkBacklog.Why(v), L($"Prvi među njima: {string.Join(", ", v.Late.Take(5).Select(l => L($"nalog {l.Order.Id} (rok {ShowDay(l.Order.PlannedTo!.Value)})")))}.")],
            L("Sada još može da se pomeri rok, doda ekipa ili odustane od manje važnog posla."), "/nalozi#nece-stici", 0)
        {
            Facts = new Dictionary<string, object> { ["late"] = v.Late.Count, ["waiting"] = v.Waiting, ["weeks"] = Math.Round(v.Figures.Weeks, 1), ["growth"] = Math.Round(v.Figures.Growth, 1) },
        }];
    }

    /// <summary>What was written that will be done on a day, and nothing was opened for it.</summary>
    private async Task<IEnumerable<Proposal>> PromisesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var today = DateOnly.FromDateTime(engine.Snapshot.Time);
        return [.. (await PromiseBook.OpenAsync(db, engine)).Select(p =>
        {
            var place = GridElement.Find(engine.Model, p.Place);
            var days = today.DayNumber - p.Due.DayNumber;
            var when = days > 0 ? L("Rok je prošao, a nalog nije otvoren.") : days == 0 ? L("Rok je danas, a nalog nije otvoren.") : L("Rok je sutra, a nalog nije otvoren.");
            return new Proposal("promise", p.Key, ProposalLevel.Today, place is null ? L($"Obećano za {ShowDay(p.Due.ToDateTime(default))}: {OutageDesk.Clip(p.Sentence, 120)}") : L($"Obećano za {ShowDay(p.Due.ToDateTime(default))}: {place.Name}"),
                [L($"Piše ({p.Source}, {ShowDay(p.Written)}): {Quote(p.Sentence)}"), when], L("Ako je već urađeno, odbij predlog i neće se vraćati."), p.Link, 0)
            {
                Draft = new() { Kind = OrderKind.Maintenance, Element = place?.Id ?? "", Title = OutageDesk.Clip(place is null ? p.Sentence : L($"Dovrši kako je obećano: {place.Name}"), 200), Description = L($"Iz beleške ({p.Source}, {ShowDay(p.Written)}): {p.Sentence}") },
                Facts = new Dictionary<string, object> { ["source"] = p.Key.Split(':')[1][..1], ["days"] = days, ["place"] = place is not null },
            };
        })];
    }

    /// <summary>For the page about meters.</summary>
    public async Task<MisplacedView?> MisplacedAsync() => await guard.RequireAsync(Roles.Operators) is null ? null : await placeCache.OfAsync(factory, engine);

    /// <summary>Two planned works that would cut off the same customers twice.</summary>
    private async Task<IEnumerable<Proposal>> MergesAsync() => (await orders.MergesAsync()).Select(m =>
    {
        var (from, moved, target) = (m.Target.Order.PlannedFrom!.Value, m.Moved.Order, m.Target.Order);
        List<string> why =
        [
            L($"Nalog {target.Id}, {target.Element}: {Labels.Time(target.PlannedFrom)}, {target.Title}"), L($"Nalog {moved.Id}, {moved.Element}: {Labels.Time(moved.PlannedFrom)}, {moved.Title}"),
            L($"Odvojeno bi bez napona ostajalo {m.Apart:N0} potrošača, a zajedno {m.Together:N0}."),
        ];
        why.Add(m.Join ? L($"Mesto rada je isto, pa posao iz naloga {moved.Id} postaje deo naloga {target.Id}, koji tada traje do {ShowShortTime(m.Until)}.") : L($"Nalog {moved.Id} se pomera na {ShowShortTime(from)}."));
        if (m.SameCrew) why.Add(L("Oba naloga ima ista ekipa, pa za jedan treba druga."));
        return new Proposal("merge", $"merge:{moved.Id}:{target.Id}:{from:yyyyMMddHHmm}", ProposalLevel.Week, L($"Uradi naloge {target.Id} i {moved.Id} u istom isključenju"), why,
            L("Isti ljudi ostaju bez struje jednom umesto dva puta."), $"/radovi/{moved.Id}", m.Apart - m.Together)
        {
            Payload = m, Facts = new Dictionary<string, object> { ["apart"] = m.Apart, ["together"] = m.Together, ["days"] = Math.Round((from - moved.PlannedFrom!.Value).TotalDays, 1), ["same_crew"] = m.SameCrew, ["join"] = m.Join },
        };
    }).ToList();

    /// <summary>For the page of one planned work.</summary>
    public async Task<IReadOnlyList<Proposal>> MergesOfAsync(int order)
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return [];
        var hidden = await HiddenAsync();
        return [.. (await ReadAsync(false)).All.Where(p => p.Payload is WorkMerge m && (m.Moved.Order.Id == order || m.Target.Order.Id == order) && !hidden.Contains(p.Key))];
    }

    /// <summary>Finished orders whose text says more than their form.</summary>
    /// <param name="id">Only this one, however old it is.</param>
    private async Task<IReadOnlyList<Proposal>> ChecksAsync(int? id = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        return [.. (await WorkOrders.GapsAsync(db, engine.Scope, engine.Snapshot.Time.AddDays(-CheckDays), id)).Select(x => new Proposal("check", $"check:{x.Order.Id}", ProposalLevel.Week,
            L($"Dopuni nalog {x.Order.Id}: {OutageDesk.Clip(x.Order.Title, 100)}"), [L($"Ekipa je napisala: {Quote(x.Order.Result)}"), .. x.Found.Select(OrderCheck.Text)],
            L("Bez toga magacin, nabavka i troškovi računaju sa pogrešnim brojevima."), $"/nalozi/{x.Order.Id}", 0)
        {
            Payload = x.Order.Id, Facts = new Dictionary<string, object> { ["gaps"] = x.Found.Select(f => new { gap = f.Gap.ToString(), f.Name, f.Said, f.Entered }).ToList() },
        })];
    }

    /// <summary>For the page of one order. Null when its text and its form agree, or when somebody has already decided about it.</summary>
    public async Task<Proposal?> CheckOfAsync(int order) =>
        await guard.RequireAsync(Roles.Operators) is null || (await HiddenAsync()).Contains($"check:{order}") ? null : (await ChecksAsync(order)).FirstOrDefault();

    // ---- what people have told us ------------------------------------------------------------------------

    private async Task<IEnumerable<Proposal>> CallsAsync()
    {
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var calls = await db.Calls.AsNoTracking().Where(c => c.Scope == scope && c.ClosedAt == null && c.OrderId == null).OrderBy(c => c.ReceivedAt).Take(500).ToListAsync();
        var shown = book.Shown(LanguageTasks.Name);
        var read = shown ? await book.OfAsync(scope, "call", [.. calls.Select(c => c.Id.ToString())]) : new Dictionary<string, ModelAnswerRow>();
        List<Proposal> found = [];
        foreach (var c in calls)
        {
            // Danger does not wait until the call is read in the background: the lists of words read it at once.
            var said = ModelBook.Call(read.GetValueOrDefault(c.Id.ToString())) ?? (shown && c.Note != "" ? LanguageRules.Call(c.Note) : null);
            var danger = c.Kind == CallKind.Danger || said is { Danger: true };
            if (!danger && said is not { Medical: true }) continue;
            var place = GridElement.Find(engine.Model, c.Station);
            var name = place?.Name ?? c.Station;
            List<string> why = [L($"Prijava {c.Id} od {ShowShortTime(c.ReceivedAt)}: {Quote(c.Note)}")];
            if (said is { Signs.Count: > 0 }) why.Add(L($"U tekstu su znaci: {string.Join(", ", said.Signs.Select(LanguageTasks.SignText))}."));
            if (danger && c.Kind != CallKind.Danger) why.Add(L("Prijava je upisana kao obična, a tekst govori o opasnosti."));
            why.Add(L("Nalog još nije otvoren."));
            var facts = new Dictionary<string, object> { ["signs"] = said?.Signs ?? [], ["entered"] = c.Kind.ToString(), ["outage"] = c.OutageId is not null };
            found.Add(danger
                ? new("danger", $"danger:{c.Id}", ProposalLevel.Now, L($"Pošalji ekipu, prijavljena je opasnost kod {name}"), why, L("Ljudi mogu da stradaju. Ovo ide pre svega ostalog."), "/prijave", 0)
                {
                    Facts = facts,
                    Draft = new() { Kind = OrderKind.Repair, Priority = OrderPriority.Urgent, CallId = c.Id, Element = place?.Id ?? "", Title = L($"Opasnost: {name}"), Description = L($"Prijava {c.Id}, {c.Address}: {c.Note}") },
                }
                : new("medical", $"medical:{c.Id}", ProposalLevel.Now, L($"Pozovi potrošača kod {name}, neko zavisi od medicinskog uređaja"), why, L("Bez struje uređaj radi samo dok traje baterija."), "/prijave", 0) { Facts = facts });
        }
        return found;
    }

    /// <summary>Repairs that crews have described as temporary or not finished, and nobody has opened anything after them.</summary>
    private async Task<IEnumerable<Proposal>> FollowAsync()
    {
        if (!book.Shown(LanguageTasks.Name)) return [];
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddDays(-FollowDays));
        await using var db = await factory.CreateDbContextAsync();
        var done = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Status == OrderStatus.Done && o.Kind == OrderKind.Repair && o.Result != "" && o.Element != "" && o.FinishedAt >= since)
            .OrderByDescending(o => o.FinishedAt).Take(500).Select(o => new { o.Id, o.Element, o.Result, o.FinishedAt, o.OutageId, o.NeedsIsolation }).ToListAsync();
        var read = await book.OfAsync(scope, "note", [.. done.Select(o => o.Id.ToString())]);
        var places = done.Select(o => o.Element).Distinct().ToList();
        var later = (await db.Orders.AsNoTracking().Where(o => o.Scope == scope && places.Contains(o.Element) && o.Status != OrderStatus.Cancelled).Select(o => new { o.Id, o.Element }).ToListAsync())
            .GroupBy(o => o.Element).ToDictionary(g => g.Key, g => g.Max(o => o.Id));
        List<Proposal> found = [];
        foreach (var o in done.Where(o => later[o.Element] == o.Id))
        {
            if (ModelBook.Note(read.GetValueOrDefault(o.Id.ToString())) is not { } note || note is { State: "fixed", Follow: false }) continue;
            var place = GridElement.Find(engine.Model, o.Element);
            if (place is null) continue;
            var days = (engine.Snapshot.Time - o.FinishedAt!.Value).Days;
            found.Add(new("follow", $"follow:{o.Id}", note.State == "open" ? ProposalLevel.Today : ProposalLevel.Week, L($"Završi popravku trajno: {place.Name}"),
                [L($"Ekipa je u nalogu {o.Id} napisala: {Quote(o.Result)}"), L($"Stanje po belešci: {LanguageTasks.StateText(note.State)}."), days == 0 ? L("Popravljeno je danas, a novi nalog nije otvoren.") : L($"Prošlo je {days} dana, a novi nalog nije otvoren.")],
                L("Privremena popravka popusti kad je najgore, u nevremenu ili pod opterećenjem."), $"/nalozi/{o.Id}", 0)
            {
                Facts = new Dictionary<string, object> { ["state"] = note.State, ["part"] = note.Part, ["cause"] = note.Cause, ["days"] = days },
                Draft = new()
                {
                    Kind = OrderKind.Maintenance, Priority = note.State == "open" ? OrderPriority.High : OrderPriority.Normal, Element = place.Id, NeedsIsolation = o.NeedsIsolation,
                    Title = L($"Trajna popravka: {place.Name}"), Description = L($"Posle naloga {o.Id}. Ekipa je tada napisala: {o.Result}"),
                },
            });
        }
        return found;
    }

    /// <summary>Finished outages without a cause, although the note of the crew names it.</summary>
    private async Task<IEnumerable<Proposal>> CausesAsync()
    {
        if (!book.Shown(LanguageTasks.Name)) return [];
        var (scope, since) = (engine.Scope, engine.Snapshot.Time.AddDays(-CauseDays));
        await using var db = await factory.CreateDbContextAsync();
        var rows = await (from o in db.Orders.AsNoTracking()
                          join u in db.Outages.AsNoTracking() on o.OutageId equals u.Id
                          where o.Scope == scope && o.Status == OrderStatus.Done && o.Kind == OrderKind.Repair && o.Result != "" && u.Cause == OutageCause.Unknown && u.StartedAt >= since && u.PlannedOrderId == null
                          orderby o.Id descending
                          select new { Order = o.Id, o.Result, Outage = u.Id, u.Feeder, u.StartedAt }).Take(300).ToListAsync();
        var read = await book.OfAsync(scope, "note", [.. rows.Select(r => r.Order.ToString())]);
        return rows.DistinctBy(r => r.Outage).Select(r => (Row: r, Note: ModelBook.Note(read.GetValueOrDefault(r.Order.ToString()))))
            .Where(x => x.Note is not null && ModelDesk.CauseOf(x.Note) != OutageCause.Unknown).Select(x =>
            {
                var (cause, r) = (ModelDesk.CauseOf(x.Note!), x.Row);
                return new Proposal("cause", $"cause:{r.Outage}", ProposalLevel.Week, L($"Upiši uzrok prekida {r.Outage}: {cause.Text().ToLowerInvariant()}"),
                    [L($"Prekid {r.Outage} od {ShowShortTime(r.StartedAt)} nema upisan uzrok."), L($"Ekipa je u nalogu {r.Order} napisala: {Quote(r.Result)}")],
                    L("Bez uzroka prekid ne ulazi u izveštaje po uzrocima ni u rizik od kvara."), $"/prekidi/{r.Outage}", 0)
                {
                    Payload = (r.Outage, cause), Facts = new Dictionary<string, object> { ["cause"] = cause.ToString(), ["part"] = x.Note!.Part },
                };
            }).ToList();
    }

    // ---- what the equipment says -------------------------------------------------------------------------

    private async Task<IEnumerable<Proposal>> CablesAsync(Dictionary<string, int> supply)
    {
        if (!book.Shown(WaveModel.Name)) return [];
        await using var db = await factory.CreateDbContextAsync();
        var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
        return (await CableWarnings.FindAsync(db, engine.Scope, engine.Snapshot.Time)).Where(w => !busy.ContainsKey(HeadOf(w.Feeder))).Select(w => new Proposal("cable", $"cable:{w.Feeder}:{w.Count}", ProposalLevel.Today,
            L($"Izmeri kabl na izvodu {w.Feeder} pre nego što pukne"),
            [L($"Zaštita je zabeležila {w.Count} kratkih proboja koji su se sami ugasili, poslednji {ShowShortTime(w.Last)}."), L("Tako se ponaša spojnica ili kabl u koji ulazi vlaga.")],
            Affected(supply.GetValueOrDefault(w.Feeder)), "/kvar/zapisi", supply.GetValueOrDefault(w.Feeder))
        {
            Facts = new Dictionary<string, object> { ["count"] = w.Count, ["days"] = Math.Round((w.Last - w.First).TotalDays, 1), ["customers"] = supply.GetValueOrDefault(w.Feeder) },
            Draft = new()
            {
                Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = HeadOf(w.Feeder), Title = L($"Ispitivanje kabla, izvod {w.Feeder}"),
                Description = L($"Zaštita je od {ShowShort(w.First)} zabeležila {w.Count} kratkih proboja koji su se sami ugasili. Izmeri parcijalna pražnjenja i otpor izolacije, pregledaj spojnice."),
            },
        }).ToList();
    }

    private async Task<IEnumerable<Proposal>> RepeatedAsync() =>
        (await assets.RepeatedAsync(engine)).Where(r => r.Order is null).Select(r =>
        {
            var customers = r.Assets.Select(a => a.Assessment.Customers ?? 0).DefaultIfEmpty(0).Max();
            List<string> why = [L($"Kvarova na istom mestu za {AssetRules.FailureYears} godina: {r.Faults.Count}, poslednji {ShowShort(r.Faults[0].Time)}.")];
            if (r.Assets.Where(a => a.Assessment.Condition >= AssetCondition.Poor).Select(a => a.Asset.Code).ToList() is { Count: > 0 } bad) why.Add(L($"Oprema u lošem stanju: {string.Join(", ", bad.Take(3))}."));
            return new Proposal("repeated", $"repeated:{r.Element.Id}:{r.Faults.Count}", ProposalLevel.Week, $"{r.Proposal}: {r.Element.Name}", why,
                customers > 0 ? Affected(customers) : L("Svaki sledeći kvar na istom mestu košta izlazak ekipe i prekid."), "/oprema/poslovi", customers)
            {
                Payload = r.Element.Id, Facts = new Dictionary<string, object> { ["faults"] = r.Faults.Count, ["replace"] = r.Replace, ["customers"] = customers },
            };
        }).ToList();

    /// <summary>Late periodic work, only where the equipment is worth it: at risk, or late by a quarter of a year.</summary>
    private async Task<IEnumerable<Proposal>> JobsAsync()
    {
        var shared = await assets.ReadSharedAsync(engine);
        return shared.Assets.SelectMany(v => v.Jobs.Select(j => (View: v, Job: j))).Where(x => x.Job.Order is null && x.Job.DueOn < shared.Today
                && (x.View.Assessment.Risk >= AssetRisk.High || shared.Today.DayNumber - x.Job.DueOn.DayNumber >= 90))
            .OrderByDescending(x => x.View.Assessment.Risk).ThenBy(x => x.Job.DueOn).Take(200).Select(x =>
            {
                var (late, a) = (shared.Today.DayNumber - x.Job.DueOn.DayNumber, x.View.Assessment);
                List<string> why = [L($"Rok je bio {Labels.Day(x.Job.DueOn)}, kasni {late} dana.")];
                if (a.Risk >= AssetRisk.High) why.Add(L($"Oprema je pod visokim rizikom: {string.Join("; ", a.Reasons.Take(3))}."));
                return new Proposal("job", $"job:{x.Job.Asset.Id}:{x.Job.Plan.Id}", a.Risk >= AssetRisk.VeryHigh ? ProposalLevel.Today : ProposalLevel.Week, $"{x.Job.Plan.Title}: {x.Job.Asset.Code}", why,
                    a.Customers is > 0 and var n ? Affected(n) : L("Zakasneo pregled znači da se kvar vidi tek kada se desi."), $"/oprema/{x.Job.Asset.Id}", a.Customers ?? 0)
                {
                    Payload = (x.Job.Asset.Id, x.Job.Plan.Id), Facts = new Dictionary<string, object> { ["late_days"] = late, ["risk"] = a.Risk.ToString(), ["condition"] = a.Condition.ToString(), ["customers"] = a.Customers ?? 0 },
                };
            }).ToList();
    }

    // ---- what is coming ----------------------------------------------------------------------------------

    private async Task<IEnumerable<Proposal>> RiskAsync(Dictionary<string, int> supply)
    {
        List<Proposal> found = [];
        var view = await risks.ViewAsync(new());
        var missing = new Dictionary<int, StockNeed>();
        if (view?.Ready is { } ready)
        {
            var r = view.Result;
            missing = ready.Items.Where(i => i.Missing > 0).ToDictionary(i => i.Item.Id);
            if (r.Forecast && r.Storm)
                found.Add(new("storm", $"storm:{r.From:yyyyMMdd}", ProposalLevel.Today, L($"Pripremi ekipe za nevreme: {ready.Crews}"),
                    [L($"Do {ShowShortTime(r.To)} se očekuje {r.ExpectedFaults:0.0} kvarova, a bez nevremena bi ih bilo {r.Usual:0.0}."),
                        ready.Crews > ready.ActiveCrews ? L($"U najgorem času treba {ready.Crews} ekipa, a na spisku ih je {ready.ActiveCrews}.") : L($"Dežurne ekipe po predlogu: {string.Join(", ", view.Standby)}.")],
                    L("Ekipa koja već čeka stiže do kvara mnogo brže."), "/rizik", 0) { Facts = new Dictionary<string, object> { ["faults"] = Math.Round(r.ExpectedFaults, 1), ["crews"] = ready.Crews, ["active"] = ready.ActiveCrews } });
            var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
            if (r.Forecast)
                foreach (var f in r.Feeders.Where(f => f.Probability >= 0.25 && f.ExpectedFaults >= 3 * f.Usual && f.OverheadKm > 0 && !busy.ContainsKey(HeadOf(f.Feeder))).OrderByDescending(f => f.CustomerInterruptions).Take(20))
                    found.Add(new("risk", $"risk:{f.Feeder}:{r.From:yyyyMMdd}", ProposalLevel.Today, L($"Obiđi izvod {f.Feeder} pre nevremena"),
                        [L($"Verovatnoća kvara do {ShowShortTime(r.To)}: {f.Probability * 100:0}%."), L($"Glavni razlog: {f.Why}.")], Affected(f.Customers), "/rizik", f.Customers)
                    {
                        Facts = new Dictionary<string, object> { ["probability"] = Math.Round(f.Probability, 2), ["overhead_km"] = Math.Round(f.OverheadKm, 1), ["customers"] = f.Customers },
                        Draft = new()
                        {
                            Kind = OrderKind.Inspection, Priority = OrderPriority.High, Element = HeadOf(f.Feeder), Title = L($"Obilazak izvoda {f.Feeder} pre nevremena"),
                            Description = L($"Nadzemnog voda {f.OverheadKm:0.0} km. Proveri drveće uz vod, zatege i stubove. Razlog: {f.Why}."),
                        },
                    });
        }
        await using var db = await factory.CreateDbContextAsync();
        var title = L("Nabavka");
        var ordered = (await db.Orders.AsNoTracking().Where(o => o.Scope == engine.Scope && o.Kind == OrderKind.Other && o.Status != OrderStatus.Done && o.Status != OrderStatus.Cancelled).Select(o => o.Title).ToListAsync()).ToHashSet();
        var (items, lead) = (await db.StockItems.AsNoTracking().OrderBy(i => i.Name).ToListAsync(), await StockPlan.LeadDaysAsync(db));
        var forecasts = await StockPlan.ForecastAsync(db, engine.Scope, items, lead);
        foreach (var i in items)
        {
            var need = missing.GetValueOrDefault(i.Id);
            var spent = forecasts.GetValueOrDefault(i.Id) is { OrderNow: true } f ? f : null;
            if (i.Quantity >= i.Minimum && need is null && spent is null || ordered.Contains($"{title}: {i.Name}")) continue;
            var least = Math.Max(Math.Max(i.Minimum, need?.Need ?? 0), i.Quantity + (spent?.Order ?? 0));
            List<string> why = [L($"Na stanju {i.Quantity:0.##} {i.Unit}, a najmanje treba {i.Minimum:0.##} {i.Unit}.")];
            if (need is not null) why.Add(L($"Za kvarove koji se očekuju treba {need.Need:0.##} {i.Unit}."));
            if (spent is not null) why.AddRange([StockPlan.Why(i, spent), StockPlan.Lasts(spent, lead)]);
            found.Add(new("stock", $"stock:{i.Id}", need is not null || spent is not null && spent.DaysLeft < lead ? ProposalLevel.Today : ProposalLevel.Week, L($"Naruči: {i.Name}"), why, L("Ekipa bez materijala čeka, a sa njom i potrošači."), "/magacin", 0)
            {
                Facts = new Dictionary<string, object> { ["on_hand"] = i.Quantity, ["minimum"] = i.Minimum, ["need"] = need?.Need ?? 0, ["days_left"] = spent is null ? -1 : Math.Round(spent.DaysLeft) },
                Draft = new() { Kind = OrderKind.Other, Title = $"{title}: {i.Name}", Description = L($"Na stanju {i.Quantity:0.##} {i.Unit}. Naruči najmanje {Math.Max(1, Math.Ceiling(least - i.Quantity)):0.##} {i.Unit}.") + (i.Warehouse == "" ? "" : " " + L($"Magacin: {i.Warehouse}.")) },
            });
        }
        return found;
    }

    private Task<IEnumerable<Proposal>> OverloadAsync() => Task.FromResult<IEnumerable<Proposal>>([.. engine.Snapshot.Expected.Select(x => new Proposal("overload", $"overload:{x.Kind}:{x.Element}:{x.At:yyyyMMdd}", ProposalLevel.Now,
        L($"Rastereti {(x.Place == "" ? x.Element : x.Place)} pre {x.At:HH:mm}"), [L($"Oko {ShowShortTime(x.At)} se očekuje {x.Text}.")],
        x.Note is { Length: > 0 } note ? note : L("Preklapanje pre vrha ne prekida nikoga; posle ispada mreža ostaje bez rezerve."), "/opterecenje", 0)
    { Facts = new Dictionary<string, object> { ["kind"] = x.Kind.ToString(), ["value"] = double.IsFinite(x.Value) ? Math.Round(x.Value, 2) : 0, ["hours"] = Math.Round((x.At - engine.Snapshot.Time).TotalHours, 1) } })]);

    // ---- what the meters say -----------------------------------------------------------------------------

    private async Task<IEnumerable<Proposal>> MetersAsync()
    {
        // The check of a million meters is made after midnight. Nobody waits for it here.
        if (!meterCache.Fresh(engine) || await meters.ViewAsync() is not { } view) return [];
        return view.Suspects.Where(s => s.Sent is null).Select(s => new Proposal("meter", $"meter:{s.Number}", ProposalLevel.Week, L($"Proveri brojilo {s.Number}, stanica {s.Station.Id}"),
            [.. s.Reasons.Select(r => char.ToUpper(r[0]) + r[1..] + ".")], L($"Potrošnja je pala za {s.BeforeKwh - s.RecentKwh:0.0} kWh na dan."), "/brojila/kontrola", 0)
        {
            Payload = s, Facts = new Dictionary<string, object> { ["relative"] = Math.Round(s.Relative, 2), ["tampers"] = s.Tampers, ["feeder_loss"] = Math.Round(s.FeederLoss ?? 0, 3), ["score"] = Math.Round(s.Score, 2) },
        }).ToList();
    }

    private async Task<IEnumerable<Proposal>> PhasesAsync()
    {
        if (!phaseCache.Fresh(engine) || await phases.ViewAsync() is not { } view) return [];
        return view.Stations.Where(s => s.Sent is null && s.Study.Moves.Count > 0 && s.Study.Unbalance >= PhaseBalance.High).OrderByDescending(s => s.Study.Unbalance).Select(s => new Proposal("phase", $"phase:{s.Station.Id}",
            ProposalLevel.Week, L($"Prebaci merna mesta na druge faze: {s.Station.Name}"), [L($"Neravnoteža faza je {s.Study.Unbalance:0}%."), L($"Dovoljno je prebaciti {s.Study.Moves.Count}, posle toga {s.Study.After:0}%.")],
            Affected(s.Station.Customers), "/brojila/faze", s.Station.Customers)
        { Payload = s, Facts = new Dictionary<string, object> { ["unbalance"] = Math.Round(s.Study.Unbalance), ["moves"] = s.Study.Moves.Count, ["after"] = Math.Round(s.Study.After) } }).ToList();
    }

    private async Task<IEnumerable<Proposal>> LoadAsync(Dictionary<string, int> supply)
    {
        var busy = await assets.OpenOrdersByElementAsync(engine.Scope);
        return (await UnusualAsync(factory, engine)).Where(u => !busy.ContainsKey(HeadOf(u.Feeder)) && supply.ContainsKey(u.Feeder)).Select(u => new Proposal("load", $"load:{u.Feeder}:{u.Kind}",
            u.Kind == UnusualKind.Frozen || u.Days >= 3 ? ProposalLevel.Today : ProposalLevel.Week, L($"Proveri potrošnju izvoda {u.Feeder}"),
            [L($"{ShowShort(u.Day)}: {u.Text}."), .. u.Expected > 0 ? new[] { L($"Izmereno {u.Measured:N0} kWh, očekivano {u.Expected:N0} kWh. Prognoza ovde obično greši {u.Usual * 100:0}%.") } : []],
            u.Meaning, $"/prognoza", supply.GetValueOrDefault(u.Feeder))
        {
            Facts = new Dictionary<string, object> { ["kind"] = u.Kind.ToString(), ["deviation"] = Math.Round(u.Deviation, 2), ["days"] = u.Days, ["usual_error"] = Math.Round(u.Usual, 2) },
            Draft = new() { Kind = OrderKind.Inspection, Element = HeadOf(u.Feeder), Title = L($"Provera merenja, izvod {u.Feeder}"), Description = $"{ShowShort(u.Day)}: {u.Text}. {u.Meaning}" },
        }).ToList();
    }

    public static async Task<IReadOnlyList<UnusualLoad>> UnusualAsync(IDbContextFactory<DmsDb> factory, GridEngine engine)
    {
        var (scope, today) = (engine.Scope, DateOnly.FromDateTime(engine.Snapshot.Time));
        var from = today.AddDays(-UnusualLoads.Days);
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.LoadDays.AsNoTracking().Where(r => r.Scope == scope && r.Day >= from && r.Day < today).ToListAsync();
        return UnusualLoads.Find(engine.Forecast ?? new(new Dictionary<string, FeederForecast>(), new Dictionary<DateOnly, double>()), rows.Select(r => (r.Feeder, r.ToDay())), today);
    }

    // ---- decisions ---------------------------------------------------------------------------------------

    public Task<CommandResult> AcceptAsync(string key) => DecideAsync(key, async (p, user) =>
    {
        var before = await LastOrderAsync();
        var result = p switch
        {
            { Kind: "cause", Payload: ValueTuple<int, OutageCause> c } => await WriteCauseAsync(c.Item1, c.Item2),
            { Kind: "check", Payload: int number } => await orders.CompleteRecordAsync(number),
            { Payload: WorkMerge m } => await orders.MergeAsync(m),
            { Kind: "normal" } => engine.RequestPlan(PlanKind.ReturnToNormal, user),
            { Kind: "stale", Payload: int request } => await connections.CheckAsync(request),
            { Payload: ClockFix fix } => await CorrectAsync(fix),
            { Payload: UnseenOutage u } => await RecordUnseenAsync(u),
            { Payload: OrderTwin t } => await orders.CloseTwinAsync(t.Keep.Id, t.Drop.Id),
            { Kind: "repeated", Payload: string element } => await equipment.OpenRepeatedAsync(element),
            { Kind: "job", Payload: ValueTuple<int, int> job } => await equipment.OpenOrdersAsync([job], null),
            { Payload: MeterSuspect suspect } => await meters.SendAsync(suspect),
            { Payload: PhaseStationView station } => await phases.SendAsync(station),
            { Draft: { } draft } => await orders.CreateAsync(draft) is var r ? new CommandResult(r.Ok, r.Message) : null!,
            _ => new CommandResult(true, L("Upisano je da preuzimaš.")),
        };
        if (!result.Ok) return (result, null);
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var order = await db.Orders.AsNoTracking().Where(o => o.Scope == scope && o.Id > before && o.CreatedBy == user).OrderBy(o => o.Id).Select(o => (int?)o.Id).FirstOrDefaultAsync();
        return (result, Row(p, user, ProposalDecision.Accepted, "", "", order));
    });

    public Task<CommandResult> LaterAsync(string key) => DecideAsync(key, (p, user) =>
        Task.FromResult<(CommandResult, ProposalRow?)>((new(true, L("Predlog će se vratiti za 12 sati.")), Row(p, user, ProposalDecision.Later, "", "", null))));

    /// <param name="reason">One of <see cref="Proposals.Reasons"/>.</param>
    public Task<CommandResult> RejectAsync(string key, string reason, string note = "") => DecideAsync(key, (p, user) =>
        Task.FromResult<(CommandResult, ProposalRow?)>(Proposals.Reasons.Contains(reason)
            ? (new(true, L("Predlog je odbijen. Razlog je sačuvan kao primer.")), Row(p, user, ProposalDecision.Rejected, reason, note, null))
            : (new(false, L("Izaberi zašto se predlog odbija.")), null)));

    private async Task<CommandResult> DecideAsync(string key, Func<Proposal, string, Task<(CommandResult Result, ProposalRow? Row)>> decide)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return Denied;
        if (engine != host.Current) return OutageDesk.Replaced;
        await cache.Decide.WaitAsync();
        try
        {
            var (all, _, _) = await ReadAsync(false);
            var found = all.FirstOrDefault(p => p.Key == key);
            // The page of an order offers it for older orders too.
            if (key.StartsWith("check:", StringComparison.Ordinal) && int.TryParse(key.AsSpan(6), out var number)) found = (await ChecksAsync(number)).FirstOrDefault();
            if (found is not { } proposal || (await HiddenAsync()).Contains(key)) return new(false, L("Ovaj predlog više ne važi ili je o njemu već odlučeno."));
            var (result, row) = await decide(proposal, user.UserName!);
            if (row is not null)
            {
                await using var db = await factory.CreateDbContextAsync();
                db.Proposals.Add(row);
                await db.SaveChangesAsync();
                var what = row.Decision switch { ProposalDecision.Accepted => L("prihvaćen"), ProposalDecision.Later => L("odložen"), _ => L($"odbijen, {Proposals.ReasonText(row.Reason)}") };
                host.Audit(user.UserName!, L($"Predlog „{proposal.Title}“: {what}"));
                feed.Notify();
            }
            return result;
        }
        finally { cache.Decide.Release(); }
    }

    private ProposalRow Row(Proposal p, string user, ProposalDecision decision, string reason, string note, int? order) => new()
    {
        Scope = engine.Scope, Kind = p.Kind, Key = OutageDesk.Clip(p.Key, 120), Level = p.Level, Title = OutageDesk.Clip(p.Title, 200), Why = OutageDesk.Clip(string.Join("\n", p.Why), 2000),
        Facts = JsonSerializer.Serialize(p.Facts, ModelBook.Json), Decision = decision, Reason = reason, Note = OutageDesk.Clip(note, 300), User = user, At = engine.Snapshot.Time, OrderId = order,
    };

    private async Task<int> LastOrderAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Orders.MaxAsync(o => (int?)o.Id) ?? 0;
    }

    private async Task<CommandResult> WriteCauseAsync(int id, OutageCause cause)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Outages.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id && o.Scope == engine.Scope) is not { } outage) return new(false, L("Prekid ne postoji."));
        // Somebody may have entered it meanwhile, and what a person has found wins.
        return outage.Cause != OutageCause.Unknown ? new(false, L($"Uzrok je već upisan: {outage.Cause.Text()}.")) : await outages.DescribeAsync(id, cause, outage.ForceMajeure, outage.EstimatedAt, outage.Note);
    }

    /// <summary>How the proposals have done, by kind.</summary>
    public async Task<ProposalTrack> StatsAsync() => await guard.RequireAsync(Roles.Operators) is null ? new([], []) : await TrackAsync();

    private async Task<ProposalTrack> TrackAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await ProposalTrack.ReadAsync(db, engine);
    }
}
