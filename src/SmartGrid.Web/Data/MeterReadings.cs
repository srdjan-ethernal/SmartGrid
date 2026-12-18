using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>The last register of a meter. The energy between two registers is what the customer used.</summary>
public sealed class MeterRegisterRow
{
    public string Number { get; set; } = "";
    /// <summary>Local time.</summary>
    public DateTime At { get; set; }
    public double Kwh { get; set; }
}

/// <summary>Energy that the meters of a station measured in one hour.</summary>
/// <param name="Probe">Made from the model in a simulation, to show how the page works. Never used for the real network.</param>
public sealed class StationEnergyRow
{
    public string Station { get; set; } = "";
    /// <summary>The beginning of the hour, local time.</summary>
    public DateTime Hour { get; set; }
    public bool Probe { get; set; }
    public double Kwh { get; set; }
}

/// <param name="Baselines">Meters heard of for the first time, or after a reset: they give energy only with the next register.</param>
/// <param name="Suspect">Registers that went back or jumped too far. They become the new start, without energy.</param>
public sealed record ReadResult(int Accepted, int Baselines, int Duplicates, int Suspect, int UnknownCount, IReadOnlyList<string> Unknown);

/// <param name="ExpectedKwh">The same hours from the model: peak power of the station times its daily curve.</param>
/// <param name="Reading">Share of the station's metering points whose register arrived in the last two days.</param>
/// <param name="AdvisedPeakKw">A peak power for the model when the meters say clearly otherwise; null when the model agrees or the data are too few.</param>
public sealed record StationEnergy(Bus Station, int Points, double Reading, double Kwh, double ExpectedKwh, double? AdvisedPeakKw)
{
    public double? Ratio => ExpectedKwh > 0 && Kwh > 0 ? Kwh / ExpectedKwh : null;
}

/// <param name="HeadKwh">Energy that left the substation into the feeder, from the trend of the system.</param>
/// <param name="MeterKwh">Energy of the meters of the stations that the feeder supplies now.</param>
/// <param name="Complete">Every station of the feeder has meters and most of them read.</param>
public sealed record FeederEnergy(Feeder Feeder, int Stations, double HeadKwh, double MeterKwh, bool Complete)
{
    public double? LossPercent => HeadKwh > 0 ? (HeadKwh - MeterKwh) / HeadKwh * 100 : null;
}

/// <param name="TechnicalPercent">Losses of the whole network as the calculation gives them, in the same period.</param>
/// <param name="Recorded">Share of the hours of the period in which the system recorded the feeders.</param>
public sealed record MeterEnergyView(DateTime From, DateTime To, bool Probe, int Points, int Reading, double Kwh, double Recorded,
    IReadOnlyList<StationEnergy> Stations, IReadOnlyList<FeederEnergy> Feeders, double? TechnicalPercent);

/// <summary>Registers of smart meters turned into energy by station and hour.</summary>
public static class MeterReadings
{
    public const int MaxReads = 100_000;
    /// <summary>Energy is spread over the hours between two registers. Over a longer gap nobody can tell when it was used.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromHours(72);
    /// <summary>More than this on average is not one customer: a wrong register or a meter that was changed.</summary>
    public const double MaxKw = 2_000;
    /// <summary>Share of the expected energy that the meters may differ by before the model is said to be wrong.</summary>
    public const double Tolerance = 0.2;
    /// <summary>Share of points that must read for the figures of a station to count.</summary>
    public const double EnoughReading = 0.9;
    /// <summary>Measured losses above the calculated ones by more than this many percentage points are worth a look.</summary>
    public const double ExcessLoss = 5;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static DateTime HourOf(DateTime time) => new(time.Year, time.Month, time.Day, time.Hour, 0, 0, time.Kind);

