using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>
/// The energy of one day, from the history the system records: for each feeder what went in at its head and what its cables
/// lost; the row with an empty feeder is the whole network. Days are closed once, after they end, so that a month is a sum.
/// </summary>
public sealed class EnergyDayRow
{
    /// <summary>See <see cref="EngineState.HistoryKey"/>.</summary>
    public string Key { get; set; } = "";
    public DateOnly Day { get; set; }
    /// <summary>Empty for the whole network.</summary>
    public string Feeder { get; set; } = "";
    /// <summary>At the head of the feeder; for the network, from the substations.</summary>
    public double InKwh { get; set; }
    /// <summary>Of the plants in the network; only in the row of the network.</summary>
    public double PvKwh { get; set; }
    /// <summary>In the cables and lines of the medium voltage, from the calculation.</summary>
    public double LossKwh { get; set; }
    /// <summary>Hours the system recorded.</summary>
    public double Hours { get; set; }
}

/// <param name="InKwh">From the substations and the plants in the network.</param>
/// <param name="MeteredKwh">What the meters of the customers say.</param>
/// <param name="TechnicalKwh">In the cables and lines of the medium voltage, from the calculation.</param>
/// <param name="OtherTechnicalKwh">In the transformers and the low voltage network, by the share given: they are not calculated.</param>
/// <param name="Coverage">Share of the hours of the period that the system recorded. Energies are scaled to the whole period.</param>
/// <param name="Complete">Every station with metering points has readings.</param>
public sealed record EnergyLine(string Name, double InKwh, double PvKwh, double MeteredKwh, double TechnicalKwh, double OtherTechnicalKwh, double Coverage, bool Complete)
{
    public double LossKwh => InKwh - MeteredKwh;
    public double NonTechnicalKwh => LossKwh - TechnicalKwh - OtherTechnicalKwh;
    public double Percent(double kwh) => InKwh > 0 ? kwh / InKwh * 100 : 0;
}

/// <param name="Months">The last twelve months of the network, the oldest first.</param>
/// <param name="Feeders">Of the chosen month.</param>
public sealed record EnergyBalanceView(DateTime Month, double OtherPercent, bool Probe, IReadOnlyList<(DateTime Month, EnergyLine Line)> Months, EnergyLine Network, IReadOnlyList<EnergyLine> Feeders);

public static class EnergyBalance
{
    /// <summary>Days closed in one go, so that the first run after a long pause does not take long.</summary>
    public const int DaysAtOnce = 62;
    /// <summary>A month counts as measured from this share of its hours.</summary>
    public const double EnoughHours = 0.95;
    /// <summary>
    /// Technical losses in distribution transformers and the low voltage network, in percent of what goes in. They are not calculated;
    /// this is an assumption that the utility should replace with its own figure.
    /// </summary>
    public const double OtherPercent = 4;

