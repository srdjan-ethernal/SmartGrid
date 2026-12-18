using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>
/// Runs the Volt/VAR optimization by itself when the dispatcher switched it on: every quarter of an hour of network
/// time, at most once a minute, so a fast simulation does not keep the server busy. Only in a simulation.
/// </summary>
public sealed class VoltVarWatch(GridHost host, ILogger<VoltVarWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(15);
    public const string User = "Volt/VAR";

    private GridEngine? _engine;
    private DateTime _last = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var engine = host.Current;
                if (!ReferenceEquals(engine, _engine)) (_engine, _last) = (engine, DateTime.MinValue);
                if (await Task.Run(() => Run(engine, _last), stoppingToken) is { } at) _last = at;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The Volt/VAR optimization failed");
            }
        }
    }

    /// <summary>
    /// Optimizes and applies once when it is time. When the optimization only advises, a voltage it was once told to hold
    /// is set again where the load has since taken a station out of the band. Returns the network time it ran at, or null.
    /// </summary>
    public static DateTime? Run(GridEngine engine, DateTime last)
    {
        if (engine.IsLive || (engine.VoltVarAuto ?? engine.VoltVarHeld) is not { } goal) return null;
        var now = engine.Snapshot.Time;
        if (now - last < Every) return null;
        var plan = engine.OptimizeVoltVar(goal);
        if (engine.VoltVarAuto is null)
            plan = plan with
            {
                Substations = [.. plan.Substations.Where(s => engine.VoltVarTarget(s.Substation) is not null
                    && (s.Now.Min < VoltVarOptimization.Low - 1e-9 || s.Now.Max > VoltVarOptimization.High + 1e-9))],
            };
        if (plan.Changes.Any()) engine.ApplyVoltVar(plan, User);
        return now;
    }
}
