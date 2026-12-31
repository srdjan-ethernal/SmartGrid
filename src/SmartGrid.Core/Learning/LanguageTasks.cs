using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SmartGrid.Core.Learning;

/// <summary>What the language model is asked to do with a text.</summary>
public enum LanguageTask { Ask, Call, Note }

/// <summary>A question of the control room, turned into one command.</summary>
/// <param name="Do">One of <see cref="LanguageTasks.Commands"/>.</param>
/// <param name="Place">As written.</param>
/// <param name="When">See <see cref="LanguageTasks.Period"/>; empty when it was not said.</param>
public sealed record AskCommand(string Do, string Place = "", string When = "");

/// <summary>What a customer has said, sorted.</summary>
/// <param name="Kind">danger, no_supply, bad_voltage or other.</param>
public sealed record CallReading(string Kind, IReadOnlyList<string> Signs, string Scope = "", string Address = "")
{
    /// <summary>Signs of danger win over whatever the kind says.</summary>
    public bool Danger => Kind == "danger" || Signs.Any(LanguageTasks.DangerSigns.Contains);
    public bool Medical => Signs.Contains("medical");
}

/// <summary>What a crew has written about its work, sorted.</summary>
public sealed record NoteReading(string Cause, string Part, string State, bool Follow);

/// <summary>
/// The texts for the language model and the only shapes in which it may answer. The model never gives a number and never operates anything:
/// it says what was meant, and the program does the rest.
/// </summary>
public static class LanguageTasks
{
    public const string Name = "language";
    public const int MaxText = 1000;
    public static readonly IReadOnlyList<string> Commands = ["outages", "reliability", "worst", "calls", "orders", "crews", "alarms", "load", "forecast", "voltage", "supply", "effect", "station",
        "faults", "risk", "customers", "stock", "losses", "theft", "works", "first", "search", "switch", "none"];
    public static readonly IReadOnlyList<string> DangerSigns = ["wire_down", "sparks", "fire", "shock", "pole", "tree", "open_box", "water"];

    public static string Prompt(LanguageTask task) => Resource($"{task.ToString().ToLowerInvariant()}.txt");
    public static string Schema(LanguageTask task) => Resource($"{task.ToString().ToLowerInvariant()}.schema.json");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Read = new();
    private static string Resource(string name) => Read.GetOrAdd(name, n =>
    {
        using var stream = typeof(LanguageTasks).Assembly.GetManifestResourceStream("SmartGrid.Core.Learning.Prompts." + n)!;
        return new StreamReader(stream, Encoding.UTF8).ReadToEnd();
    });

    /// <returns>Null when the answer has another shape, or says something that was not in the text.</returns>
    public static AskCommand? ParseAsk(string json, string text) => Try(json, e =>
    {
        var (what, place, when) = (Text(e, "do"), Text(e, "place"), Text(e, "when"));
        // A place that nobody has written is an invention, and is dropped.
        return Commands.Contains(what) ? new AskCommand(what, Contains(text, place) ? place : "", when) : null;
    });

    public static CallReading? ParseCall(string json, string text) => Try(json, e =>
    {
        var kind = Text(e, "kind");
        var address = Text(e, "address");
        return kind is "danger" or "no_supply" or "bad_voltage" or "other"
            ? new CallReading(kind, [.. e.GetProperty("signs").EnumerateArray().Select(s => s.GetString() ?? "").Where(s => SignText(s) != "").Distinct()], Text(e, "scope"), Contains(text, address) ? address : "") : null;
    });

    public static NoteReading? ParseNote(string json) => Try(json, e =>
        new NoteReading(Text(e, "cause"), Text(e, "part"), Text(e, "state"), e.GetProperty("follow").GetBoolean()) is var note && PartText(note.Part) != "" ? note : null);

    private static bool Contains(string text, string part) => part == "" || Plain(text).Contains(Plain(part), StringComparison.Ordinal);
    private static string Text(JsonElement e, string name) => e.GetProperty(name).GetString()?.Trim() ?? "";

