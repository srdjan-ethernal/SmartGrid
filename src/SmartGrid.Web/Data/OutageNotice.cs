using System.Globalization;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>A settlement in an announcement, with the streets of all its stations that lose supply.</summary>
/// <param name="Streets">Empty when the whole settlement is meant or nothing is written.</param>
public sealed record NoticePlace(string Place, IReadOnlyList<string> Streets, IReadOnlyList<WorkStation> Stations)
{
    public int Customers => Stations.Sum(s => s.Customers);
    public string Text => Streets.Count == 0 ? Place : $"{Place}: {string.Join(", ", Streets)}";
}

/// <summary>A key customer of a station that loses supply.</summary>
/// <param name="Brief">Only a short break while the supply is moved, not the whole work.</param>
public sealed record NoticeCustomer(KeyCustomerRow Customer, WorkStation Station, bool Brief);

/// <summary>
/// The announcement of a planned outage: the text for the website and the media, the settlements and streets by the
/// areas of the stations, and the key customers to call on their own. Made from the calculated switching program.
/// </summary>
/// <param name="Unknown">Stations without a written area; the text names them by the station.</param>
public sealed record OutageNotice(PlannedOutage Work, WorkProgram Program, IReadOnlyList<NoticePlace> Dark, IReadOnlyList<NoticePlace> Brief,
    IReadOnlyList<WorkStation> Unknown, IReadOnlyList<NoticeCustomer> Customers, string Network, OperatingMode Mode, string ModeName, DateTime Made)
{
    private static readonly CultureInfo Serbian = CultureInfo.GetCultureInfo("sr-Latn-RS");

    public OrderRow Order => Work.Order;
    public bool Real => Mode == OperatingMode.Live;
    /// <summary>The program can still change until it is approved.</summary>
    public bool Final => Work.Status is WorkPlanStatus.Approved or WorkPlanStatus.Active or WorkPlanStatus.Completed;
    public bool Empty => Dark.Count == 0 && Brief.Count == 0;

    public static OutageNotice Create(PlannedOutage work, WorkProgram program, IReadOnlyCollection<StationAreaRow> areas, IReadOnlyCollection<KeyCustomerRow> customers,
        string network, OperatingMode mode, string modeName, DateTime made)
    {
        var areaOf = areas.ToDictionary(a => a.Station, StringComparer.OrdinalIgnoreCase);
        var brief = program.Brief.Where(b => !program.Dark.Any(d => d.Id == b.Id)).ToList();
        var unknown = program.Dark.Concat(brief).Where(s => !areaOf.ContainsKey(s.Id)).ToList();
        var stations = program.Dark.Select(s => (Station: s, Brief: false)).Concat(brief.Select(s => (Station: s, Brief: true))).ToList();
        var mine = customers.Join(stations, c => c.Station.ToUpperInvariant(), s => s.Station.Id.ToUpperInvariant(), (c, s) => new NoticeCustomer(c, s.Station, s.Brief))
            .OrderBy(c => c.Brief).ThenBy(c => c.Customer.Kind).ThenBy(c => c.Customer.Name, StringComparer.Create(Serbian, true)).ToList();
        return new(work, program, Places(program.Dark), Places(brief), unknown, mine, network, mode, modeName, made);

        IReadOnlyList<NoticePlace> Places(IEnumerable<WorkStation> list) =>
        [
            .. list.Select(s => (Station: s, Area: areaOf.GetValueOrDefault(s.Id)))
                .GroupBy(x => x.Area?.Place ?? L($"Područje trafostanice {x.Station.Name} ({x.Station.Id})"), StringComparer.OrdinalIgnoreCase)
                .Select(g => new NoticePlace(g.Key, [.. g.SelectMany(x => Streets(x.Area?.Streets ?? "")).Distinct(StringComparer.OrdinalIgnoreCase)], [.. g.Select(x => x.Station)]))
                .OrderBy(p => p.Place, StringComparer.Create(Serbian, true)),
        ];
    }

    private static IEnumerable<string> Streets(string text) =>
        text.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string When
    {
        get
        {
            var (from, to) = (Program.From, Program.To);
            return from.Date == to.Date
                ? L($"u {Day(from)} od {from:HH:mm} do {to:HH:mm} časova")
                : L($"od {Day(from)} u {from:HH:mm} do {Day(to)} u {to:HH:mm} časova");
        }
    }

    private static string Day(DateTime t) => $"{t.ToString("dddd", Lang.Culture)}, {ShowDay(t)}";

    /// <summary>For the website and the media: who, when, where. No names of private persons.</summary>
    public IReadOnlyList<string> Text()
    {
        var lines = new List<string> { L($"Zbog planiranih radova na elektrodistributivnoj mreži, {When}, bez napajanja električnom energijom biće:") };
        lines.AddRange(Dark.Select(p => $"{p.Text}."));
        if (Brief.Count > 0)
        {
            lines.Add(L("Kratki prekidi napajanja, dok se napajanje prebacuje na drugi pravac, mogući su na početku i na kraju radova u:"));
            lines.AddRange(Brief.Select(p => $"{p.Text}."));
        }
        lines.Add(L("Ako se radovi završe ranije, napajanje će biti vraćeno bez posebne najave. Molimo potrošače za razumevanje."));
        return lines;
    }

    public int CustomersDark => Dark.Sum(p => p.Customers);
    public int CustomersBrief => Brief.Sum(p => p.Customers);

    public string Title => L($"Najava isključenja, nalog {Order.Id}");

    public byte[] Word()
    {
        var word = new WordDocument().Title(L("Najava planiranog isključenja"), L($"{Network}, nalog {Order.Id}, {Order.Element}"));
        if (!Real) word.Paragraph(L($"{ModeName.ToUpperInvariant()}: najava se ne odnosi na stvarnu mrežu."));
        if (!Final) word.Paragraph(L("Program isključenja još nije odobren. Najava može da se promeni."));
        word.Heading(L("Tekst za sajt i medije"));
        foreach (var line in Text()) word.Paragraph(line);
        word.Heading(L("Stanice bez napona")).Table([L("Stanica"), L("Naziv"), L("Naselje"), L("Potrošača"), L("Kako")],
            Dark.SelectMany(p => p.Stations.Select(s => new[] { s.Id, s.Name, p.Place, s.Customers.ToString("N0"), L("ceo rad") }))
                .Concat(Brief.SelectMany(p => p.Stations.Select(s => new[] { s.Id, s.Name, p.Place, s.Customers.ToString("N0"), L("kratak prekid") }))), 2, 3, 4, 2, 2);
        if (Customers.Count > 0)
            word.Heading(L("Važni potrošači, obavestiti posebno")).Table([L("Naziv"), L("Vrsta"), L("Stanica"), L("Kontakt"), L("Kako")],
                Customers.Select(c => new[] { c.Customer.Name, c.Customer.Kind.Text(), c.Station.Id, c.Customer.Contact == "" ? "—" : c.Customer.Contact, c.Brief ? L("kratak prekid") : L("ceo rad") }), 4, 3, 2, 3, 2);
        if (Unknown.Count > 0)
            word.Paragraph(L($"Bez upisanog područja, pa su u tekstu navedene po stanici: {string.Join(", ", Unknown.Select(s => s.Id))}."));
        return word.Paragraph(L($"Napravio sistem Ethernal Smart Grid {ShowDayTime(Made)} iz programa isključenja. Bez napona: {CustomersDark:N0} potrošača")
            + (CustomersBrief > 0 ? L($", kratak prekid: {CustomersBrief:N0}.") : ".")).Save();
    }

    public string FileName => $"Najava isključenja - nalog {Order.Id}.docx";
}
