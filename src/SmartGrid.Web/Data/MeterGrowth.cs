using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>A metering point whose use went up at once and stayed up.</summary>
/// <param name="Relative">Without what the whole station went up by.</param>
public sealed record MeterGrowth(string Number, Bus Station, double BeforeKwh, double RecentKwh, double Relative)
{
    /// <summary>A new charger, heat pump or workshop takes at least so much more a day, and at least so many times more.</summary>
    public const double LeastKwh = 15, LeastTimes = 2;
    public double More => RecentKwh - BeforeKwh;

    /// <summary>By itself, whatever the rest of the station did.</summary>
    public static bool Jumped(double before, double recent) => recent - before >= LeastKwh && recent >= LeastTimes * before;

    public static bool Is(double before, double recent, double relative) => recent - before >= LeastKwh && (relative >= LeastTimes || before < 1);
}

/// <summary>New large loads that nobody asked to connect. They overload the low-voltage network first, and the plans know nothing about them.</summary>
public static class MeterGrowths
{
    public static string Title(IReadOnlyList<MeterGrowth> g) => L($"Pitaj šta je priključeno kod {g[0].Station.Id}, potrošnja je naglo porasla. Mernih mesta: {g.Count}");

    /// <param name="requests">Requests for a connection at this station in the last year.</param>
    public static IReadOnlyList<string> Why(IReadOnlyList<MeterGrowth> g, int requests) =>
    [
        .. g.Take(5).Select(m => L($"{m.Number}: ranije {m.BeforeKwh:0.0} kWh na dan, sada {m.RecentKwh:0.0}.")),
        requests == 0 ? L("Za ovu stanicu za godinu dana nema nijednog zahteva za priključenje.") : L($"Zahteva za priključenje na ovoj stanici za godinu dana: {requests}. Proveri da li su to ta merna mesta."),
    ];

    public static string Advice => L("To može da bude punjač, toplotna pumpa, radionica ili samo grejanje na struju. Ako je nov uređaj, treba zahtev, da proračuni znaju za njega.");

    public static OrderInput Draft(IReadOnlyList<MeterGrowth> g, int requests) => new()
    {
        Kind = OrderKind.Inspection, Priority = OrderPriority.Normal, Element = g[0].Station.Id, Title = OutageDesk.Clip(L($"Nagli porast potrošnje, {g[0].Station.Id}"), 200),
        Description = OutageDesk.Clip($"{string.Join(" ", Why(g, requests))} {Advice}", 2000),
    };
}
