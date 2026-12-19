using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Expected weather for six hours of the area, from a forecast service or typed in. Grid time.</summary>
public sealed class WeatherRow
{
    public DateTime From { get; set; }
    /// <summary>Made up for a simulation; real work never sees it.</summary>
    public bool Probe { get; set; }
    public DateTime To { get; set; }
    public double GustKmh { get; set; }
    public double Celsius { get; set; }
    public double IceMm { get; set; }
    public double SnowCm { get; set; }
    public bool Lightning { get; set; }
    /// <summary>See <see cref="WeatherWindow.CloudPercent"/>.</summary>
    public double? CloudPercent { get; set; }
    /// <summary>A person or the name of the system that sent it.</summary>
    public string Source { get; set; } = "";
    /// <summary>UTC.</summary>
    public DateTime EnteredAt { get; set; }

    public WeatherWindow ToWindow() => new(From, To, GustKmh, Celsius, IceMm, SnowCm, Lightning, CloudPercent);
}

/// <param name="Weather">The six-hour periods of the next two days, with what is known of them.</param>
public sealed record RiskView(RiskResult Result, IReadOnlyList<WeatherRow> Weather, bool Probe, int Overhead, int Assessed, int History, DateTime? WeatherAt, string? WeatherFrom)
{
    /// <summary>Crews and spare parts for the faults expected; see <see cref="StockBook.Ready"/>.</summary>
    public StockReadiness? Ready { get; init; }
    /// <summary>Proposed to be on standby: as many active crews as will be busy at once at the worst time.</summary>
    public IReadOnlyList<string> Standby { get; init; } = [];
}

/// <summary>The weather and the condition of the equipment together: where the next faults are likely.</summary>
public static class FaultRisks
{
    public static readonly TimeSpan Horizon = TimeSpan.FromHours(48), Period = TimeSpan.FromHours(6);
    public const int KeptDays = 30;

    public static DateTime Start(DateTime now) => now.Date.AddHours(Math.Floor(now.Hour / 6.0) * 6);

    public static string? Check(WeatherWindow w) =>
        w.To <= w.From || w.Hours > 24 ? L("period mora biti od nekoliko sati do jednog dana")
        : w.GustKmh is < 0 or > 250 || !double.IsFinite(w.GustKmh) ? L("udari vetra moraju biti od 0 do 250 km/h")
        : w.Celsius is < -40 or > 50 || !double.IsFinite(w.Celsius) ? L("temperatura mora biti od −40 do 50 °C")
        : w.IceMm is < 0 or > 100 || !double.IsFinite(w.IceMm) ? L("led mora biti od 0 do 100 mm")
        : w.SnowCm is < 0 or > 300 || !double.IsFinite(w.SnowCm) ? L("sneg mora biti od 0 do 300 cm")
        : w.CloudPercent is { } c && (c is < 0 or > 100 || !double.IsFinite(c)) ? L("oblačnost mora biti od 0 do 100%")
        : null;

    /// <summary>Replaces what is known of the same periods. Old periods go after a month.</summary>
    public static async Task SaveAsync(DmsDb db, IReadOnlyList<WeatherWindow> windows, bool probe, string source)
    {
        var starts = windows.Select(w => w.From).ToList();
        await db.Weather.Where(w => w.Probe == probe && starts.Contains(w.From)).ExecuteDeleteAsync();
        var old = DateTime.Now.AddDays(-KeptDays);
        if (windows.Count > 0 && windows.Min(w => w.From) is var first && first > old) await db.Weather.Where(w => w.To < first.AddDays(-KeptDays)).ExecuteDeleteAsync();
        db.Weather.AddRange(windows.Select(w => new WeatherRow
        {
            From = w.From, To = w.To, Probe = probe, GustKmh = w.GustKmh, Celsius = w.Celsius, IceMm = w.IceMm, SnowCm = w.SnowCm, Lightning = w.Lightning,
            CloudPercent = w.CloudPercent, Source = source, EnteredAt = DateTime.UtcNow,
        }));
        await db.SaveChangesAsync();
    }