    /// <summary>Splits energy used between two moments over the hours it covers, in proportion to the time.</summary>
    public static IEnumerable<(DateTime Hour, double Kwh)> Spread(DateTime from, DateTime to, double kwh)
    {
        var total = (to - from).TotalHours;
        if (total <= 0) yield break;
        for (var hour = HourOf(from); hour < to; hour = hour.AddHours(1))
        {
            var start = hour < from ? from : hour;
            var end = hour.AddHours(1) > to ? to : hour.AddHours(1);
            if (end > start) yield return (hour, kwh * (end - start).TotalHours / total);
        }
    }

    /// <summary>
    /// Takes registers in any order and any number of times. A register older than the last one of the meter is a
    /// repetition and changes nothing, so a system may send the same reads again.
    /// </summary>
    public static async Task<ReadResult> AddAsync(DmsDb db, IReadOnlyList<(string Number, DateTime At, double Kwh)> reads, bool probe = false)
    {
        await Gate.WaitAsync();
        try
        {
            var numbers = reads.Select(r => r.Number).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var points = new Dictionary<string, (string Number, string Station)>(StringComparer.OrdinalIgnoreCase);
            var registers = new Dictionary<string, MeterRegisterRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var chunk in numbers.Chunk(1000))
            {
                foreach (var p in await db.MeteringPoints.AsNoTracking().Where(p => chunk.Contains(p.Number)).Select(p => new { p.Number, p.Station }).ToListAsync())
                    points[p.Number] = (p.Number, p.Station);
                foreach (var r in await db.MeterRegisters.Where(r => chunk.Contains(r.Number)).ToListAsync()) registers[r.Number] = r;
            }
            var energy = new Dictionary<(string Station, DateTime Hour), double>();
            var daily = new Dictionary<(string Number, string Station, DateTime Day), double>();
            var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var (accepted, baselines, duplicates, suspect) = (0, 0, 0, 0);
            foreach (var (number, at, kwh) in reads.OrderBy(r => r.At))
            {
                if (!points.TryGetValue(number, out var point))
                {
                    unknown.Add(number);
                    continue;
                }
                if (!registers.TryGetValue(number, out var last))
                {
                    db.MeterRegisters.Add(registers[number] = new() { Number = point.Number, At = at, Kwh = kwh });
                    (accepted, baselines) = (accepted + 1, baselines + 1);
                    continue;
                }
                if (at <= last.At)
                {
                    duplicates++;
                    continue;
                }
                accepted++;
                var used = kwh - last.Kwh;
                var gap = at - last.At;
                if (used < 0 || used > MaxKw * gap.TotalHours) suspect++;
                else if (gap > MaxGap) baselines++;
                else
                    foreach (var (hour, part) in Spread(last.At, at, used))
                    {
                        energy[(point.Station, hour)] = energy.GetValueOrDefault((point.Station, hour)) + part;
                        daily[(point.Number, point.Station, hour.Date)] = daily.GetValueOrDefault((point.Number, point.Station, hour.Date)) + part;
                    }
                (last.At, last.Kwh) = (at, kwh);
            }
            if (energy.Count > 0)
            {
                var (first, end) = (energy.Keys.Min(k => k.Hour), energy.Keys.Max(k => k.Hour));
                var stations = energy.Keys.Select(k => k.Station).Distinct().ToList();
                var rows = new Dictionary<(string, DateTime), StationEnergyRow>();
                foreach (var chunk in stations.Chunk(500))
                    foreach (var row in await db.StationEnergy.Where(e => chunk.Contains(e.Station) && e.Probe == probe && e.Hour >= first && e.Hour <= end).ToListAsync())
                        rows[(row.Station, row.Hour)] = row;
                foreach (var ((station, hour), kwh) in energy)
                {
                    if (rows.TryGetValue((station, hour), out var row)) row.Kwh += kwh;
                    else db.StationEnergy.Add(rows[(station, hour)] = new() { Station = station, Hour = hour, Probe = probe, Kwh = kwh });
                }
            }
            await MeterChecks.AddDaysAsync(db, daily, probe);
            await db.SaveChangesAsync();
            return new(accepted, baselines, duplicates, suspect, unknown.Count, [.. unknown.Take(20)]);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>The key under which the trend of the system is stored. See <see cref="EngineState.HistoryKey"/>.</summary>
    public static string HistoryKey(GridEngine engine)
    {
        var fingerprint = EngineState.Fingerprint(engine.Model);
        return engine.Scope switch { "live" => $"live:{fingerprint}", "trial" => $"trial:{fingerprint}", _ => fingerprint };
    }

    public static async Task<MeterEnergyView> ViewAsync(DmsDb db, GridEngine engine, int days)
    {
        var snapshot = engine.Snapshot;
        var model = engine.Model;
        var to = HourOf(snapshot.Time);
        var from = to.AddDays(-days);
        var probe = engine.Scope != "live";
        var points = await db.MeteringPoints.GroupBy(p => p.Station).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, StringComparer.OrdinalIgnoreCase);
        var recent = to.AddHours(-48);
        var reading = await db.MeterRegisters.Where(r => r.At >= recent).Join(db.MeteringPoints, r => r.Number, p => p.Number, (_, p) => p.Station)
            .GroupBy(s => s).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, StringComparer.OrdinalIgnoreCase);
        var rows = await db.StationEnergy.AsNoTracking().Where(e => e.Hour >= from && e.Hour < to && (probe || !e.Probe)).ToListAsync();
        // Real reads come first; probes only fill a simulation that has none.
        var byStation = rows.GroupBy(e => e.Station, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Any(e => !e.Probe) ? g.Where(e => !e.Probe).Sum(e => e.Kwh) : g.Sum(e => e.Kwh), StringComparer.OrdinalIgnoreCase);
        var probes = rows.Count > 0 && rows.All(e => e.Probe);