    /// <summary>Closes the days that ended and have not been closed yet.</summary>
    /// <returns>Days closed.</returns>
    public static async Task<int> CloseDaysAsync(DmsDb db, GridEngine engine)
    {
        var key = MeterReadings.HistoryKey(engine);
        var today = DateOnly.FromDateTime(engine.Snapshot.Time);
        var last = await db.EnergyDays.Where(d => d.Key == key && d.Feeder == "").MaxAsync(d => (DateOnly?)d.Day);
        DateOnly start;
        if (last is { } closed) start = closed.AddDays(1);
        else if (await db.History.Where(h => h.ModelFingerprint == key).MinAsync(h => (DateTime?)h.Time) is { } first) start = DateOnly.FromDateTime(first);
        else return 0;
        var feeders = engine.Model.Feeders;
        var count = 0;
        for (var day = start; day < today && count < DaysAtOnce; day = day.AddDays(1), count++)
        {
            var (from, to) = (day.ToDateTime(default), day.AddDays(1).ToDateTime(default));
            var points = await db.History.AsNoTracking().Where(h => h.ModelFingerprint == key && h.Time >= from && h.Time < to).OrderBy(h => h.Time)
                .Select(h => new { h.Time, h.SupplyKw, h.PvKw, h.LossesKw, h.FeederKw, h.FeederLossesKw }).ToListAsync();
            var (inKwh, lossKwh) = (new double[feeders.Count], new double[feeders.Count]);
            var (supply, pv, losses, hours) = (0.0, 0.0, 0.0, 0.0);
            for (var i = 0; i < points.Count; i++)
            {
                var p = points[i];
                var step = Math.Min(1, ((i + 1 < points.Count ? points[i + 1].Time : to) - p.Time).TotalHours);
                (supply, pv, losses, hours) = (supply + p.SupplyKw * step, pv + p.PvKw * step, losses + p.LossesKw * step, hours + step);
                // Points from before the losses of feeders were kept: the losses of the network, shared by the square of the power.
                var squares = p.FeederKw.Sum(kw => kw * kw);
                for (var f = 0; f < feeders.Count && f < p.FeederKw.Length; f++)
                {
                    inKwh[f] += p.FeederKw[f] * step;
                    lossKwh[f] += (f < p.FeederLossesKw.Length ? p.FeederLossesKw[f] : squares > 0 ? p.LossesKw * p.FeederKw[f] * p.FeederKw[f] / squares : 0) * step;
                }
            }
            db.EnergyDays.Add(new() { Key = key, Day = day, Feeder = "", InKwh = supply, PvKwh = pv, LossKwh = losses, Hours = hours });
            for (var f = 0; f < feeders.Count; f++)
                if (hours > 0) db.EnergyDays.Add(new() { Key = key, Day = day, Feeder = feeders[f].Id, InKwh = inKwh[f], LossKwh = lossKwh[f], Hours = hours });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        return count;
    }

    public static async Task<EnergyBalanceView> ViewAsync(DmsDb db, GridEngine engine, DateTime month, double otherPercent)
    {
        await CloseDaysAsync(db, engine);
        var key = MeterReadings.HistoryKey(engine);
        var now = engine.Snapshot.Time;
        var probe = engine.Scope != "live";
        month = new(month.Year, month.Month, 1);
        var first = month.AddMonths(-11);
        var (from, to) = (DateOnly.FromDateTime(first), DateOnly.FromDateTime(month.AddMonths(1)));
        var days = await db.EnergyDays.AsNoTracking().Where(d => d.Key == key && d.Day >= from && d.Day < to).ToListAsync();
        // Only whole days are compared, so that what came in and what was metered belong to the same hours.
        var full = days.Where(d => d.Feeder == "" && d.Hours >= FullDay).Select(d => d.Day).ToHashSet();
        days = [.. days.Where(d => full.Contains(d.Day))];
        // Real reads come first; probes only fill a simulation that has none.
        var (start, end) = (first, month.AddMonths(1));
        var useProbe = probe && !await db.StationEnergy.AnyAsync(e => e.Hour >= start && e.Hour < end && !e.Probe);
        var metered = new Dictionary<DateTime, Dictionary<string, double>>();
        foreach (var (a, b) in Ranges(full))
        {
            var (fa, fb) = (a.ToDateTime(default), b.ToDateTime(default));
            var rows = await db.StationEnergy.AsNoTracking().Where(e => e.Hour >= fa && e.Hour < fb && e.Probe == useProbe)
                .GroupBy(e => e.Station).Select(g => new { Station = g.Key, Kwh = g.Sum(e => e.Kwh) }).ToListAsync();
            var m = new DateTime(a.Year, a.Month, 1);
            if (!metered.TryGetValue(m, out var into)) metered[m] = into = new(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows) into[r.Station] = into.GetValueOrDefault(r.Station) + r.Kwh;
        }
        IReadOnlyDictionary<string, double> Metered(DateTime m) => metered.TryGetValue(m, out var x) ? x : new Dictionary<string, double>();
        var points = await db.MeteringPoints.GroupBy(p => p.Station).Select(g => g.Key).ToListAsync();
        var model = engine.Model;
        var topology = Topology.Trace(model, model.NormalState());
        var feederOf = model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Id, b => topology.NodeFeeder[b.Index] is >= 0 and var f ? model.Feeders[f].Id : "", StringComparer.OrdinalIgnoreCase);

        double Hours(DateTime m) => ((m.AddMonths(1) < now ? m.AddMonths(1) : now) - m).TotalHours;
        EnergyLine Line(string name, IEnumerable<EnergyDayRow> rows, double meteredKwh, double hoursInPeriod, bool complete)
        {
            var list = rows.ToList();
            var coverage = hoursInPeriod > 0 ? Math.Min(1, list.Sum(r => r.Hours) / hoursInPeriod) : 0;
            var (inKwh, pv) = (list.Sum(r => r.InKwh), list.Sum(r => r.PvKwh));
            var total = inKwh + pv;
            return new(name, total, pv, meteredKwh, list.Sum(r => r.LossKwh), total * otherPercent / 100, coverage, complete);
        }

        var months = new List<(DateTime, EnergyLine)>();
        for (var m = first; m <= month; m = m.AddMonths(1))
        {
            var (mFrom, mTo) = (DateOnly.FromDateTime(m), DateOnly.FromDateTime(m.AddMonths(1)));
            var read = Metered(m);
            months.Add((m, Line(m.ToString("MMMM yyyy.", Culture), days.Where(d => d.Feeder == "" && d.Day >= mFrom && d.Day < mTo), read.Values.Sum(),
                Hours(m), points.All(p => read.GetValueOrDefault(p) > 0))));
        }

        var (mStart, mEnd) = (DateOnly.FromDateTime(month), DateOnly.FromDateTime(month.AddMonths(1)));
        var inMonth = days.Where(d => d.Day >= mStart && d.Day < mEnd).ToList();
        var chosen = Metered(month);
        var byFeeder = chosen.GroupBy(e => feederOf.GetValueOrDefault(e.Key, "")).ToDictionary(g => g.Key, g => g.Sum(e => e.Value));
        var feeders = model.Feeders.Select(f => Line(f.Id, inMonth.Where(d => d.Feeder == f.Id), byFeeder.GetValueOrDefault(f.Id), Hours(month),
                points.Where(p => feederOf.GetValueOrDefault(p) == f.Id).All(p => chosen.GetValueOrDefault(p) > 0)))
            .Where(l => l.InKwh > 0).OrderByDescending(l => l.Complete).ThenByDescending(l => l.Percent(l.NonTechnicalKwh)).ToList();
        return new(month, otherPercent, useProbe && metered.Values.Any(m => m.Count > 0), months, months[^1].Item2, feeders);
    }

