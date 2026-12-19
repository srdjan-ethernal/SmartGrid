using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>Samples of one week of a network: how many times the voltages of all stations were taken.</summary>
public sealed class VoltageWeekRow
{
    public long Id { get; set; }
    /// <summary>See <see cref="MeterReadings.HistoryKey"/>.</summary>
    public string Key { get; set; } = "";
    /// <summary>Monday of the week.</summary>
    public DateOnly Week { get; set; }
    public int Samples { get; set; }
    public int Stations { get; set; }
}

/// <summary>A station whose voltage left the band in a week. Stations that never did have no row.</summary>
public sealed class VoltageDeviationRow
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public DateOnly Week { get; set; }
    public string Station { get; set; } = "";
    /// <summary>Samples below 90% of the nominal voltage.</summary>
    public int Below { get; set; }
    /// <summary>Samples above 110%.</summary>
    public int Above { get; set; }
    /// <summary>Samples below 85% or above 110%: these may never happen.</summary>
    public int Severe { get; set; }
    public double MinPu { get; set; }
    public double MaxPu { get; set; }
}

/// <param name="Within">Part of the samples within ±10%, in percent.</param>
/// <param name="Long">Interruptions longer than three minutes in the week.</param>
/// <param name="Short">Interruptions up to three minutes.</param>
public sealed record StationQuality(string Station, string Name, string Feeder, int Samples, double Within, int Below, int Above, int Severe, double? MinPu, double? MaxPu,
    int Long, int Short, TimeSpan Without)
{
    public bool VoltageOk => Samples == 0 || Within >= VoltageQuality.WithinPercent && Severe == 0;
}

public sealed record VoltageQualityView(DateOnly Week, IReadOnlyList<DateOnly> Weeks, int Samples, int Stations, IReadOnlyList<StationQuality> Rows, bool Live)
{
    public int NotOk => Rows.Count(r => !r.VoltageOk);
    public int Interrupted => Rows.Count(r => r.Long + r.Short > 0);
}

/// <summary>
/// Quality of the voltage by EN 50160: in each week 99% of the ten-minute values within ±10% of the nominal voltage, and none
/// below −15% or above +10%. The system takes the voltages of all stations every ten minutes of the network's time and counts per
/// week only the stations that left the band; interruptions come from the record of outages.
/// </summary>
public static class VoltageQuality
{
    public const double Low = 0.90, High = 1.10, VeryLow = 0.85;
    public const double WithinPercent = 99;
    public static readonly TimeSpan Slot = TimeSpan.FromMinutes(10);
    /// <summary>Kept for two years, as reports to the regulator ask for the past year.</summary>
    public const int KeptWeeks = 104;

    public static DateOnly WeekOf(DateTime time) => DateOnly.FromDateTime(time.Date.AddDays(-(((int)time.DayOfWeek + 6) % 7)));

    /// <summary>Stations with their voltage now; those without supply have none, that is an interruption.</summary>
    public static IEnumerable<(string Station, double Pu)> Sample(GridModel model, GridSnapshot snapshot)
    {
        foreach (var b in model.Buses)
        {
            if (b.IsSource || b.Customers <= 0 && b.PeakKw <= 0 || !snapshot.Topology.IsLive(b.Index)) continue;
            var pu = snapshot.Flow.VoltagePu[b.Index];
            if (double.IsFinite(pu) && pu > 0) yield return (b.Id, pu);
        }
    }