        var stations = new List<StationEnergy>();
        foreach (var bus in model.Buses.Where(b => !b.IsSource))
        {
            var kwh = byStation.GetValueOrDefault(bus.Id);
            var count = points.GetValueOrDefault(bus.Id);
            if (count == 0 && kwh == 0) continue;
            var share = probes ? 1 : count == 0 ? 0 : Math.Min(1, reading.GetValueOrDefault(bus.Id) / (double)count);
            var expected = Expected(bus, from, to);
            double? advised = share >= EnoughReading && expected > 0 && kwh > 0 && Math.Abs(kwh / expected - 1) > Tolerance ? bus.PeakKw * kwh / expected : null;
            stations.Add(new(bus, count, share, kwh, expected, advised));
        }

        var feeders = new List<FeederEnergy>();
        var key = HistoryKey(engine);
        var history = await db.History.AsNoTracking().Where(h => h.ModelFingerprint == key && h.Time >= from && h.Time < to).OrderBy(h => h.Time)
            .Select(h => new { h.Time, h.FeederKw, h.SupplyKw, h.LossesKw }).ToListAsync();
        double? technical = null;
        if (history.Count > 1)
        {
            var step = new double[history.Count];
            for (var i = 0; i < history.Count; i++)
                step[i] = Math.Min(1, ((i + 1 < history.Count ? history[i + 1].Time : to) - history[i].Time).TotalHours);
            var supply = history.Select((h, i) => h.SupplyKw * step[i]).Sum();
            if (supply > 0) technical = history.Select((h, i) => h.LossesKw * step[i]).Sum() / supply * 100;
            var known = stations.ToDictionary(s => s.Station.Index);
            // Only hours in which the system recorded the head of the feeder: while it was not running nothing is known of it.
            var covered = history.Select(h => HourOf(h.Time)).ToHashSet();
            var metered = rows.Where(e => covered.Contains(e.Hour)).GroupBy(e => e.Station, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Any(e => !e.Probe) ? g.Where(e => !e.Probe).Sum(e => e.Kwh) : g.Sum(e => e.Kwh), StringComparer.OrdinalIgnoreCase);
            foreach (var feeder in model.Feeders)
            {
                var head = history.Select((h, i) => feeder.Index < h.FeederKw.Length ? h.FeederKw[feeder.Index] * step[i] : 0).Sum();
                var on = model.Buses.Where(b => !b.IsSource && snapshot.Topology.NodeFeeder[b.Index] == feeder.Index).ToList();
                if (on.Count == 0 || head <= 0) continue;
                var meters = on.Sum(b => metered.GetValueOrDefault(b.Id));
                var complete = on.All(b => known.TryGetValue(b.Index, out var s) && s.Reading >= EnoughReading);
                feeders.Add(new(feeder, on.Count, head, meters, complete));
            }
        }
        return new(from, to, probes, points.Values.Sum(), reading.Values.Sum(), byStation.Values.Sum(),
            history.Select(h => HourOf(h.Time)).Distinct().Count() / (double)Math.Max(1, (to - from).TotalHours),
            [.. stations.OrderByDescending(s => s.AdvisedPeakKw is null ? 0 : Math.Abs(s.Ratio!.Value - 1)).ThenBy(s => s.Station.Id)],
            [.. feeders.OrderByDescending(f => f.Complete).ThenByDescending(f => f.LossPercent)], technical);
    }

    /// <summary>Energy the model expects of a station between two hours.</summary>
    public static double Expected(Bus bus, DateTime from, DateTime to)
    {
        var sum = 0.0;
        for (var hour = from; hour < to; hour = hour.AddHours(1)) sum += bus.PeakKw * Demand.Factor(bus.Profile, hour.AddMinutes(30));
        return sum;
    }

    /// <summary>
    /// In a simulation without meters: energy of every station as the model gives it, slightly different by station, so
    /// that the page can be tried. Stored apart and never shown for the real network.
    /// </summary>
    public static async Task<int> ProbeAsync(DmsDb db, GridEngine engine, int days)
    {
        var to = HourOf(engine.Snapshot.Time);
        var from = to.AddDays(-days);
        await db.StationEnergy.Where(e => e.Probe).ExecuteDeleteAsync();
        var random = new Random(7);
        var count = 0;
        foreach (var bus in engine.Model.Buses.Where(b => !b.IsSource))
        {
            // Most stations a little below the model, with what is lost on the way; a few far from it, as real ones are.
            var scale = (count % 9) switch { 3 => 1.35, 7 => 0.7, _ => 0.86 + random.NextDouble() * 0.16 };
            for (var hour = from; hour < to; hour = hour.AddHours(1))
                db.StationEnergy.Add(new() { Station = bus.Id, Hour = hour, Probe = true, Kwh = bus.PeakKw * Demand.Factor(bus.Profile, hour.AddMinutes(30)) * scale });
            count++;
        }
        await db.SaveChangesAsync();
        return count;
    }
}

