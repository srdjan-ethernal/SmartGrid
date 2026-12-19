using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum GisStatus { Open, Accepted, Rejected, Applied, Gone }

/// <summary>A difference between the network and the GIS, waiting for a decision or decided.</summary>
public sealed class GisDifferenceRow
{
    public int Id { get; set; }
    public GisDifferenceKind Kind { get; set; }
    public string Element { get; set; } = "";
    public string Ours { get; set; } = "";
    public string Theirs { get; set; } = "";
    /// <summary>JSON of the numbers that are taken over.</summary>
    public string Data { get; set; } = "[]";
    public bool CanApply { get; set; }
    public GisStatus Status { get; set; }
    public DateTime FoundAt { get; set; }
    public DateTime SeenAt { get; set; }
    public string DecidedBy { get; set; } = "";
    public DateTime? DecidedAt { get; set; }
    /// <summary>The version of the network that took the difference over.</summary>
    public int? NetworkId { get; set; }

    public string Key => $"{Kind}|{Element}|{Theirs}";
    public GisDifference Difference => new(Kind, Element, Ours, Theirs, JsonSerializer.Deserialize<double[]>(Data) ?? [], CanApply);
}

/// <summary>One comparison with an export of the GIS.</summary>
public sealed class GisCheckRow
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public string File { get; set; } = "";
    public DateTime? FileTime { get; set; }
    public string By { get; set; } = "";
    public int Features { get; set; }
    public int Found { get; set; }
    public int New { get; set; }
    public string Note { get; set; } = "";
}

public sealed record GisView(IReadOnlyList<GisCheckRow> Checks, IReadOnlyList<GisDifferenceRow> Open, IReadOnlyList<GisDifferenceRow> Accepted,
    IReadOnlyList<GisDifferenceRow> Decided, string? Folder);

public static class GisChecks
{
    public const int MaxFile = 200 * 1024 * 1024;

    public static string Text(this GisDifferenceKind kind) => kind switch
    {
        GisDifferenceKind.OnlyInGis => L("Ima je samo u GIS-u"),
        GisDifferenceKind.OnlyInNetwork => L("Nema je u GIS-u"),
        GisDifferenceKind.Name => L("Naziv"),
        GisDifferenceKind.Position => L("Mesto na mapi"),
        GisDifferenceKind.Length => L("Dužina"),
        GisDifferenceKind.Route => L("Trasa"),
        _ => L("Drugi krajevi deonice"),
    };

    public static string Text(this GisStatus status) => status switch
    {
        GisStatus.Open => L("čeka odluku"), GisStatus.Accepted => L("prihvaćeno"), GisStatus.Rejected => L("odbijeno, GIS treba ispraviti"),
        GisStatus.Applied => L("preuzeto u verziju mreže"), _ => L("više se ne javlja"),
    };

    /// <summary>
    /// Compares the network in use with the export and keeps the list current: what is found again stays as it was decided,
    /// a rejected difference is not offered again, and an open one that is no longer found is closed.
    /// </summary>
    public static async Task<(bool Ok, string Message)> RunAsync(DmsDb db, GridModel network, Stream file, string name, DateTime? fileTime, string by)
    {
        var (features, problems) = GisReconciliation.Read(file);
        if (features.Count == 0) return (false, problems.FirstOrDefault() ?? L("U izvozu nema nijedne stanice ni deonice."));
        var (differences, note) = await Task.Run(() => GisReconciliation.Compare(network, features));
        var now = DateTime.Now;
        var known = (await db.GisDifferences.Where(d => d.Status != GisStatus.Gone && d.Status != GisStatus.Applied).ToListAsync()).ToLookup(d => d.Key);
        var found = differences.Select(d => d.Key).ToHashSet();
        var added = 0;
        foreach (var d in differences)
        {
            if (known[d.Key].FirstOrDefault() is { } row) { row.SeenAt = now; continue; }
            db.GisDifferences.Add(new()
            {
                Kind = d.Kind, Element = d.Element, Ours = d.Ours, Theirs = d.Theirs, Data = JsonSerializer.Serialize(d.Data), CanApply = d.CanApply,
                Status = GisStatus.Open, FoundAt = now, SeenAt = now,
            });
            added++;
        }
        foreach (var row in known.SelectMany(g => g).Where(r => r.Status is GisStatus.Open or GisStatus.Accepted && !found.Contains(r.Key))) row.Status = GisStatus.Gone;
        var text = string.Join(" ", new[] { note }.Concat(problems.Take(5)).OfType<string>());
        db.GisChecks.Add(new() { At = now, File = name, FileTime = fileTime, By = by, Features = features.Count, Found = differences.Count, New = added, Note = text.Length > 2000 ? text[..2000] : text });
        await db.SaveChangesAsync();
        return (true, L($"Upoređeno {features.Count} objekata iz GIS-a: razlika {differences.Count}, novih {added}.") + (note is null ? "" : " " + note));
    }
}

