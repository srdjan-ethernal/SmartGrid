using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Components.Grid;

namespace SmartGrid.Web.Data;

/// <summary>A moment of the outage: customers who lost and got back supply, and how many were without it after.</summary>
public sealed record CourseStep(DateTime Time, int Lost, int Restored, int Total);

/// <summary>An order that belongs to the outage, as the report names it.</summary>
public sealed record StatementOrder(int Id, string Title, string Status);

/// <summary>
/// The report about one outage for the regulator and the management: what happened, to how many customers, for how
/// long and why. It holds no personal data of customers. The page and the Word document show the same.
/// </summary>
/// <param name="Figures">What this outage adds to the reliability of the area.</param>
/// <param name="Repeated">Its customers who were already without supply because of another outage.</param>
/// <param name="Network">Name of the network or area.</param>
/// <param name="Mode">Name of the mode of work, for a report that does not come from the real network.</param>
public sealed record OutageStatement(OutageRow Outage, Reliability Figures, int Repeated, string Network, OperatingMode Mode, string ModeName,
    DateTime Now, DateTime Made, string MadeBy, int Calls, IReadOnlyList<StatementOrder> Orders, IReadOnlyList<ReplayEntry> Events)
{
    /// <summary>The journal is long in a big outage. The report keeps what matters most.</summary>
    public const int MaxEvents = 60;

    public IReadOnlyList<CourseStep> Course { get; } = CourseOf(Outage);

    public int Peak => Course.Count == 0 ? 0 : Course.Max(c => c.Total);
    public TimeSpan Duration => Outage.Duration(Now);
    public bool Real => Mode == OperatingMode.Live;

    public static IReadOnlyList<CourseStep> CourseOf(OutageRow o)
    {
        var total = 0;
        var steps = new List<CourseStep>();
        foreach (var time in o.Stations.Select(s => s.From).Concat(o.Stations.Where(s => s.To is not null).Select(s => s.To!.Value)).Distinct().Order())
        {
            var lost = o.Stations.Where(s => s.From == time).Sum(s => s.Customers);
            var restored = o.Stations.Where(s => s.To == time).Sum(s => s.Customers);
            total += lost - restored;
            steps.Add(new(time, lost, restored, total));
        }
        return steps;
    }

    public string Title => L($"Izveštaj o prekidu napajanja br. {Outage.Id}");

    public IReadOnlyList<(string Label, string Value)> Facts() =>
    [
        (L("Mreža"), Network),
        (L("Vrsta"), Outage.PlannedOrderId is { } planned ? L($"Planirani prekid (nalog {planned})") : Outage.Origin.Text()),
        (L("Uzrok"), Outage.Cause.Text() + (Outage.ForceMajeure ? L(", viša sila") : "")),
        (L("Izvod"), Empty(Outage.Feeder)),
        (L("Aparat koji je prekinuo napajanje"), Empty(Outage.Device)),
        (L("Mesto kvara"), Outage.Section is { } s ? L($"deonica {s}") : Outage.LowFeeder != "" ? L($"izvod 0,4 kV {Outage.LowFeeder}") : L("nije utvrđeno")),
        (L("Početak"), Time(Outage.StartedAt)),
        (L("Kraj"), Outage.EndedAt is { } end ? Time(end) : L($"traje (stanje u {Time(Now)})")),
        (L("Trajanje"), Duration.Text()),
        (L("Kvar otklonjen"), Outage.RepairedAt is { } at ? Time(at) : L("nije upisano")),
    ];

    public IReadOnlyList<(string Label, string Value)> Effects() =>
    [
        (L("Stanica bez napona"), Outage.Stations.Select(s => s.Station).Distinct().Count().ToString("N0")),
        (L("Potrošača bez napona"), Outage.Customers.ToString("N0") + (Repeated > 0 ? L($" (od toga {Repeated:N0} već u drugom prekidu)") : "")),
        (L("Najviše istovremeno"), Peak.ToString("N0")),
        (L("Dugih prekida (preko 3 min)"), Figures.SustainedInterruptions.ToString("N0")),
        (L("Kratkih prekida (do 3 min)"), Figures.MomentaryInterruptions.ToString("N0")),
        (L("Korisnik-minuta"), Figures.CustomerMinutes.ToString("N0")),
        (L("Doprinos SAIDI"), L($"{Figures.Saidi:0.000} min")),
        (L("Doprinos SAIFI"), Figures.Saifi.ToString("0.0000")),
        (L("CAIDI ovog prekida"), Figures.SustainedInterruptions == 0 ? "—" : L($"{Figures.Caidi:0.0} min")),
        (L("Neisporučena energija"), L($"{Outage.EnergyKwh:N0} kWh")),
        (L("Prijava potrošača"), Calls.ToString("N0")),
    ];

    public string Footer =>
        L($"Napravio sistem Ethernal Smart Grid {Time(Made)} ({MadeBy}) iz podataka o prekidu, dnevnika mreže i naloga. Pokazatelji su računati za {Figures.TotalCustomers:N0} potrošača mreže. Prekid do 3 minuta je kratak i ulazi samo u MAIFI.")
        + (Real ? "" : L($" Režim rada: {ModeName}. Izveštaj se ne odnosi na stvarnu mrežu."));

    public byte[] Word()
    {
        var word = new WordDocument().Title(Title, $"{Network}, {Time(Outage.StartedAt)}");
        if (!Real) word.Paragraph(L($"{ModeName.ToUpperInvariant()}: izveštaj se ne odnosi na stvarnu mrežu."));
        word.Heading(L("Podaci o prekidu")).Table([L("Podatak"), L("Vrednost")], Facts().Select(f => new[] { f.Label, f.Value }), 2, 3);
        if (Outage.Note != "") word.Paragraph(L($"Napomena: {Outage.Note}"));
        word.Heading(L("Posledice")).Table([L("Pokazatelj"), L("Vrednost")], Effects().Select(f => new[] { f.Label, f.Value }), 2, 3);
        word.Heading(L("Tok prekida")).Table([L("Vreme"), L("Ostalo bez napona"), L("Vraćeno"), L("Ukupno bez napona")],
            Course.Select(c => new[] { Time(c.Time), Count(c.Lost), Count(c.Restored), c.Total.ToString("N0") }), 3, 2, 2, 2);
        word.Heading(L("Stanice")).Table([L("Stanica"), L("Naziv"), L("Potrošača"), L("Od"), L("Do"), L("Trajanje")],
            Outage.Stations.OrderBy(s => s.From).ThenBy(s => s.Position).Select(s => new[]
            {
                s.Station, s.Name, s.Customers.ToString("N0"), Time(s.From), s.To is { } to ? Time(to) : L("traje"), ((s.To ?? Now) - s.From).Text(),
            }), 2, 4, 2, 3, 3, 2);
        if (Events.Count > 0)
            word.Heading(L("Događaji")).Table([L("Vreme"), L("Izvor"), L("Opis")], Events.Take(MaxEvents).Select(e => new[] { Time(e.Time), e.Source, e.Text }), 2, 2, 6);
        if (Orders.Count > 0) word.Heading(L("Nalozi")).List(Orders.Select(o => L($"Nalog {o.Id}: {o.Title} ({o.Status})")));
        return word.Paragraph(Footer).Save();
    }

    public string FileName => $"Prekid {Outage.Id} {Outage.StartedAt:yyyy-MM-dd}.docx";

    private static string Empty(string text) => text == "" ? "—" : text;
    private static string Count(int n) => n == 0 ? "" : n.ToString("N0");
    public static string Time(DateTime t) => t.ToString("dd.MM.yyyy. HH:mm:ss", CultureInfo.InvariantCulture);
}