    private static T? Try<T>(string json, Func<JsonElement, T?> read) where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return read(document.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    /// <param name="To">The first moment after the period.</param>
    public static (DateTime From, DateTime To, string Text) Period(string when, DateTime now, string usual)
    {
        var today = now.Date;
        var month = new DateTime(today.Year, today.Month, 1);
        return (when == "" ? usual : when) switch
        {
            "yesterday" => (today.AddDays(-1), today, L("juče")),
            "tomorrow" => (today.AddDays(1), today.AddDays(2), L("sutra")),
            "week" => (today.AddDays(-6), now, L("poslednjih sedam dana")),
            "month" => (month, now, L("ovaj mesec")),
            "year" => (new(today.Year, 1, 1), now, L("ova godina")),
            "last_month" => (month.AddMonths(-1), month, L("prošli mesec")),
            "last_year" => (new(today.Year - 1, 1, 1), new(today.Year, 1, 1), L("prošla godina")),
            _ => (today, now, L("danas")),
        };
    }

    public static string CommandText(string command) => command switch
    {
        "outages" => L("prekidi"), "reliability" => L("pouzdanost"), "worst" => L("najslabiji izvodi"), "calls" => L("prijave potrošača"), "orders" => L("radni nalozi"),
        "crews" => L("slobodne ekipe"), "alarms" => L("alarmi"), "load" => L("opterećenje sada"), "forecast" => L("očekivano opterećenje"), "voltage" => L("napon"),
        "supply" => L("odakle se napaja"), "effect" => L("ko ostaje bez napajanja"), "station" => L("podaci o stanici"), "faults" => L("mesto kvara"), "risk" => L("rizik od kvara"),
        "customers" => L("važni potrošači"), "stock" => L("magacin"), "losses" => L("gubici"), "theft" => L("sumnjiva brojila"), "works" => L("planirani radovi"),
        "first" => L("šta uraditi prvo"), "search" => L("pretraga zapisa"), "switch" => L("upravljanje aparatom"), _ => L("nešto drugo"),
    };

    public static string KindText(string kind) => kind switch { "danger" => L("opasnost"), "no_supply" => L("nema struje"), "bad_voltage" => L("loš napon"), _ => L("ostalo") };

    public static string SignText(string sign) => sign switch
    {
        "wire_down" => L("provodnik na zemlji"), "sparks" => L("varniči"), "fire" => L("vatra ili dim"), "shock" => L("strujni udar"), "pole" => L("oštećen stub"), "tree" => L("drvo na vodu"),
        "open_box" => L("otvoren orman ili stanica"), "water" => L("voda kod opreme"), "bang" => L("prasak"), "flicker" => L("svetlo treperi"), "low" => L("nizak napon"), "high" => L("previsok napon"),
        "part" => L("nema jedne faze ili dela stana"), "medical" => L("neko zavisi od medicinskog uređaja"), _ => "",
    };

    public static string PartText(string part) => part switch
    {
        "cable" => L("kabl"), "joint" => L("spojnica"), "termination" => L("kablovska završnica"), "conductor" => L("nadzemni provodnik"), "insulator" => L("izolator"), "pole" => L("stub"),
        "transformer" => L("transformator"), "switchgear" => L("rasklopni aparat"), "fuse" => L("osigurač"), "arrester" => L("odvodnik prenapona"), "low_voltage" => L("niskonaponska mreža"),
        "meter" => L("brojilo"), "protection" => L("zaštita"), "none" => L("nije oštećen nijedan deo"), _ => "",
    };

    public static string StateText(string state) => state switch { "temporary" => L("privremeno popravljeno"), "open" => L("nije popravljeno"), _ => L("popravljeno") };

    /// <summary>Small letters without accents, Serbian Cyrillic as Latin, so that texts can be compared however they were typed.</summary>
    public static string Plain(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            var at = "абвгдђежзијклмнопрстћуфхцчш".IndexOf(c);
            result.Append(c switch { 'đ' or 'ђ' => "dj", 'љ' => "lj", 'њ' => "nj", 'џ' => "dz", _ => at >= 0 ? "abvgd?ezzijklmnoprstcufhccs"[at].ToString() : c.ToString() });
        }
        return result.ToString();
    }
}