    /// <summary>Hours a day must have been recorded to be compared with the meters.</summary>
    public const double FullDay = 23;

    /// <summary>Runs of consecutive days, each within one month; the end is the day after.</summary>
    private static IEnumerable<(DateOnly From, DateOnly To)> Ranges(IEnumerable<DateOnly> days)
    {
        DateOnly? from = null, last = null;
        foreach (var d in days.Order())
        {
            if (from is { } f && last is { } l && (d != l.AddDays(1) || d.Month != f.Month)) { yield return (f, l.AddDays(1)); from = null; }
            from ??= d;
            last = d;
        }
        if (from is { } a && last is { } b) yield return (a, b.AddDays(1));
    }

    public static CultureInfo Culture => Lang.Culture;

    private static string Mwh(double kwh) => (kwh / 1000).ToString("N1", Culture);
    private static string Pct(EnergyLine l, double kwh) => l.Percent(kwh).ToString("0.0", Culture);

    public static byte[] Excel(EnergyBalanceView v, string network) => ExcelTables.Export(
        new("Po mesecima", ["Mesec", "Ulaz MWh", "Od toga elektrane MWh", "Izmereno kod potrošača MWh", "Gubici MWh", "Gubici %", "Tehnički SN MWh", "Tehnički transformatori i NN MWh", "Netehnički MWh", "Netehnički %", "Pokriveno sati %", "Očitavanja potpuna"],
            v.Months.Select(m => new object?[] { m.Line.Name, m.Line.InKwh / 1000, m.Line.PvKwh / 1000, m.Line.MeteredKwh / 1000, m.Line.LossKwh / 1000, m.Line.Percent(m.Line.LossKwh),
                m.Line.TechnicalKwh / 1000, m.Line.OtherTechnicalKwh / 1000, m.Line.NonTechnicalKwh / 1000, m.Line.Percent(m.Line.NonTechnicalKwh), m.Line.Coverage * 100, m.Line.Complete ? L("da") : L("ne") })),
        new($"Izvodi {v.Month:MM.yyyy}", ["Izvod", "Ulaz MWh", "Izmereno MWh", "Gubici MWh", "Gubici %", "Tehnički SN MWh", "Tehnički transformatori i NN MWh", "Netehnički MWh", "Netehnički %", "Očitavanja potpuna"],
            v.Feeders.Select(f => new object?[] { f.Name, f.InKwh / 1000, f.MeteredKwh / 1000, f.LossKwh / 1000, f.Percent(f.LossKwh), f.TechnicalKwh / 1000, f.OtherTechnicalKwh / 1000,
                f.NonTechnicalKwh / 1000, f.Percent(f.NonTechnicalKwh), f.Complete ? L("da") : L("ne") })),
        new("Napomene", ["Napomena"], Notes(v, network).Select(n => new object?[] { n })));

