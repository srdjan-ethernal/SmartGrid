using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <param name="Metered">Stations whose demand smart meters corrected before the measurements did.</param>
public sealed record EstimationView(StateEstimate Estimate, bool Probe, int Metered, DateTime At);

/// <summary>State estimation for the pages: the meters of the last week correct the model, then the measurements decide.</summary>
public sealed class StateEstimation(AccessGuard guard, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MeterDays = 7;

    public async Task<EstimationView?> EstimateAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var model = engine.Model;
        var scale = new double[model.Buses.Count];
        Array.Fill(scale, 1);
        var metered = 0;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var meters = await MeterReadings.ViewAsync(db, engine, MeterDays);
            foreach (var s in meters.Stations)
                if (s.Reading >= MeterReadings.EnoughReading && s.Ratio is { } r && s.Station.Index < scale.Length)
                {
                    scale[s.Station.Index] = Math.Clamp(r, StateEstimator.MinScale, StateEstimator.MaxScale);
                    metered++;
                }
        }
        var at = engine.Snapshot.Time;
        var (estimate, probe) = await Task.Run(() => engine.EstimateState(scale));
        return new(estimate, probe, metered, at);
    }
}