/// <summary>What the pages ask about the energy of the meters.</summary>
public sealed class MeterEnergyDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MaxDays = 31;

    public async Task<MeterEnergyView?> ViewAsync(int days)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await MeterReadings.ViewAsync(db, engine, Math.Clamp(days, 1, MaxDays));
    }

    public async Task<CommandResult> ProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Probna očitavanja pravi dispečer ili administrator.");
        if (engine.Scope == "live") return new(false, "Probna očitavanja postoje samo u simulaciji.");
        await using var db = await factory.CreateDbContextAsync();
        var count = await MeterReadings.ProbeAsync(db, engine, 7);
        host.Audit(user.UserName!, $"Napravljena probna očitavanja brojila za {count} stanica (simulacija)");
        return new(true, $"Napravljena su probna očitavanja za {count} stanica, za poslednjih 7 dana. Prava očitavanja ih zamenjuju.");
    }

    public async Task<CommandResult> ClearProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Probna očitavanja briše dispečer ili administrator.");
        await using var db = await factory.CreateDbContextAsync();
        var count = await db.StationEnergy.Where(e => e.Probe).ExecuteDeleteAsync();
        host.Audit(user.UserName!, "Obrisana probna očitavanja brojila");
        return new(true, count == 0 ? "Probnih očitavanja nije bilo." : "Probna očitavanja su obrisana.");
    }
}