    /// <summary>The forecast that counts for the engine: real ones first, probes only in a simulation that has none.</summary>
    public static async Task<List<WeatherRow>> ForecastAsync(DmsDb db, GridEngine engine, DateTime from, DateTime to)
    {
        var probe = engine.Scope != "live";
        var rows = await db.Weather.AsNoTracking().Where(w => w.To > from && w.From < to && (probe || !w.Probe)).OrderBy(w => w.From).ToListAsync();
        return rows.Any(r => !r.Probe) ? [.. rows.Where(r => !r.Probe)] : rows;
    }

    /// <summary>Gives the engine the clouds of the forecast from the last period on.</summary>
    public static async Task ShareSkyAsync(DmsDb db, GridEngine engine)
    {
        var from = Start(engine.Snapshot.Time);
        engine.SetSky([.. (await ForecastAsync(db, engine, from.AddHours(-6), from + Horizon + Horizon)).Select(r => r.ToWindow())]);
    }

    public static async Task<RiskView> ViewAsync(DmsDb db, GridEngine engine, IReadOnlyDictionary<string, double> history, AssetBook book, RiskOptions options)
    {
        var now = engine.Snapshot.Time;
        var from = Start(now);
        var to = from + Horizon;
        var rows = await ForecastAsync(db, engine, from, to);
        var facts = Facts(engine.Model, book, history);
        var result = await Task.Run(() => FaultRiskStudy.Run(engine.Model, facts, [.. rows.Select(r => r.ToWindow())], options, from, Horizon));
        var latest = rows.MaxBy(r => r.EnteredAt);
        return new(result, rows, rows.Count > 0 && rows.All(r => r.Probe), facts.Count(f => f.Value.Overhead), facts.Count(f => f.Value.Health is not null),
            history.Count, latest?.EnteredAt.ToLocalTime(), latest?.Source);
    }

    /// <summary>
    /// What the equipment says of each section: overhead when an overhead line is entered for it or its type says so, the health
    /// index of the worst piece, and the own faults a year.
    /// </summary>
    public static Dictionary<string, SectionFacts> Facts(GridModel model, AssetBook book, IReadOnlyDictionary<string, double> history)
    {
        var bySection = book.Assets.Where(a => a.Asset.Kind is AssetKind.Cable or AssetKind.OverheadLine).ToLookup(a => a.Asset.Element, StringComparer.OrdinalIgnoreCase);
        var facts = new Dictionary<string, SectionFacts>(StringComparer.OrdinalIgnoreCase);
        foreach (var b in model.Branches.Where(b => !b.Coupler))
        {
            var assets = bySection[b.Id].ToList();
            var overhead = assets.Any(a => a.Asset.Kind == AssetKind.OverheadLine) || assets.Count == 0 && LooksOverhead(b.Cable.Name);
            var health = assets.Select(a => a.Assessment.Health?.Index).Where(h => h is not null).Min();
            facts[b.Id] = new(overhead, health, history.TryGetValue(b.Id, out var rate) ? rate : null);
        }
        return facts;
    }

    /// <summary>Usual names of conductors of overhead lines in the region.</summary>
    public static bool LooksOverhead(string cable)
    {
        var name = cable.ToUpperInvariant().Replace(" ", "");
        return name.Contains("AL/Č") || name.Contains("ALČ") || name.Contains("AL/C") || name.Contains("ACSR") || name.Contains("NADZEM") || name.Contains("SKS") || name.Contains("X00");
    }

    /// <summary>A storm that comes in the evening and lasts through the night, for a simulation.</summary>
    public static IReadOnlyList<WeatherWindow> Probe(DateTime now)
    {
        var from = Start(now);
        double[] gusts = [30, 55, 85, 95, 60, 35, 25, 20];
        double[] celsius = [6, 4, 2, 1, 0, 1, 3, 5];
        double[] clouds = [40, 75, 95, 100, 100, 85, 60, 35];
        return [.. Enumerable.Range(0, 8).Select(i => new WeatherWindow(from + i * Period, from + (i + 1) * Period, gusts[i], celsius[i],
            IceMm: i is 3 or 4 ? 6 : 0, SnowCm: i == 4 ? 12 : 0, Lightning: i is 2 or 3, CloudPercent: clouds[i]))];
    }
}