    public static byte[] Word(EnergyBalanceView v, string network)
    {
        var n = v.Network;
        var document = new WordDocument()
            .Title(L("Gubici električne energije u distributivnoj mreži"), $"{network}, {v.Month.ToString("MMMM yyyy.", Culture)}")
            .Paragraph(L($"U mrežu je ušlo {Mwh(n.InKwh)} MWh, od toga {Mwh(n.PvKwh)} MWh iz elektrana u mreži. Kod potrošača je izmereno {Mwh(n.MeteredKwh)} MWh. Gubici su {Mwh(n.LossKwh)} MWh ({Pct(n, n.LossKwh)}%): tehnički u mreži srednjeg napona {Mwh(n.TechnicalKwh)} MWh ({Pct(n, n.TechnicalKwh)}%), tehnički u transformatorima i mreži niskog napona {Mwh(n.OtherTechnicalKwh)} MWh ({Pct(n, n.OtherTechnicalKwh)}%), netehnički {Mwh(n.NonTechnicalKwh)} MWh ({Pct(n, n.NonTechnicalKwh)}%)."))
            .Heading(L("Poslednjih 12 meseci"))
            .Table([L("Mesec"), L("Ulaz MWh"), L("Izmereno MWh"), L("Gubici %"), L("Tehnički SN %"), L("Tehnički TR i NN %"), L("Netehnički %"), L("Pokriveno")],
                v.Months.Select(m => new[] { m.Line.Name, Mwh(m.Line.InKwh), Mwh(m.Line.MeteredKwh), Pct(m.Line, m.Line.LossKwh), Pct(m.Line, m.Line.TechnicalKwh),
                    Pct(m.Line, m.Line.OtherTechnicalKwh), Pct(m.Line, m.Line.NonTechnicalKwh), $"{m.Line.Coverage * 100:0}%{(m.Line.Complete ? "" : L(", očitavanja nepotpuna"))}" }),
                18, 12, 12, 10, 12, 12, 12, 12)
            .Heading(L($"Izvodi, {v.Month.ToString("MMMM yyyy.", Culture)}"));
        if (v.Feeders.Count == 0) document.Paragraph(L("Za ovaj mesec nema zabeleženih podataka po izvodima."));
        else document.Table([L("Izvod"), L("Ulaz MWh"), L("Izmereno MWh"), L("Gubici %"), L("Tehnički SN %"), L("Netehnički %"), L("Očitavanja")],
            v.Feeders.Select(f => new[] { f.Name, Mwh(f.InKwh), Mwh(f.MeteredKwh), Pct(f, f.LossKwh), Pct(f, f.TechnicalKwh), Pct(f, f.NonTechnicalKwh), f.Complete ? L("potpuna") : L("nepotpuna") }),
            20, 14, 14, 12, 12, 14, 14);
        return document.Heading(L("Kako je računato")).List(Notes(v, network)).Save();
    }

    public static IEnumerable<string> Notes(EnergyBalanceView v, string network)
    {
        yield return L($"Mreža: {network}. Ulaz je energija iz napojnih stanica i iz elektrana u mreži, iz podataka koje sistem beleži svakih 5 minuta.");
        yield return L($"Porede se samo dani koje je sistem zabeležio skoro ceo (bar {FullDay:0} sata): ulaz i izmereno su za iste dane. Uz svaki mesec je koliki deo sati je tako pokriven.");
        yield return L("Izmereno je ono što javljaju brojila potrošača. Izvod sa stanicom koja ima merna mesta, a nema očitavanja, označen je kao nepotpun: njegovi netehnički gubici nisu pouzdani.");
        yield return L("Tehnički gubici u mreži srednjeg napona su iz proračuna tokova snaga, za svaki kabl i vod po struji koja je tekla.");
        yield return L($"Tehnički gubici u transformatorima 10/0,4 kV i mreži niskog napona se ne računaju: uzeto je {v.OtherPercent.ToString("0.#", Culture)}% ulaza. To je pretpostavka koju treba zameniti sopstvenom procenom.");
        yield return L("Netehnički gubici su ostatak: ulaz minus izmereno minus tehnički gubici. U njima su i greške merenja i neusklađenost perioda očitavanja.");
        if (v.Probe) yield return L("Očitavanja su probna, napravljena u simulaciji.");
    }
}

/// <summary>Closes the days of energy each hour, so that the page does not have to.</summary>
public sealed class EnergyWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<EnergyWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                await EnergyBalance.CloseDaysAsync(db, host.Current);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Days of energy could not be closed");
            }
        }
    }
}

/// <summary>For pages and files.</summary>
public sealed class EnergyBalanceDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<EnergyBalanceView?> ViewAsync(DateTime month, double otherPercent)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await EnergyBalance.ViewAsync(db, engine, month, Math.Clamp(otherPercent, 0, 30));
    }

    public string Network => SampleGrid.Shown(host.World.Network.Name);
}