    public static async Task<VoltageQualityView> ViewAsync(DmsDb db, GridEngine engine, DateOnly? week)
    {
        var key = MeterReadings.HistoryKey(engine);
        var weeks = await db.VoltageWeeks.Where(w => w.Key == key).OrderByDescending(w => w.Week).Select(w => w.Week).ToListAsync();
        var shown = week ?? (weeks.Count > 0 ? weeks[0] : WeekOf(engine.Snapshot.Time));
        var row = await db.VoltageWeeks.AsNoTracking().FirstOrDefaultAsync(w => w.Key == key && w.Week == shown);
        var deviations = await db.VoltageDeviations.AsNoTracking().Where(d => d.Key == key && d.Week == shown).ToDictionaryAsync(d => d.Station);
        var (from, to) = (shown.ToDateTime(default), shown.AddDays(7).ToDateTime(default));
        var interruptions = await db.Outages.AsNoTracking().Where(o => o.Scope == engine.Scope).SelectMany(o => o.Stations)
            .Where(s => s.From < to && (s.To == null || s.To > from)).Select(s => new { s.Station, s.From, s.To }).ToListAsync();
        var now = engine.Snapshot.Time;
        var outages = interruptions.GroupBy(i => i.Station).ToDictionary(g => g.Key, g => (
            Long: g.Count(i => (i.To ?? now) - i.From > GridEngine.SustainedInterruption),
            Short: g.Count(i => (i.To ?? now) - i.From <= GridEngine.SustainedInterruption),
            Without: TimeSpan.FromTicks(g.Sum(i => ((i.To ?? now) < to ? i.To ?? now : to).Ticks - (i.From > from ? i.From : from).Ticks))));

        var model = engine.Model;
        var feeders = engine.Snapshot.Topology;
        var samples = row?.Samples ?? 0;
        var rows = new List<StationQuality>();
        foreach (var b in model.Buses.Where(b => !b.IsSource && (deviations.ContainsKey(b.Id) || outages.ContainsKey(b.Id))))
        {
            var d = deviations.GetValueOrDefault(b.Id);
            var o = outages.GetValueOrDefault(b.Id);
            var feeder = feeders.NodeFeeder[b.Index] is >= 0 and var f ? model.Feeders[f].Id : "";
            var outside = (d?.Below ?? 0) + (d?.Above ?? 0);
            rows.Add(new(b.Id, b.Name, feeder, samples, samples == 0 ? 100 : 100.0 * (samples - outside) / samples, d?.Below ?? 0, d?.Above ?? 0, d?.Severe ?? 0,
                d?.MinPu, d?.MaxPu, o.Long, o.Short, o.Without));
        }
        if (!weeks.Contains(shown)) weeks.Insert(0, shown);
        return new(shown, weeks, samples, row?.Stations ?? model.Buses.Count(b => !b.IsSource), [.. rows.OrderBy(r => r.VoltageOk).ThenBy(r => r.Within).ThenByDescending(r => r.Long)], engine.Scope == "live");
    }

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("sr-Latn-RS");
    private static string Pu(double? v, bool single, double kv) => v is not { } x ? "" : single ? (x * kv).ToString("0.00", Culture) + " kV" : (x * 100).ToString("0.0", Culture) + "%";

    public static string Period(DateOnly week) => $"{ShowShort(week)}–{ShowDay(week.AddDays(6))}";

    public static byte[] Excel(VoltageQualityView v, GridModel model, string network) => ExcelTables.Export(
        new("Stanice", ["Stanica", "Naziv", "Izvod", "U opsegu ±10 %", "Ispod 90 %", "Iznad 110 %", "Ispod 85 % ili iznad 110 %", "Najniži napon r.j.", "Najviši napon r.j.",
                "Napon u granicama", "Dugih prekida", "Kratkih prekida", "Bez napona sati"],
            v.Rows.Select(r => new object?[] { r.Station, r.Name, r.Feeder, Math.Round(r.Within, 2), r.Below, r.Above, r.Severe, r.MinPu, r.MaxPu, r.VoltageOk ? L("da") : L("ne"),
                r.Long, r.Short, Math.Round(r.Without.TotalHours, 2) })),
        new("Napomene", ["Napomena"], Notes(v, network).Select(n => new object?[] { n })));

