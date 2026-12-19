using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

/// <summary>The thermal data of a transformer from its factory test report.</summary>
public sealed class TransformerDataRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    /// <summary>The bus of the station or the substation.</summary>
    public string Station { get; set; } = "";
    public double? RatedKva { get; set; }
    public double OilRise { get; set; }
    public double LossRatio { get; set; }
    public double OilExponent { get; set; }
    public double WindingExponent { get; set; }
    public double HotSpotGradient { get; set; }
    public double OilHours { get; set; }
    public string Report { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";

    public TransformerThermal Thermal => new(OilRise, LossRatio, OilExponent, WindingExponent, HotSpotGradient, OilHours, RatedKva, Known: true);
    public TransformerLine Line => new(0, Station, RatedKva, OilRise, LossRatio, OilExponent, WindingExponent, HotSpotGradient, OilHours, Report);
}

public sealed record TransformerDataView(IReadOnlyList<TransformerDataRow> Rows, int Stations, int Substations);

/// <summary>Enters, imports and exports the thermal data of transformers, and hands them to the engine.</summary>
public sealed class TransformerDesk(AccessGuard guard, GridHost host, IDbContextFactory<DmsDb> factory)
{
    /// <summary>Changes with every save, so that the watch over the sensors takes the data again.</summary>
    public static int Version;

    public async Task<TransformerDataView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        var engine = host.Current;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.TransformerData.AsNoTracking().Where(t => t.Scope == engine.Scope).OrderBy(t => t.Station).ToListAsync();
        var substations = engine.Model.Substations.Select(s => engine.Model.Buses[s.Bus].Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(rows, rows.Count(r => !substations.Contains(r.Station)), rows.Count(r => substations.Contains(r.Station)));
    }

    public async Task<CommandResult> SaveAsync(TransformerLine line)
    {
        if (await guard.RequireAsync([Roles.Administrator, Roles.Dispatcher]) is not { } user) return new(false, L("Podatke transformatora upisuje dispečer ili administrator."));
        var engine = host.Current;
        if (Problem(engine.Model, line) is { } problem) return new(false, problem);
        await using var db = await factory.CreateDbContextAsync();
        Apply(db, engine.Scope, [line], user.UserName!);
        await db.SaveChangesAsync();
        Interlocked.Increment(ref Version);
        host.Audit(user.UserName!, L($"Podaci transformatora {line.Station}: porast ulja {line.OilRise} K, R {line.LossRatio}, x {line.OilExponent}, y {line.WindingExponent}, H·gr {line.HotSpotGradient} K, τ {line.OilHours} h"));
        return new(true, L($"Podaci transformatora {line.Station} su upisani."));
    }

    public async Task<CommandResult> RemoveAsync(int id)
    {
        if (await guard.RequireAsync([Roles.Administrator, Roles.Dispatcher]) is not { } user) return new(false, L("Podatke transformatora briše dispečer ili administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var scope = host.Current.Scope;
        if (await db.TransformerData.FirstOrDefaultAsync(t => t.Id == id && t.Scope == scope) is not { } row) return new(false, L("Podatak ne postoji."));
        db.TransformerData.Remove(row);
        await db.SaveChangesAsync();
        Interlocked.Increment(ref Version);
        host.Audit(user.UserName!, L($"Obrisani podaci transformatora {row.Station}; računa se sa uobičajenim vrednostima"));
        return new(true, L($"Transformator {row.Station} se računa sa uobičajenim vrednostima."));
    }

    public async Task<(CommandResult Result, IReadOnlyList<ImportMessage> Messages)> ImportAsync(Stream file, string name)
    {
        if (await guard.RequireAsync([Roles.Administrator, Roles.Dispatcher]) is not { } user) return (new(false, L("Podatke transformatora uvozi dispečer ili administrator.")), []);
        var (lines, messages) = ExcelTransformers.Import(file);
        if (lines is null) return (new(false, L("Fajl ima greške; ništa nije uvezeno.")), messages);
        var engine = host.Current;
        var problems = lines.Select(l => (l, Problem(engine.Model, l))).Where(x => x.Item2 is not null)
            .Select(x => new ImportMessage(MessageLevel.Error, L($"Transformatori, red {x.l.Row}"), x.Item2!)).ToList();
        if (problems.Count > 0) return (new(false, L("Fajl ima greške; ništa nije uvezeno.")), [.. messages, .. problems]);
        await using var db = await factory.CreateDbContextAsync();
        Apply(db, engine.Scope, lines, user.UserName!);
        await db.SaveChangesAsync();
        Interlocked.Increment(ref Version);
        host.Audit(user.UserName!, L($"Uvezeni podaci {lines.Count} transformatora iz {name}"));
        return (new(true, L($"Uvezeni su podaci {lines.Count} transformatora.")), messages);
    }

    public async Task<byte[]?> ExportAsync()
    {
        if (await ViewAsync() is not { } view) return null;
        return ExcelTransformers.Export(view.Rows.Select(r => r.Line));
    }

    private static string? Problem(GridModel model, TransformerLine l) =>
        !model.Buses.Any(b => string.Equals(b.Id, l.Station, StringComparison.OrdinalIgnoreCase)) ? L($"Stanica „{l.Station}“ ne postoji u mreži.")
        : new TransformerThermal(l.OilRise, l.LossRatio, l.OilExponent, l.WindingExponent, l.HotSpotGradient, l.OilHours, l.RatedKva).Problem() is { } p ? L($"{l.Station}: {p}.") : null;

    private static void Apply(DmsDb db, string scope, IEnumerable<TransformerLine> lines, string user)
    {
        var stations = lines.Select(l => l.Station).ToList();
        var existing = db.TransformerData.Where(t => t.Scope == scope && stations.Contains(t.Station)).ToDictionary(t => t.Station, StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines)
        {
            if (!existing.TryGetValue(l.Station, out var row)) db.TransformerData.Add(row = existing[l.Station] = new TransformerDataRow { Scope = scope, Station = l.Station });
            (row.RatedKva, row.OilRise, row.LossRatio, row.OilExponent, row.WindingExponent, row.HotSpotGradient, row.OilHours, row.Report, row.UpdatedAt, row.UpdatedBy) =
                (l.RatedKva, l.OilRise, l.LossRatio, l.OilExponent, l.WindingExponent, l.HotSpotGradient, l.OilHours, l.Report, DateTime.UtcNow, user);
        }
    }

    /// <summary>The data for the engine, by bus.</summary>
    public static async Task<Dictionary<int, TransformerThermal>> ThermalAsync(DmsDb db, GridModel model, string scope, CancellationToken cancel = default)
    {
        var buses = model.Buses.ToDictionary(b => b.Id, b => b.Index, StringComparer.OrdinalIgnoreCase);
        var rows = await db.TransformerData.AsNoTracking().Where(t => t.Scope == scope).ToListAsync(cancel);
        return rows.Where(r => buses.ContainsKey(r.Station)).ToDictionary(r => buses[r.Station], r => r.Thermal);
    }

    /// <summary>Usual sizes of distribution transformers, kVA.</summary>
    public static readonly double[] UsualKva = [50, 100, 160, 250, 400, 630, 1000, 1250, 1600, 2000, 2500];

    /// <summary>The smallest usual size that carries the peak of the station at 80%: distribution transformers are chosen so.</summary>
    public static double EstimateKva(Bus station)
    {
        var peak = station.PeakKw / Math.Max(0.5, station.PowerFactor) / 0.8;
        return UsualKva.FirstOrDefault(k => k >= peak, UsualKva[^1]);
    }
}