/// <summary>
/// The same tasks by plain lists of words, for when the language model does not run. They know far less, but a wire on the ground is
/// noticed even then. Their danger signs are used beside the model as well, so that what either of them sees is not missed.
/// </summary>
public static class LanguageRules
{
    // Beginnings of words, after LanguageTasks.Plain. A space is where a word begins. "a+b" means both, in any order.
    private static readonly (string Sign, string[] Words)[] Signs =
    [
        ("wire_down", [.. from what in new[] { " zic", "provodnik", " kabl " } from how in new[] { " visi", " vise ", " lezi", " pala", " pukl", " pao ", " pale ", "na zemlj", "otkin", "otkac" } select what + "+" + how,
            .. from what in new[] { " wire", " cable", " conductor", "power line" } from how in new[] { "on the ground", "hanging", "fallen", " fell", "came down", " down ", "snapped", "lying" } select what + "+" + how,
            .. from what in new[] { "провод" } from how in new[] { "висит", "лежит", "упал", "оборв" } select what + "+" + how,
            "zica lezi", "zica na", "zice vise", "zica visi", "pukla je zica", "pala zica", "zica se otkin", "kabl visi", "kabl je pao", "kabl lezi", "provodnik na zemlj", "pao provodnik", "zica je pala", "wire down", "wire on the", "wire is", "wires are", "wires down", "line is down", "line down", "line snapped", "cable came down", "fallen wire", "fallen cable",
            "cable en el suelo", "cable caido", "fil par terre", "cable est par terre", "leitung liegt", "leitung auf dem boden", "cabo no chao", "провод лежит", "провод упал", "оборвался провод", "电线掉", "电线落", "سلك ساقط"]),
        ("sparks", ["varnic", "iskri", "iskre", "spark", "arcing", "chispa", "etincelle", "funken", "faisca", "искр", "火花", "شرر"]),
        ("fire", ["gori ", "dim ", "dimi", "paljevin", "zapalio", "pozar", "smok", " fire", "burning", "humo", "fumee", "ca fume", "rauch", "brennt", "fumo", "дым", "горит", "冒烟", "着火", "دخان", "حريق"]),
        ("shock", ["udarila struja", "struja udarila", "struja me", "udarila me struja", "stresla", "trese me", "peckanje", "shock", "electrocut", "tingle", "calambre", "descarga", "electris", "stromschlag", "choque", "ударило током", "током удар", "触电", "صعق"]),
        ("pole", ["bandera", "banderu", "stub se", "slomljen stub", "stub visi", "stub pukao", "udarila u stub", "zakacio stub", "pole is", "broken pole", "leaning pole", "clipped the pole", "hit the pole", "poste esta", "poste roto", "poteau", "mast steht", "mast ist", "столб накл", "столб слом", "задел столб", "电线杆歪", "电线杆断"]),
        ("tree", ["drvo na z", "drvo je palo", "palo drvo", "grana na", "grana lezi", "grane dodir", "tree fell", "tree on", "branch on", "branch is lying", "branches are touching", "arbol", "rama sobre", "arbre", "branche", "baum", " ast ", "arvore", "дерево", "ветка", "树", "شجرة", "غصن"]),
        ("open_box", ["otvoren orman", "orman je otvoren", "otvorena vrata", "vrata od trafo", "vrata trafo", "otvorena trafo", "razvalio orman", "substation door", "cabinet is open", "open cabinet", "open box", "climbing into the substation", "puerta del trans", "porte du poste", "tur der trafo", "porta do posto", "дверь подстанции", "变电站的门", "باب المحطة"]),
        ("water", ["voda ulazi", "voda curi", "curi voda", "voda se sliva", "poplavljen", "pun vode", "flooded", "water is", "water in", "inundad", "inondee", "uberflutet", "inundada", "затоплен", "被淹", "مغمور"]),
        ("bang", ["prasak", "eksplozij", "grunulo", "tresnulo", "kao bomba", "loud bang", "explosion", "knall", "estrondo", "хлопок", "взрыв", "巨响", "爆炸", "انفجار"]),
        ("flicker", ["treper", "zmirka", "zmirk", "dodje pa ode", "flicker", "blink", "parpadea", "clignote", "flackert", "piscar", "мигает", "闪", "ترمش"]),
        ("low", ["slab napon", "napon je slab", "jedva svetl", "jedva radi", "jedva greje", "nizak napon", "very dim", "low voltage", "voltage is weak", "tension esta muy baja", "tension est trop faible", "spannung ist zu niedrig", "tensao esta muito baixa", "напряжение слаб", "电压太低", "الجهد ضعيف"]),
        ("high", ["previsok", "visok napon", "pregorel", "pregoreo mi", "izgoreo televizor", "voltage is too high", "bulbs blew", "burned out", "tension es muy alta", "tension est trop haute", "spannung ist zu hoch", "tensao esta alta", "слишком высокое", "电压太高", "الجهد عال"]),
        ("part", ["pola kuce", "jedna faza", "half the house", "one phase", "media casa", "moitie de la maison", "halbe haus", "metade da casa", "половине дома", "半个屋", "نصف البيت"]),
        ("medical", ["kiseonik", "dijaliz", "inhalator", "respirator", "oxygen", "dialysis", "ventilator", "oxigeno", "oxygene", "respirateur", "respirador", "beatmung", "sauerstoff", "beatmet", "oxigenio", "кислород", "ивл", "制氧", "呼吸机", "أكسجين", "تنفس"]),
    ];
    private static readonly string[] NoSupply = ["nema struje", "nestalo struj", "nestalo je struje", "bez struje", "nemamo struj", "mrak", "no power", "power is out", "power went out", "without power", "no electricity", "dark", "off since", "sin luz", "no hay luz", "a oscuras", "sans electricite", "plus de courant", "kein strom", "keinen strom", "dunkel", "stromausfall", "sem luz", "faltou a luz", "нет света", "света нет", "без света", "没电", "停电", "黑了", "بدون كهرباء", "لا توجد كهرباء", "انقطعت الكهرباء"];
    private static readonly string[] Many = ["cela ulica", "cela zgrada", "celo selo", "pola sela", "celom komsiluku", "komsije isto", "ni komsije", "whole street", "whole road", "entire building", "neighbours are out", "toda la calle", "todo el edificio", "toute la rue", "tout l'immeuble", "ganze strasse", "ganze straße", "ganze haus", "rua toda", "predio todo", "вся улица", "весь дом", "整条街", "整栋楼", "الشارع كله", "المبنى كله"];
    private static readonly string[] One = ["samo kod mene", "samo nasa kuca", "komsije imaju", "only my house", "only us", "neighbours have", "next door is fine", "solo en mi casa", "seulement chez moi", "nur bei mir", "so em minha casa", "только у меня", "只有我家", "عندي فقط"];

