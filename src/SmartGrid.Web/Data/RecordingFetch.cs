using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Import;
using SmartGrid.Scada;

namespace SmartGrid.Web.Data;

/// <summary>
/// Takes the COMTRADE recordings from the IEC 61850 devices by itself: every minute it looks into their folder of recordings
/// and takes the new ones, so that the dispatcher sees the fault type and place soon after a trip, without anybody going
/// to the station for the file.
/// </summary>
public sealed class RecordingFetch(GridHost host, ScadaService scada, IDbContextFactory<DmsDb> factory, IConfiguration configuration, ILogger<RecordingFetch> logger) : BackgroundService
{
    public const string User = "Sistem";
    /// <summary>Older recordings are not taken, so that the first connection does not bring years of them.</summary>
    public static TimeSpan Newest { get; set; } = TimeSpan.FromDays(7);
    public const int MostPerRound = 5;
    public static TimeSpan Every { get; set; } = TimeSpan.FromMinutes(1);

    // Files that could not be read are not tried again until the program starts anew.
    private readonly HashSet<string> _refused = [];

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var folder = configuration["Recordings:Folder"] ?? "COMTRADE/";
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(Every, stop); } catch (OperationCanceledException) { break; }
            if (scada.Session is not { } session) continue;
            foreach (var (connection, master) in session.FileSources.Where(f => f.Master.Connected))
            {
                try { await RunAsync(host, connection, master, folder, factory, DateTime.UtcNow, _refused, stop); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Zapisi kvara: preuzimanje sa {Connection} nije uspelo", connection); }
            }
        }
    }

    /// <summary>One look into the folder of one device.</summary>
    /// <returns>How many recordings were taken.</returns>
    public static async Task<int> RunAsync(GridHost host, string connection, Iec61850Master master, string folder, IDbContextFactory<DmsDb> factory,
        DateTime nowUtc, ISet<string> refused, CancellationToken cancel = default)
    {
        if (await master.DirectoryAsync(folder, cancel) is not { } files) return 0;
        var byName = files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var wanted = files.Where(f => (f.Name.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith(".cff", StringComparison.OrdinalIgnoreCase))
                && (f.Modified is null || f.Modified >= nowUtc - Newest) && !refused.Contains($"{connection}:{f.Name}"))
            .OrderByDescending(f => f.Modified).ToList();
        if (wanted.Count == 0) return 0;
        await using var db = await factory.CreateDbContextAsync(cancel);
        var sources = wanted.Select(f => $"{connection}:{f.Name}").ToList();
        var known = (await db.FaultRecordings.AsNoTracking().Where(r => r.Source != null && sources.Contains(r.Source)).Select(r => r.Source!).ToListAsync(cancel)).ToHashSet();
        var taken = 0;
        foreach (var file in wanted)
        {
            var source = $"{connection}:{file.Name}";
            if (known.Contains(source) || taken >= MostPerRound) continue;
            var combined = file.Name.EndsWith(".cff", StringComparison.OrdinalIgnoreCase);
            var datName = Path.ChangeExtension(file.Name, ".dat");
            if (!combined && !byName.ContainsKey(datName)) continue; // the device may still be writing it
            var name = Path.GetFileName(file.Name);
            ComtradeRecord record;
            string? cfg = null;
            byte[] data;
            try
            {
                if (combined)
                {
                    data = await master.ReadFileAsync(PathOf(folder, file.Name), Comtrade.MaxFile, cancel) ?? throw new FormatException(L("uređaj nije dao fajl"));
                    record = Comtrade.ReadCombined(data);
                }
                else
                {
                    var cfgBytes = await master.ReadFileAsync(PathOf(folder, file.Name), Comtrade.MaxFile, cancel) ?? throw new FormatException(L("uređaj nije dao .cfg"));
                    data = await master.ReadFileAsync(PathOf(folder, byName[datName].Name), Comtrade.MaxFile, cancel) ?? throw new FormatException(L("uređaj nije dao .dat"));
                    cfg = Encoding.Latin1.GetString(cfgBytes);
                    if (Encoding.UTF8.GetString(cfgBytes) is var utf8 && !utf8.Contains('\uFFFD')) cfg = utf8;
                    record = Comtrade.Read(cfg, data);
                }
            }
            catch (FormatException ex)
            {
                refused.Add(source);
                host.Audit(User, L($"Zapis kvara {name} sa {connection} ne može da se pročita: {ex.Message}"));
                continue;
            }
            var analysis = Comtrade.Analyse(record);
            var engine = host.Current;
            var feeder = FaultRecordingDesk.Guess(engine.Model, record);
            db.FaultRecordings.Add(new FaultRecordingRow
            {
                Name = name, Station = record.Station, Device = record.Device, TriggerAt = record.Trigger, Feeder = feeder, Cfg = cfg, Data = data, Combined = combined,
                Kind = analysis.Kind, FaultA = analysis.FaultA, UploadedBy = User, UploadedAt = DateTime.UtcNow, Source = source,
            });
            await db.SaveChangesAsync(cancel);
            taken++;
            host.Audit(User, L($"Preuzet zapis kvara {name} sa {connection}: ") + (analysis.Problem is null
                ? L($"{analysis.Kind} kvar, {analysis.FaultA:N0} A") + (feeder is null ? L(", izvod nije prepoznat") : L($", izvod {feeder}")) : analysis.Problem));
            FaultRecordingDesk.Pinpoint(engine, feeder, analysis, name);
        }
        return taken;
    }

    private static string PathOf(string folder, string name) =>
        name.Contains('/') || folder.Length == 0 ? name : folder.EndsWith('/') ? folder + name : $"{folder}/{name}";
}
