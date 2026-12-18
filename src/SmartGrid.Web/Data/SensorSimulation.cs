using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Scada;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>
/// Sensors for exercises and demonstrations: in the simulation every registered sensor reports what the simulated network
/// would show, as if it came over MQTT. Never with real equipment.
/// </summary>
public static class SensorSimulation
{
    /// <summary>Rise of the oil at the top at rated load, ratio of losses and exponent of the oil, IEC 60076-7 for ONAN: assumptions.</summary>
    public const double OilRise = 55, LossRatio = 5, OilExponent = 0.8;
    /// <summary>A station's transformer is taken to be loaded 80% at the peak of its station when its rating is not known.</summary>
    public const double PeakLoading = 0.8;
    public const int MostStations = 100;
    public const string Prefix = "sim/";

    public static double Ambient(DateTime time) => 10 + 6 * Math.Sin((time.TimeOfDay.TotalHours - 9) / 24 * 2 * Math.PI);

    /// <summary>Temperature of the oil at the top, at steady state.</summary>
    public static double TopOil(double ambient, double loading) =>
        ambient + OilRise * Math.Pow((1 + LossRatio * loading * loading) / (1 + LossRatio), OilExponent);

    /// <summary>What every sensor would report now.</summary>
    public static IEnumerable<MqttMessage> Generate(GridSnapshot s, GridModel model, IReadOnlySet<int> passage, IEnumerable<SensorRow> sensors, Random noise)
    {
        foreach (var sensor in sensors)
        {
            if (model.Buses.FirstOrDefault(b => b.Id == sensor.Station) is not { } bus) continue;
            var live = s.Topology.IsLive(bus.Index);
            var demand = live && bus.Index < s.DemandKw.Length ? Math.Max(0, s.DemandKw[bus.Index]) : 0;
            var substation = bus.IsSource ? model.Substations.FirstOrDefault(x => x.Bus == bus.Index) : null;
            double value = sensor.Kind switch
            {
                // The transformer of a substation, after its loading.
                SensorKind.TransformerTemperature when substation is not null => live
                    ? TransformerAgeing.SteadyTopOil(Ambient(s.Time), s.Flow.SubstationLoadingPercent[substation.Index] / 100) + noise.NextDouble() - 0.5 : Ambient(s.Time),
                SensorKind.TransformerTemperature => TopOil(Ambient(s.Time), bus.PeakKw > 0 ? demand / (bus.PeakKw / PeakLoading) : 0) + noise.NextDouble() - 0.5,
                SensorKind.FaultIndicator => passage.Contains(bus.Index) ? 1 : 0,
                SensorKind.Voltage => live && !double.IsNaN(s.Flow.VoltagePu[bus.Index]) ? 230 * s.Flow.VoltagePu[bus.Index] + noise.NextDouble() - 0.5 : 0,
                SensorKind.Current => demand / (Math.Sqrt(3) * 0.4 * bus.PowerFactor),
                _ => 0,
            };
            yield return new(sensor.Topic, Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{{\"value\":{Math.Round(value, 1)}}}")));
        }
    }
}

/// <summary>Feeds the simulated sensors while the simulation runs and they are switched on.</summary>
public sealed class SensorSimulator(GridHost host, SensorHub hub, IDbContextFactory<DmsDb> factory, ILogger<SensorSimulator> logger) : BackgroundService
{
    public static TimeSpan Every { get; set; } = TimeSpan.FromSeconds(15);
    private readonly Random _noise = new(7);

    /// <summary>How often a new fault is looked for: indicators report at once, as real ones do, and not at the next round.</summary>
    public static TimeSpan Watch { get; set; } = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var (last, passage) = (DateTime.MinValue, new HashSet<int>());
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(Watch, stop); } catch (OperationCanceledException) { break; }
            if (!hub.Simulate) continue;
            var engine = host.Current;
            var now = engine.IsLive ? new HashSet<int>() : engine.FaultPassage().ToHashSet();
            var changed = !now.SetEquals(passage);
            if (!changed && DateTime.UtcNow - last < Every) continue;
            try
            {
                await RunAsync(host, hub, factory, DateTime.UtcNow, _noise, stop);
                // The indicators reach FLISR at once, while the fault is still suspected.
                if (changed) await SensorWatch.RunAsync(host, hub, factory, DateTime.UtcNow, stop);
                (last, passage) = (DateTime.UtcNow, now);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Probni senzori nisu poslali vrednosti"); }
        }
    }

    public static async Task<int> RunAsync(GridHost host, SensorHub hub, IDbContextFactory<DmsDb> factory, DateTime nowUtc, Random noise, CancellationToken cancel = default)
    {
        var engine = host.Current;
        if (!hub.Simulate || engine.IsLive) return 0;
        await using var db = await factory.CreateDbContextAsync(cancel);
        var sensors = await db.Sensors.AsNoTracking().Where(s => s.Scope == engine.Scope).ToListAsync(cancel);
        hub.Known = new HashSet<string>(sensors.Select(s => s.Topic), StringComparer.Ordinal);
        var count = 0;
        foreach (var message in SensorSimulation.Generate(engine.Snapshot, engine.Model, engine.FaultPassage(), sensors, noise))
        {
            hub.Take(message, nowUtc);
            count++;
        }
        return count;
    }
}