    public static CallReading Call(string text)
    {
        var t = " " + LanguageTasks.Plain(text) + " ";
        bool Has(string[] words) => words.Any(w => w.Split('+').All(part => t.Contains(LanguageTasks.Plain(part), StringComparison.Ordinal)));
        var signs = Signs.Where(s => Has(s.Words)).Select(s => s.Sign).ToList();
        var kind = signs.Any(LanguageTasks.DangerSigns.Contains) ? "danger" : signs.Any(s => s is "flicker" or "low" or "high") ? "bad_voltage"
            : Has(NoSupply) || signs.Any(s => s is "part" or "medical" or "bang") ? "no_supply" : "other";
        return new(kind, signs, Has(One) ? "one" : Has(Many) ? "many" : "");
    }

    /// <summary>Both readings together: a sign that either has seen counts when it is about danger or health.</summary>
    public static CallReading Join(CallReading model, CallReading rules)
    {
        var extra = rules.Signs.Where(s => !model.Signs.Contains(s) && (LanguageTasks.DangerSigns.Contains(s) || s == "medical")).ToList();
        return extra.Count == 0 ? model : model with { Signs = [.. model.Signs, .. extra], Kind = extra.Any(LanguageTasks.DangerSigns.Contains) ? "danger" : model.Kind };
    }

