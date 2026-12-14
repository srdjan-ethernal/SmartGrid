using System.Diagnostics;
using SmartGrid.Web.Data;

namespace SmartGrid.Web;

/// <summary>Drives the engine once per second of real time.</summary>
public sealed class GridClock(GridHost host, ILogger<GridClock> logger) : BackgroundService
{
    private static readonly TimeSpan MaxStep = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var last = Stopwatch.GetTimestamp();
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var elapsed = Stopwatch.GetElapsedTime(last);
            last = Stopwatch.GetTimestamp();
            try
            {
                // After the computer has been asleep, the simulation continues from where it stopped.
                host.Current.Tick(elapsed > MaxStep ? MaxStep : elapsed, GridStore.Now);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Grid calculation cycle failed");
            }
        }
    }
}
