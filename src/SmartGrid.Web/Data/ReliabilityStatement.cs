using System.Globalization;
using SmartGrid.Core;
using SmartGrid.Import;

namespace SmartGrid.Web.Data;

/// <summary>One figure of the period next to the same figure of the period before.</summary>
public sealed record Indicator(string Name, string Unit, double Now, double Before, string Format)
{
    public string NowText => Text(Now);
    public string BeforeText => Text(Before);
    /// <summary>Empty when there is nothing to compare with.</summary>
    public string Change => Before == 0 ? (Now == 0 ? "bez promene" : "") : $"{(Now - Before) / Before:+0%;-0%;0%}";
    /// <summary>For every one of these, less is better.</summary>
    public bool Worse => Now > Before;
    private string Text(double v) => v.ToString(Format, CultureInfo.CurrentCulture) + (Unit == "" ? "" : $" {Unit}");
}

/// <summary>
/// Reliability of supply in a period, for the regulator and the management: the figures, what they come from, and how
/// they changed since the period of the same length just before. It holds no personal data of customers.
/// </summary>
/// <param name="Before">The period of the same length that ends where this one begins.</param>
public sealed record ReliabilityStatement(OutageReport Report, OutageReport Before, string Network, OperatingMode Mode, string ModeName, DateTime Made, string MadeBy)
{
    public const int Largest = 10, Worst = 10;
    /// <summary>Ten years, the longest period one can ask for.</summary>
    public const int MaxDays = 3660;

    public DateTime From => Report.From;
    /// <summary>The last day of the period.</summary>
    public DateTime Until => Report.To.AddDays(-1);
    public bool Real => Mode == OperatingMode.Live;

    public string Title => $"Izveštaj o pouzdanosti napajanja";
    public string Period => $"{From:dd.MM.yyyy.} – {Until:dd.MM.yyyy.}";
    public string BeforePeriod => $"{Before.From:dd.MM.yyyy.} – {Before.To.AddDays(-1):dd.MM.yyyy.}";

    public static (DateTime From, DateTime To) PeriodBefore(DateTime from, DateTime to) => (from - (to - from), from);

    public IReadOnlyList<Indicator> Indicators()
    {
        var (now, before) = (Report.Total, Before.Total);
        return
        [
            new("SAIDI", "min", now.Saidi, before.Saidi, "0.00"),
            new("SAIFI", "", now.Saifi, before.Saifi, "0.000"),
            new("CAIDI", "min", now.Caidi, before.Caidi, "0.0"),
            new("MAIFI", "", now.Maifi, before.Maifi, "0.000"),
            new("Neisporučena energija", "kWh", now.EnergyNotSuppliedKwh, before.EnergyNotSuppliedKwh, "N0"),
            new("Dugih prekida", "", Sustained(Report), Sustained(Before), "N0"),
            new("Svih prekida", "", Report.Outages.Count, Before.Outages.Count, "N0"),
        ];
    }

    private static int Sustained(OutageReport r) => r.Outages.Count(o => OutageReports.IsSustained(o, r.Now));

    /// <summary>The outages that cost the customers the most minutes.</summary>
    public IReadOnlyList<OutageRow> LargestOutages() =>
        [.. Report.Outages.OrderByDescending(o => Report.Shares[o.Id].Figures.CustomerMinutes).ThenBy(o => o.Id).Take(Largest)];

    public IReadOnlyList<OutageGroup> WorstFeeders() => [.. Report.ByFeeder.Take(Worst)];

    public static string[] GroupHeader(string name) => [name, "Dugih prekida", "SAIDI (min)", "SAIFI", "CAIDI (min)", "MAIFI", "Neisporučeno (kWh)"];

    public static string[] GroupRow(OutageGroup g) =>
    [
        g.Name, g.Count.ToString("N0"), g.Figures.Saidi.ToString("0.00"), g.Figures.Saifi.ToString("0.000"),
        g.Figures.SustainedInterruptions == 0 ? "—" : g.Figures.Caidi.ToString("0.0"), g.Figures.Maifi.ToString("0.000"), g.Figures.EnergyNotSuppliedKwh.ToString("N0"),
    ];

    public static string[] OutageHeader => ["Prekid", "Početak", "Trajanje", "Uzrok", "Izvod", "Potrošača", "SAIDI (min)"];

    public string[] OutageRow(OutageRow o) =>
    [
        o.Id.ToString(), o.StartedAt.ToString("dd.MM.yyyy. HH:mm"), o.Duration(Report.Now).Text(), o.Cause.Text() + (o.ForceMajeure ? ", viša sila" : ""),
        o.Feeder == "" ? "—" : o.Feeder, o.Customers.ToString("N0"), Report.Shares[o.Id].Figures.Saidi.ToString("0.000"),
    ];

    public string Summary
    {
        get
        {
            var saidi = Indicators()[0];
            var trend = saidi.Change is "" or "bez promene" ? "" : $" To je {saidi.Change} u odnosu na prethodni period ({BeforePeriod}).";
            var running = Report.Outages.Count(o => o.EndedAt is null);
            return $"U periodu {Period} bilo je {Report.Outages.Count:N0} prekida, od toga {Sustained(Report):N0} dugih. Prosečan potrošač bio je bez napona "
                + $"{Report.Total.Saidi:0.00} min.{trend}" + (running > 0 ? $" {running:N0} prekida još traje i računa se do {Report.Now:dd.MM.yyyy. HH:mm}." : "");
        }
    }

    public string Footer =>
        $"Napravio sistem Smart Grid DMS {Made:dd.MM.yyyy. HH:mm} ({MadeBy}) za {Report.Total.TotalCustomers:N0} potrošača mreže {Network}. "
        + "Prekid do 3 minuta je kratak i ulazi samo u MAIFI. Prekid pripada periodu u kome je počeo. Potrošač bez napona i zbog kvara u niskom "
        + "naponu i zbog svoje stanice broji se jednom." + (Real ? "" : $" Režim rada: {ModeName}. Izveštaj se ne odnosi na stvarnu mrežu.");

    public byte[] Word()
    {
        var word = new WordDocument().Title(Title, $"{Network}, {Period}");
        if (!Real) word.Paragraph($"{ModeName.ToUpperInvariant()}: izveštaj se ne odnosi na stvarnu mrežu.");
        word.Paragraph(Summary);
        word.Heading("Pokazatelji").Table(["Pokazatelj", Period, BeforePeriod, "Promena"],
            Indicators().Select(i => new[] { i.Name, i.NowText, i.BeforeText, i.Change }), 3, 2, 2, 1);
        word.Heading("Po vrsti").Table(GroupHeader("Vrsta"), Report.ByKind.Select(GroupRow), 3, 1, 1, 1, 1, 1, 2);
        word.Heading("Po uzroku").Table(GroupHeader("Uzrok"), Report.ByCause.Select(GroupRow), 3, 1, 1, 1, 1, 1, 2);
        word.Heading($"Izvodi sa najvećim SAIDI (do {Worst})").Table(GroupHeader("Izvod"), WorstFeeders().Select(GroupRow), 3, 1, 1, 1, 1, 1, 2);
        if (Report.Outages.Count > 0)
            word.Heading($"Najveći prekidi (do {Largest})").Table(OutageHeader, LargestOutages().Select(OutageRow), 1, 3, 2, 3, 2, 2, 2);
        return word.Paragraph("Spisak svih prekida i stanica je u Excel izveštaju za isti period.").Paragraph(Footer).Save();
    }

    public string FileName => $"Pouzdanost {From:yyyy-MM-dd} do {Until:yyyy-MM-dd}.docx";
}