    public static byte[] Word(VoltageQualityView v, GridModel model, string network)
    {
        var single = model.IsSingleVoltage;
        var bad = v.Rows.Where(r => !r.VoltageOk).ToList();
        var document = new WordDocument()
            .Title(L("Kvalitet napona po EN 50160"), L($"{network}, nedelja {Period(v.Week)}"))
            .Paragraph(L($"Provereno je {v.Stations:N0} stanica, {v.Samples:N0} desetominutnih vrednosti po stanici. ")
                + (bad.Count == 0 ? L("Napon je u svim stanicama u granicama standarda.") : L($"Napon nije u granicama standarda u {bad.Count:N0} stanica."))
                + L($" Prekida napajanja je bilo u {v.Interrupted:N0} stanica."))
            .Heading(L("Stanice van granica napona"));
        if (bad.Count == 0) document.Paragraph(L("Nema ih."));
        else document.Table([L("Stanica"), L("Izvod"), L("U opsegu ±10 %"), L("Van ±10 %"), L("Ispod 85 % / iznad 110 %"), L("Najniži"), L("Najviši")],
            bad.Select(r => new[] { $"{r.Station} {r.Name}".Trim(), r.Feeder, r.Within.ToString("0.0", Culture) + "%", (r.Below + r.Above).ToString(Culture), r.Severe.ToString(Culture),
                Pu(r.MinPu, single, model.NominalKv), Pu(r.MaxPu, single, model.NominalKv) }), 26, 12, 14, 10, 14, 12, 12);
        var cut = v.Rows.Where(r => r.Long + r.Short > 0).OrderByDescending(r => r.Long).ThenByDescending(r => r.Without).ToList();
        document.Heading(L("Prekidi napajanja"));
        if (cut.Count == 0) document.Paragraph(L("Nije ih bilo."));
        else document.Table([L("Stanica"), L("Izvod"), L("Dugih (> 3 min)"), L("Kratkih"), L("Bez napona")],
            cut.Select(r => new[] { $"{r.Station} {r.Name}".Trim(), r.Feeder, r.Long.ToString(Culture), r.Short.ToString(Culture), Hours(r.Without) }), 34, 16, 16, 14, 20);
        return document.Heading(L("Kako je računato")).List(Notes(v, network)).Save();
    }

    public static IEnumerable<string> Notes(VoltageQualityView v, string network)
    {
        yield return L($"Mreža: {network}, nedelja {Period(v.Week)}. Granice su iz standarda EN 50160 za srednji napon: u toku nedelje 99% desetominutnih vrednosti u opsegu ±10% nazivnog napona, a nijedna ispod −15% ni iznad +10%.");
        yield return L("Sistem uzima napon svih stanica jednom u deset minuta vremena mreže, iz proračuna tokova snaga") + (v.Live ? L(" i procene stanja po merenjima.") : L(" (simulacija)."))
            + L(" To je trenutna vrednost, ne prosek deset minuta kao kod analizatora kvaliteta; za spor promenljiv napon razlika je mala.");
        yield return L("Dok stanica nema napajanje, njen napon se ne broji: to je prekid i prikazan je posebno, kao dug (duži od 3 minuta) ili kratak.");
        yield return L("Propadi, prenaponi, flikeri i harmonici traže analizator kvaliteta na stanici; ovaj izveštaj ih ne obuhvata.");
    }

    public static string Hours(TimeSpan t) => t.TotalMinutes < 60 ? $"{t.TotalMinutes:0} min" : $"{(int)t.TotalHours} h {t.Minutes} min";

    public static string Text(double? pu, GridModel model) => Pu(pu, model.IsSingleVoltage, model.NominalKv);
}