/// <summary>For pages.</summary>
public sealed class RiskDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory, OutageReports outages, AssetReports assets)
{
    public async Task<RiskView?> ViewAsync(RiskOptions options)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var today = AssetReports.Today(engine);
        var (from, to) = (today.AddYears(-AssetRules.FailureYears).ToDateTime(default), today.AddDays(1).ToDateTime(default));
        var report = await outages.ComputeAsync(engine.Scope, engine.Model.TotalCustomers, from, to, engine.Snapshot.Time);
        var history = report.Outages.Where(AssetReports.IsOwnFailure).Where(o => o.Section is not null && engine.Model.Branches.Any(b => b.Id == o.Section))
            .GroupBy(o => o.Section!).ToDictionary(g => g.Key, g => g.Count() / (double)AssetRules.FailureYears);
        var book = await assets.ReadSharedAsync(engine);
        await using var db = await factory.CreateDbContextAsync();
        if (await FaultRisks.ViewAsync(db, engine, history, book, options) is not { } view) return null;
        await FaultRisks.ShareSkyAsync(db, engine);
        var crews = await db.Crews.AsNoTracking().Where(c => c.Active).OrderBy(c => c.Name).Select(c => c.Name).ToListAsync();
        var items = await db.StockItems.AsNoTracking().ToListAsync();
        var ready = StockBook.Ready(view.Result, items, crews.Count);
        return view with { Ready = ready, Standby = [.. crews.Take(ready.Crews)] };
    }

    public async Task<CommandResult> SaveAsync(IReadOnlyList<WeatherWindow> windows)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Prognozu upisuje dispečer ili administrator."));
        foreach (var w in windows)
            if (FaultRisks.Check(w) is { } wrong) return new(false, $"{ShowShortTime(w.From)}: {wrong}.");
        await using var db = await factory.CreateDbContextAsync();
        // What a person enters is a forecast, also in a simulation; only the probe storm is made up.
        await FaultRisks.SaveAsync(db, windows, false, user.UserName!);
        host.Audit(user.UserName!, L($"Upisana prognoza vremena za {windows.Count} perioda od {ShowShortTime(windows.Min(w => w.From))}"));
        await FaultRisks.ShareSkyAsync(db, engine);
        return new(true, L("Prognoza je upisana."));
    }

    public async Task<CommandResult> ProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Probnu prognozu pravi dispečer ili administrator."));
        if (engine.Scope == "live") return new(false, L("Probna prognoza postoji samo u simulaciji."));
        await using var db = await factory.CreateDbContextAsync();
        await FaultRisks.SaveAsync(db, FaultRisks.Probe(engine.Snapshot.Time), true, L("probno nevreme"));
        await FaultRisks.ShareSkyAsync(db, engine);
        host.Audit(user.UserName!, L("Napravljena probna prognoza nevremena (simulacija)"));
        return new(true, L("Napravljena je probna prognoza: nevreme sa jakim vetrom, grmljavinom i ledom tokom noći."));
    }

    public async Task<CommandResult> ClearProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Probnu prognozu briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.Weather.Where(w => w.Probe).ExecuteDeleteAsync();
        await FaultRisks.ShareSkyAsync(db, engine);
        host.Audit(user.UserName!, L("Obrisana probna prognoza vremena"));
        return new(true, count == 0 ? L("Probne prognoze nije bilo.") : L("Probna prognoza je obrisana."));
    }
}

/// <summary>Keeps the clouds of the forecast in the engine, also when the forecast comes by the interface or the engine is replaced.</summary>
public sealed class SkyWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<SkyWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                await FaultRisks.ShareSkyAsync(db, host.Current);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The forecast clouds could not be read");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
