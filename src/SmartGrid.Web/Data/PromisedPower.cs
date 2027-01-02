using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;

namespace SmartGrid.Web.Data;

/// <summary>
/// Connections that are approved and not in the network yet. Each was checked as if it were the only one, so without this the same
/// free capacity could be promised twice.
/// </summary>
public static class PromisedPower
{
    /// <summary>Without reinforcement only so much was possible, and the conditions hold it there.</summary>
    public static double Kw(ConnectionRequestRow r) => r is { Fits: false, LargestKw: { } largest } ? Math.Min(r.Kw, largest) : r.Kw;

    /// <returns>Those behind the same transformer that weigh on the same hour: loads in winter, plants in summer.</returns>
    public static async Task<IReadOnlyList<ConnectionRequestRow>> FindAsync(DmsDb db, GridEngine engine, ConnectionRequestRow request) =>
        Near(engine.Model, Topology.Trace(engine.Model, engine.Model.NormalState()), request, await ApprovedAsync(db, engine.Scope));

    private static async Task<IReadOnlyList<ConnectionRequestRow>> ApprovedAsync(DmsDb db, string scope)
    {
        // A network put into operation later may have them already.
        var renewed = await db.NetworkLog.AsNoTracking().Where(l => l.Action == NetworkAction.Activated).MaxAsync(l => (DateTime?)l.At) ?? DateTime.MinValue;
        return await db.ConnectionRequests.AsNoTracking().Where(r => r.Scope == scope && r.Status == ConnectionStatus.Approved && r.DecidedAt != null && r.DecidedAt > renewed).OrderBy(r => r.Id).ToListAsync();
    }

    private static IReadOnlyList<ConnectionRequestRow> Near(GridModel model, Topology normal, ConnectionRequestRow request, IReadOnlyList<ConnectionRequestRow> approved)
    {
        if (Part(request.Station) is not (>= 0 and var part)) return [];
        return [.. approved.Where(r => r.Id != request.Id && r.Kind == ConnectionKind.Plant == (request.Kind == ConnectionKind.Plant) && Kw(r) > 0 && Part(r.Station) == part)];

        int Part(string station) => model.Buses.FirstOrDefault(b => b.Id == station) is { } bus ? normal.NodeSubstation[bus.Index] : -1;
    }

    /// <summary>Requests whose check is older than an approval that took a part of what it had found free.</summary>
    public static async Task<IReadOnlyList<(ConnectionRequestRow Request, IReadOnlyList<ConnectionRequestRow> Since)>> OutdatedAsync(DmsDb db, GridEngine engine)
    {
        var scope = engine.Scope;
        var waiting = await db.ConnectionRequests.AsNoTracking().Where(r => r.Scope == scope && r.Status == ConnectionStatus.Checked && r.CheckedAt != null).OrderBy(r => r.Id).ToListAsync();
        if (waiting.Count == 0) return [];
        var (approved, normal) = (await ApprovedAsync(db, scope), Topology.Trace(engine.Model, engine.Model.NormalState()));
        return [.. waiting.Select(w => (Request: w, Since: (IReadOnlyList<ConnectionRequestRow>)[.. Near(engine.Model, normal, w, approved).Where(a => a.DecidedAt > w.CheckedAt)])).Where(x => x.Since.Count > 0)];
    }

    public static string List(IReadOnlyList<ConnectionRequestRow> rows) => $"{string.Join(", ", rows.Take(10).Select(r => r.Id))}{(rows.Count > 10 ? "…" : "")} ({rows.Sum(Kw):N0} kW)";
}