    private static readonly (string Do, string[] Words)[] Asks =
    [
        ("switch", ["ukljuci ", "iskljuci ", "ugasi ", "otvori prekidac", "zatvori prekidac", "prebaci ", "vrati napon", "switch off ", "open breaker", "close breaker", "turn off", "turn on", "re-energise"]),
        ("first", ["sta da uradim", "sta da radim", "sta prvo", "sta uraditi prvo", "sta je najvaznije", "sta je najhitnije", "sta je hitno", "what should i do", "what first", "do first", "most urgent"]),
        ("search", ["zadnji put", "poslednji put", "da li smo ikad", "jesmo li ikad", "nadji ", "pronadji ", "trazi ", "last time", "when did we", "have we ever", "did we ever", "search "]),
        ("effect", ["ko ostaje", "ako iskljucim", "ako ispadne", "ako otkaze", "who loses", "what if", "if i open", "impact of"]),
        ("supply", ["odakle se napaja", "koji izvod hrani", "odakle", "fed from", "which feeder supplies"]),
        ("reliability", ["saidi", "saifi", "caidi", "maifi", "pouzdanost", "reliab"]),
        ("worst", ["najgor", "najslabij", "najcesce", "worst", "weakest"]),
        ("forecast", ["prognoz", "ocekivan", "sutra opterec", "forecast", "peak tomorrow", "expected load"]),
        ("losses", ["gubi", "loss"]), ("theft", ["krad", "sumnjiv", "neovlasc", "steal", "suspicio"]), ("stock", ["magacin", "na stanju", "spojnic", "stock", "store", "warehouse"]),
        ("works", ["planiran", "najavljen", "planned", "maintenance"]), ("risk", ["rizi", "nevreme", "oluj", "storm", "risk"]), ("customers", ["bolnic", "vazni potros", "hospital", "critical customer", "key customer"]),
        ("calls", ["prijav", "zvao", "zvali", "calls", "called", "complain"]), ("orders", ["nalo", "work order", "jobs"]), ("crews", ["ekip", "monter", "crew"]), ("alarms", ["alarm"]),
        ("faults", ["gde je kvar", "mesto kvara", "where is the fault", "fault location"]), ("voltage", ["napon", "voltage"]), ("load", ["opterec", "koliko vuce", "load"]),
        ("outages", ["prekid", "bez struje", "nema struje", "outage", "without power", "power out"]), ("station", ["stanic", "station", "podaci o"]),
    ];
    private static readonly (string When, string[] Words)[] Times =
    [
        ("last_month", ["proslog mesec", "proslom mesec", "last month"]), ("last_year", ["prosle godin", "proslu godin", "lane", "lani", "last year"]), ("yesterday", ["juce", "yesterday"]), ("tomorrow", ["sutra", "tomorrow"]),
        ("week", ["nedelj", "sedam dana", "week", "seven days"]), ("month", ["mesec", "month"]), ("year", ["godin", "year"]), ("today", ["danas", "jutros", "today"]), ("now", ["sada", "trenutno", "now", "at the moment"]),
    ];

    private static readonly string[] TimeWords = ["prosl", "godin", "mesec", "nedelj", "danas", "jutros", "juce", "lane", "lani", "ove", "ovog", "sedam", "dana", "last", "this", "year", "month", "week", "today", "yesterday", "seven", "days"];

