using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Core.Learning;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>A disturbance recording of a relay, as it came: the .cfg and .dat, or the single .cff.</summary>
public sealed class FaultRecordingRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Station { get; set; } = "";
    public string Device { get; set; } = "";
    /// <summary>Time of the relay, local.</summary>
    public DateTime TriggerAt { get; set; }
    /// <summary>The feeder it belongs to, null until somebody says so.</summary>
    public string? Feeder { get; set; }
    public string? Cfg { get; set; }
    public byte[] Data { get; set; } = [];
    /// <summary>The data are a whole .cff, not a .dat.</summary>
    public bool Combined { get; set; }
    public string Kind { get; set; } = "";
    public double FaultA { get; set; }
    public string UploadedBy { get; set; } = "";
    public DateTime UploadedAt { get; set; }
    /// <summary>For a recording the system took from a device itself: the connection and the file there.</summary>
    public string? Source { get; set; }

    public ComtradeRecord Read() => Combined ? Comtrade.ReadCombined(Data) : Comtrade.Read(Cfg ?? "", Data);
}

public sealed record FaultRecordingView(FaultRecordingRow Row, ComtradeRecord Record, ComtradeAnalysis Analysis, FaultLocation? Location);

public sealed class FaultRecordingDesk(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public async Task<IReadOnlyList<FaultRecordingRow>?> ListAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        // Without the samples, which may be megabytes each.
        return await db.FaultRecordings.AsNoTracking().OrderByDescending(r => r.TriggerAt).Take(200)
            .Select(r => new FaultRecordingRow
            {
                Id = r.Id, Name = r.Name, Station = r.Station, Device = r.Device, TriggerAt = r.TriggerAt, Feeder = r.Feeder, Kind = r.Kind, FaultA = r.FaultA,
                UploadedBy = r.UploadedBy, UploadedAt = r.UploadedAt, Source = r.Source,
            }).ToListAsync();
    }

    /// <summary>The .cfg with its .dat, or one .cff. The feeder is guessed from the names in the recording when it is not given.</summary>
    public async Task<(CommandResult Result, int? Id)> AddAsync(string name, string? cfg, byte[] data, bool combined, string? feeder)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return (new(false, L("Zapis učitava dispečer ili administrator.")), null);
        ComtradeRecord record;
        try { record = combined ? Comtrade.ReadCombined(data) : Comtrade.Read(cfg ?? "", data); }
        catch (FormatException ex) { return (new(false, L($"Zapis ne može da se pročita: {ex.Message}")), null); }
        var analysis = Comtrade.Analyse(record);
        var model = engine.Model;
        feeder = string.IsNullOrWhiteSpace(feeder) ? Guess(model, record) : feeder;
        if (feeder is not null && !model.Feeders.Any(f => f.Id == feeder)) return (new(false, L($"Izvod „{feeder}“ ne postoji.")), null);
        var row = new FaultRecordingRow
        {
            Name = name, Station = record.Station, Device = record.Device, TriggerAt = record.Trigger, Feeder = feeder, Cfg = combined ? null : cfg, Data = data,
            Combined = combined, Kind = analysis.Kind, FaultA = analysis.FaultA, UploadedBy = user.UserName!, UploadedAt = DateTime.UtcNow,
        };
        await using var db = await factory.CreateDbContextAsync();
        db.FaultRecordings.Add(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Učitan zapis kvara {name} ({record.Station}, {ShowDayTimeSec(record.Trigger)})"));
        var place = await Task.Run(() => Pinpoint(engine, feeder, analysis, name));
        return (new(true, analysis.Problem is null ? L($"Zapis je učitan: {analysis.Kind} kvar, {analysis.FaultA:N0} A") + (feeder is null ? L(". Izaberi izvod da bi se kvar locirao.") : L($", izvod {feeder}."))
            + (place is null ? "" : L($" Mesto kvara: {place.Text}."))
            : L($"Zapis je učitan, ali: {analysis.Problem}")), row.Id);
    }

    /// <summary>The place of a fault in progress on the feeder, from the current of the recording and the indicators.</summary>
    public static PinnedFault? Pinpoint(GridEngine engine, string? feeder, ComtradeAnalysis analysis, string name) =>
        analysis is { Problem: null, Type: { } type } && feeder is not null && engine.Model.Feeders.FirstOrDefault(f => f.Id == feeder) is { } f
            ? engine.PinpointFault(f.Index, analysis.LocateA, type, L($"zapisu sa releja {name}")) : null;

    public async Task<FaultRecordingView?> OpenAsync(int id)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        if (await db.FaultRecordings.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id) is not { } row) return null;
        var record = row.Read();
        var analysis = Comtrade.Analyse(record);
        FaultLocation? location = null;
        if (analysis is { Problem: null, Type: { } type } && row.Feeder is { } f && engine.Model.Feeders.FirstOrDefault(x => x.Id == f) is { } feeder)
            location = await Task.Run(() => engine.LocateFault(feeder.Index, analysis.LocateA, type));
        return new(row, record, analysis, location);
    }

    private const string Probe = "proba";

    /// <summary>In a simulation without relays: a few calculated recordings, among them a cable that has given way twice, so that the page can be tried.</summary>
    public async Task<CommandResult> ProbeAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Zapis učitava dispečer ili administrator."));
        if (engine.Scope == "live") return new(false, L("Probni zapisi postoje samo u simulaciji."));
        var feeders = engine.Model.Feeders;
        if (feeders.Count == 0) return new(false, L("Mreža nema izvoda."));
        (WaveKind Kind, int Feeder, int DaysAgo, int Seed)[] made = [(WaveKind.SelfClearing, 0, 19, 3), (WaveKind.SelfClearing, 0, 4, 11), (WaveKind.TreeContact, 1, 9, 5), (WaveKind.ShortCircuit, 2, 23, 7),
            (WaveKind.BrokenConductor, 3, 2, 8), (WaveKind.Inrush, 1, 31, 12), (WaveKind.Lightning, 4, 15, 14)];
        await using var db = await factory.CreateDbContextAsync();
        await db.FaultRecordings.Where(r => r.Source == Probe).ExecuteDeleteAsync();
        for (var n = 0; n < made.Length; n++)
        {
            var (kind, f, days, seed) = made[n];
            var feeder = feeders[f % feeders.Count];
            var at = engine.Snapshot.Time.Date.AddDays(-days).AddHours(3 + 2.7 * n);
            var (cfg, dat) = Comtrade.Write(L("PROBA"), feeder.Id, feeder.Id, WaveSimulator.Make(kind, new Random(seed)), at, engine.Model.Kv(engine.Model.Substations[feeder.Substation].Bus));
            var record = Comtrade.Read(cfg, dat);
            var analysis = Comtrade.Analyse(record);
            db.FaultRecordings.Add(new()
            {
                Name = $"{L("PROBA")}-{n + 1}", Station = record.Station, Device = record.Device, TriggerAt = record.Trigger, Feeder = feeder.Id, Cfg = cfg, Data = dat, Kind = analysis.Kind, FaultA = analysis.FaultA,
                UploadedBy = user.UserName!, UploadedAt = DateTime.UtcNow, Source = Probe,
            });
        }
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Napravljeno probnih zapisa kvara: {made.Length} (simulacija)"));
        return new(true, L($"Napravljeno je {made.Length} probnih zapisa. Izračunati su, nisu sa releja."));
    }

    public async Task<CommandResult> SetFeederAsync(int id, string? feeder)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Izvod bira dispečer ili administrator."));
        if (feeder is not null && !engine.Model.Feeders.Any(f => f.Id == feeder)) return new(false, L($"Izvod „{feeder}“ ne postoji."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.FaultRecordings.FirstOrDefaultAsync(r => r.Id == id) is not { } row) return new(false, L("Zapis ne postoji."));
        row.Feeder = feeder;
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"Zapis kvara {row.Name}: izvod {feeder ?? L("nije izabran")}"));
        return new(true, feeder is null ? L("Izvod je uklonjen.") : L($"Zapis pripada izvodu {feeder}."));
    }

    public async Task<CommandResult> DeleteAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Zapis briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        if (await db.FaultRecordings.FirstOrDefaultAsync(r => r.Id == id) is not { } row) return new(false, L("Zapis ne postoji."));
        db.FaultRecordings.Remove(row);
        await db.SaveChangesAsync();
        // An answer somebody has judged stays, the model learns from it.
        await db.ModelAnswers.Where(a => a.Task == "wave" && a.Subject == id.ToString() && a.Verdict == ModelVerdict.None).ExecuteDeleteAsync();
        host.Audit(user.UserName!, L($"Obrisan zapis kvara {row.Name}"));
        return new(true, L("Zapis je obrisan."));
    }

    /// <summary>The feeder whose name, or the name of its breaker, is in the circuit of a current channel, the device or the station.</summary>
    public static string? Guess(GridModel model, ComtradeRecord record)
    {
        var names = record.Analog.Where(c => c.Current).Select(c => c.Circuit).Append(record.Device).Append(record.Station)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(Plain).ToList();
        var found = model.Feeders.Where(f =>
        {
            var (id, breaker) = (Plain(f.Id), Plain(model.Switches[f.HeadSwitch].Id));
            return names.Any(n => n == id || n == breaker || n.Split(' ', '_', '-', '/').Contains(id));
        }).ToList();
        return found.Count == 1 ? found[0].Id : null;

        static string Plain(string text) => text.Trim().ToUpperInvariant();
    }
}