/// <summary>Takes the voltages of all stations every ten minutes of the network's time and adds them to the week.</summary>
public sealed class VoltageQualityWatch(GridHost host, IDbContextFactory<DmsDb> factory, ILogger<VoltageQualityWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Samples kept in memory before they are written.</summary>
    private const int Batch = 6;

    private DateTime _lastSlot;
    private readonly Dictionary<(string Key, DateOnly Week), Pending> _pending = [];

    private sealed class Pending
    {
        public int Samples, Stations;
        public readonly Dictionary<string, VoltageDeviationRow> Deviations = [];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (Take(host.Current) || _pending.Values.Sum(p => p.Samples) >= Batch) await FlushAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Voltage quality could not be recorded");
            }
        }
        await FlushAsync(CancellationToken.None);
    }

    /// <returns>True when the week changed, so that what is pending is written at once.</returns>
    public bool Take(GridEngine engine)
    {
        var snapshot = engine.Snapshot;
        var slot = new DateTime(snapshot.Time.Ticks - snapshot.Time.Ticks % VoltageQuality.Slot.Ticks);
        if (slot == _lastSlot) return false;
        var changed = _lastSlot != default && VoltageQuality.WeekOf(slot) != VoltageQuality.WeekOf(_lastSlot);
        _lastSlot = slot;
        var key = (MeterReadings.HistoryKey(engine), VoltageQuality.WeekOf(slot));
        if (!_pending.TryGetValue(key, out var pending)) _pending[key] = pending = new();
        pending.Samples++;
        var count = 0;
        foreach (var (station, pu) in VoltageQuality.Sample(engine.Model, snapshot))
        {
            count++;
            if (pu is >= VoltageQuality.Low and <= VoltageQuality.High) continue;
            if (!pending.Deviations.TryGetValue(station, out var row))
                pending.Deviations[station] = row = new() { Key = key.Item1, Week = key.Item2, Station = station, MinPu = pu, MaxPu = pu };
            if (pu < VoltageQuality.Low) row.Below++; else row.Above++;
            if (pu is < VoltageQuality.VeryLow or > VoltageQuality.High) row.Severe++;
            (row.MinPu, row.MaxPu) = (Math.Min(row.MinPu, pu), Math.Max(row.MaxPu, pu));
        }
        pending.Stations = Math.Max(pending.Stations, count);
        return changed;
    }

    public async Task FlushAsync(CancellationToken stop)
    {
        if (_pending.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(stop);
        foreach (var ((key, week), pending) in _pending)
        {
            var row = await db.VoltageWeeks.FirstOrDefaultAsync(w => w.Key == key && w.Week == week, stop);
            if (row is null) db.VoltageWeeks.Add(row = new() { Key = key, Week = week });
            row.Samples += pending.Samples;
            row.Stations = Math.Max(row.Stations, pending.Stations);
            var names = pending.Deviations.Keys.ToList();
            var known = await db.VoltageDeviations.Where(d => d.Key == key && d.Week == week && names.Contains(d.Station)).ToDictionaryAsync(d => d.Station, stop);
            foreach (var d in pending.Deviations.Values)
            {
                if (!known.TryGetValue(d.Station, out var old)) { db.VoltageDeviations.Add(d); continue; }
                (old.Below, old.Above, old.Severe) = (old.Below + d.Below, old.Above + d.Above, old.Severe + d.Severe);
                (old.MinPu, old.MaxPu) = (Math.Min(old.MinPu, d.MinPu), Math.Max(old.MaxPu, d.MaxPu));
            }
        }
        var oldest = VoltageQuality.WeekOf(host.Current.Snapshot.Time).AddDays(-7 * VoltageQuality.KeptWeeks);
        await db.SaveChangesAsync(stop);
        await db.VoltageDeviations.Where(d => d.Week < oldest).ExecuteDeleteAsync(stop);
        await db.VoltageWeeks.Where(d => d.Week < oldest).ExecuteDeleteAsync(stop);
        _pending.Clear();
    }
}

/// <summary>For pages.</summary>
public sealed class VoltageQualityDesk(AccessGuard guard, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<VoltageQualityView?> ViewAsync(DateOnly? week)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await VoltageQuality.ViewAsync(db, engine, week);
    }
}