    /// <summary>The question without what says when, for a search in which the time is a condition and not a word.</summary>
    public static string WithoutTime(string text) =>
        string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => LanguageTasks.Plain(w).Trim('?', '.', ',', '!') is var p && !TimeWords.Any(t => t.Length > 4 ? p.StartsWith(t, StringComparison.Ordinal) : p == t)));

    /// <param name="isPlace">Whether a word of the question names something in the network.</param>
    public static AskCommand Ask(string text, Func<string, bool> isPlace)
    {
        var t = " " + LanguageTasks.Plain(text) + " ";
        string First((string Name, string[] Words)[] lists) => lists.FirstOrDefault(l => l.Words.Any(w => t.Contains(w, StringComparison.Ordinal))).Name ?? "";
        var words = text.Split([' ', ',', '?', '!', ';', '"', '„', '“'], StringSplitOptions.RemoveEmptyEntries).Select(w => w.TrimEnd('.')).ToArray();
        var place = Enumerable.Range(0, Math.Max(0, words.Length - 1)).Select(i => words[i] + " " + words[i + 1]).Concat(words).FirstOrDefault(w => w.Length > 1 && isPlace(w)) ?? "";
        var (what, when) = (First(Asks), First(Times));
        if (what == "load" && when is ("tomorrow" or "week")) what = "forecast";
        return new(what != "" ? what : place != "" ? "station" : "none", place, when);
    }

    private static readonly string[] Leads = [" a ", " i ", " and ", " what about ", " how about ", " y ", " et ", " und ", " e ", " sta je sa ", " sta sa "];
    private static readonly string[] There = [" tamo ", " tu ", " na njemu ", " na njoj ", " u njoj ", " za njega ", " za nju ", " isto to ", " there ", " for it ", " on it "];

    /// <summary>
    /// A question that only makes sense after the one before it: "and tomorrow?", "a na Z2?", "a ko je tamo zvao?". What was not said again
    /// is taken from the earlier question.
    /// </summary>
    /// <returns>Null when the question stands by itself.</returns>
    public static AskCommand? Follow(string text, AskCommand read, AskCommand before)
    {
        if (before.Do is "none" or "switch") return null;
        var t = " " + string.Join(' ', LanguageTasks.Plain(text).Split([' ', ',', '?', '!', '.'], StringSplitOptions.RemoveEmptyEntries)) + " ";
        var words = t.Count(c => c == ' ') - 1;
        var lead = Leads.Any(l => t.StartsWith(l, StringComparison.Ordinal));
        // Only a place, or only a time: what is asked stays the same.
        if (read.Do is "none" or "station" && (read.Place != "" || read.When != "") && words <= 6 && (lead || read.Do == "none" || words <= 2) && !t.Contains("stanic", StringComparison.Ordinal) && !t.Contains(" podaci ", StringComparison.Ordinal))
        {
            var what = before.Do == "load" && read.When == "tomorrow" ? "forecast" : before.Do == "forecast" && read.When is "now" ? "load" : before.Do;
            return new(what, read.Place != "" ? read.Place : before.Place, read.When != "" ? read.When : before.When);
        }
        // Something else about the same place.
        return read.Do != "none" && read.Place == "" && before.Place != "" && There.Any(w => t.Contains(w, StringComparison.Ordinal)) ? read with { Place = before.Place } : null;
    }

    private static readonly (string Cause, string[] Words)[] Causes =
    [
        ("third_party", ["bager", "kamion", "vozil", "ukrad", "vandal", "izvodjac", "excavator", "digger", "lorry", "truck", "stolen", "vandal"]),
        ("animals", ["mis ", "ptic", "kuna", "lasic", "mack", "zmij", "mouse", "bird", "marten", "weasel", " cat ", "snake"]),
        ("weather", ["grom", "munj", "oluj", "vetr", "vetar", "led ", "sneg", "lightning", "storm", "wind", " ice", "snow"]),
        ("vegetation", ["grana", "grane", "drvo", "hrast", "rastinj", "branch", "tree", "oak"]),
        ("overload", ["preopterec", "prevelik", "overload", "too much load", "demand too high"]),
        ("human_error", ["nasa gresk", "pogresno", "zaboravlj", "ostavio uzemlj", "by mistake", "wrongly connected", "earthing left"]),
        ("equipment", ["dotraj", "starost", "ostarel", "vlag", "voda", "istros", "worn", "aged", "moisture", "water inside", "defect"]),
    ];
    private static readonly (string Part, string[] Words)[] Parts =
    [
        ("joint", ["spojnic", "joint"]), ("termination", ["zavrsnic", "kablovska glava", "kablovskoj glavi", "termination"]), ("arrester", ["odvodnik", "arrester"]), ("insulator", ["izolator", "insulator"]),
        ("fuse", ["osigurac", "fuse"]), ("low_voltage", ["0,4 kv", "0.4 kv", " nn ", "niskonapon", "lv "]), ("meter", ["brojil", "meter "]), ("protection", ["relej", "zastit", "relay", "protection"]),
        ("switchgear", ["rastavljac", "prekidac", "sklopk", "celij", "sabirnic", "disconnector", "breaker", "cubicle"]), ("transformer", ["trafo ", "transformator", "transformer"]),
        ("conductor", ["provodnik", "zice", "conductor", "wires"]), ("cable", ["kabl", "cable"]), ("pole", ["stub", "pole"]),
    ];

    public static NoteReading Note(string text)
    {
        var t = " " + LanguageTasks.Plain(text) + " ";
        string First((string Name, string[] Words)[] lists, string none) => lists.FirstOrDefault(l => l.Words.Any(w => t.Contains(w, StringComparison.Ordinal))).Name ?? none;
        bool Has(params string[] words) => words.Any(w => t.Contains(w, StringComparison.Ordinal));
        var state = Has("privremen", "provizorn", "temporar", "provisional") ? "temporary" : Has("nije popravlj", "cekamo", "nismo uspeli", "not repaired", "waiting for") ? "open" : "fixed";
        return new(First(Causes, "unknown"), First(Parts, "none"), state, state != "fixed" || Has("treba doci", "treba zamen", "zakazat", "mora na", "treba se vrat", "come back", "schedule", "must be", "should be"));
    }
}