/// <summary>For the page.</summary>
public sealed class GisDesk(AccessGuard guard, GridHost host, IDbContextFactory<DmsDb> factory, NetworkAdministration networks, IConfiguration configuration)
{
    public async Task<GisView?> ViewAsync()
    {
        if (await guard.RequireAsync(Roles.Operators) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var checks = await db.GisChecks.AsNoTracking().OrderByDescending(c => c.Id).Take(10).ToListAsync();
        var rows = await db.GisDifferences.AsNoTracking().Where(d => d.Status != GisStatus.Gone).OrderBy(d => d.Kind).ThenBy(d => d.Element).ToListAsync();
        return new(checks, [.. rows.Where(r => r.Status == GisStatus.Open)], [.. rows.Where(r => r.Status == GisStatus.Accepted)],
            [.. rows.Where(r => r.Status is GisStatus.Rejected or GisStatus.Applied).OrderByDescending(r => r.DecidedAt).Take(200)], configuration["Gis:Folder"]);
    }

    public async Task<CommandResult> CheckAsync(Stream file, string name)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Izvoz iz GIS-a upoređuje administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var (ok, message) = await GisChecks.RunAsync(db, host.World.Network, file, name, null, admin.UserName!);
        if (ok) host.Audit(admin.UserName!, L($"Upoređena mreža sa izvozom iz GIS-a {name}"));
        return new(ok, message);
    }

    /// <summary>The dispatcher or the administrator says whether the GIS is right. Only open differences are decided.</summary>
    public async Task<CommandResult> DecideAsync(IReadOnlyCollection<int> ids, bool accept)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, L("Razlike odobrava dispečer ili administrator."));
        if (ids.Count == 0) return new(false, L("Nije izabrana nijedna razlika."));
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.GisDifferences.Where(d => ids.Contains(d.Id) && d.Status == GisStatus.Open).ToListAsync();
        foreach (var r in rows) (r.Status, r.DecidedBy, r.DecidedAt) = (accept ? GisStatus.Accepted : GisStatus.Rejected, user.UserName!, DateTime.Now);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, L($"GIS: {(accept ? L("prihvaćeno") : L("odbijeno"))} razlika {rows.Count}"));
        return new(true, L($"{(accept ? L("Prihvaćeno") : L("Odbijeno"))}: {rows.Count}.") + (accept && rows.Any(r => !r.CanApply) ? L(" Razlike koje traže novi uvoz mreže su zapisane kao prihvaćene, ali se ne preuzimaju same.") : ""));
    }

    /// <summary>The accepted differences that can be taken over become a new version of the network, which goes through approval.</summary>
    public async Task<NetworkResult> MakeVersionAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return new(false, L("Verziju mreže pravi administrator."));
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.GisDifferences.Where(d => d.Status == GisStatus.Accepted && d.CanApply).ToListAsync();
        if (rows.Count == 0) return new(false, L("Nema prihvaćenih razlika koje mogu da se preuzmu."));
        var model = GisReconciliation.Apply(host.World.Network, [.. rows.Select(r => r.Difference)]);
        var result = await networks.ImportAsync(model, L($"Usklađivanje sa GIS-om, razlika {rows.Count}"));
        if (!result.Ok) return result;
        foreach (var r in rows) (r.Status, r.NetworkId) = (GisStatus.Applied, result.Id);
        await db.SaveChangesAsync();
        return result with { Message = L($"Napravljena je verzija mreže {result.Id} sa {rows.Count} preuzetih razlika. Pošalji je na odobravanje na strani Verzije mreže.") };
    }
}

/// <summary>
/// Looks into the folder where the GIS leaves its export (Gis:Folder) and compares every new export with the network in use.
/// Off when no folder is set.
/// </summary>
public sealed class GisWatch(IDbContextFactory<DmsDb> factory, GridHost host, IConfiguration configuration, ILogger<GisWatch> logger) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);
    public const string User = "GIS";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration["Gis:Folder"] is not { Length: > 0 } folder) return;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await CheckAsync(folder, stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(ex, "The GIS export could not be compared"); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>The newest export, if it is newer than the last one compared.</summary>
    public async Task<bool> CheckAsync(string folder, CancellationToken stop = default)
    {
        if (!Directory.Exists(folder)) return false;
        var file = new DirectoryInfo(folder).EnumerateFiles("*.*").Where(f => f.Extension is ".geojson" or ".json")
            .OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
        if (file is null || file.Length > GisChecks.MaxFile) return false;
        await using var db = await factory.CreateDbContextAsync(stop);
        var last = await db.GisChecks.Where(c => c.By == User).OrderByDescending(c => c.Id).Select(c => c.FileTime).FirstOrDefaultAsync(stop);
        if (last is { } seen && file.LastWriteTime <= seen) return false;
        await using var stream = file.OpenRead();
        var (ok, message) = await GisChecks.RunAsync(db, host.World.Network, stream, file.Name, file.LastWriteTime, User);
        host.Audit(User, L($"Upoređena mreža sa izvozom iz GIS-a {file.Name}: {message}"));
        return ok;
    }
}
