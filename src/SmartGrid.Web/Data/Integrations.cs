using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum SystemKind { Billing, Meters, ContactCenter }

/// <summary>Another system of the utility that talks to this one with its own key.</summary>
public sealed class ExternalSystemRow
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public SystemKind Kind { get; set; }
    /// <summary>Only the hash is kept. The key is shown once, when it is made.</summary>
    public string KeyHash { get; set; } = "";
    public bool Active { get; set; } = true;
    /// <summary>How long it may be silent before people are told. 0 for a system that speaks only when it has something to say.</summary>
    public int StaleMinutes { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? LastSeenAt { get; set; }
    /// <summary>Records in the last accepted request.</summary>
    public int LastCount { get; set; }
    public DateTime? LastErrorAt { get; set; }
    public string LastError { get; set; } = "";
}

/// <summary>A metering point from the billing system and the station that supplies it.</summary>
public sealed class MeteringPointRow
{
    public string Number { get; set; } = "";
    public string Station { get; set; } = "";
}

public enum MeterSignal { PowerOff, PowerOn }

/// <summary>What a smart meter said. Rows are only ever added.</summary>
public sealed class MeterEventRow
{
    public long Id { get; set; }
    public string Number { get; set; } = "";
    public string Station { get; set; } = "";
    public MeterSignal Signal { get; set; }
    /// <summary>When the meter saw it, in local time.</summary>
    public DateTime At { get; set; }
    public DateTime ReceivedAt { get; set; }
    public int SystemId { get; set; }
}

/// <summary>The latest thing a meter said. Older messages that arrive late do not change it.</summary>
public sealed class MeterStateRow
{
    public string Number { get; set; } = "";
    public string Station { get; set; } = "";
    public bool Dark { get; set; }
    public DateTime Since { get; set; }
}

public static class IntegrationTexts
{
    public static string Text(this SystemKind kind) => kind switch
    {
        SystemKind.Billing => "Obračun i merna mesta",
        SystemKind.Meters => "Pametna brojila",
        _ => "Kontakt centar",
    };

    /// <summary>What is usual: billing sends the list daily, meters report often, a contact centre only when somebody calls.</summary>
    public static int DefaultStaleMinutes(this SystemKind kind) => kind switch
    {
        SystemKind.Billing => 2 * 24 * 60,
        SystemKind.Meters => 60,
        _ => 0,
    };
}

/// <param name="Silent">Set when it has not been heard of for longer than agreed.</param>
public sealed record SystemHealth(ExternalSystemRow System, bool Silent)
{
    public static SystemHealth Of(ExternalSystemRow s, DateTime utcNow) =>
        new(s, s is { Active: true, StaleMinutes: > 0 } && (s.LastSeenAt is not { } seen || utcNow - seen > TimeSpan.FromMinutes(s.StaleMinutes)));

    public string State => !System.Active ? "Isključen" : System.LastSeenAt is null ? "Još se nije javio"
        : Silent ? $"Ne javlja se od {Labels.Time(System.LastSeenAt.Value.ToLocalTime())}" : "Radi";
}

/// <param name="Unknown">Stations of the list that are not in the network, the first few.</param>
public sealed record PointsResult(bool Ok, string Message, int Stored = 0, int Skipped = 0, IReadOnlyList<string>? Unknown = null);

/// <summary>Meters of one station: how many there are and how many have no voltage now.</summary>
public sealed record StationMeters(int Meters, int Dark, DateTime? DarkSince);

/// <summary>What the meters say about a station that has voltage.</summary>
/// <param name="Switch">The common switch when several stations of one feeder are concerned, -1 for one station.</param>
public sealed record MeterAlert(int Feeder, int Switch, IReadOnlyList<int> Stations, int Dark, DateTime Since);

/// <summary>Everything about the meters that pages need.</summary>
public sealed record MeterPicture(int Points, IReadOnlyDictionary<string, StationMeters> Stations, SystemHealth? Feed)
{
    public static readonly MeterPicture Empty = new(0, new Dictionary<string, StationMeters>(), null);

    public StationMeters Of(string station) => Stations.GetValueOrDefault(station) ?? new(0, 0, null);
}

/// <summary>Rules about the data of other systems, shared by the pages and by the interface those systems use.</summary>
public static class Integration
{
    /// <summary>So many dark meters in a station with voltage are no longer somebody's own fuse.</summary>
    public const int MetersForStation = CallAnalysis.CallsForStation;
    public const int MaxNameLength = 80;

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string key) => CenterExchange.Hash(key);

    /// <summary>Replaces the whole list. Points whose station is not in the network are left out and named.</summary>
    public static async Task<PointsResult> ReplacePointsAsync(DmsDb db, GridModel model, IEnumerable<(string Number, string Station)> lines)
    {
        var stations = model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Id, b => b.Id, StringComparer.OrdinalIgnoreCase);
        var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var (rawNumber, rawStation) in lines)
        {
            var (number, station) = (OutageDesk.Clip(rawNumber, 40), OutageDesk.Clip(rawStation, 60));
            if (number == "") return new(false, "Svako merno mesto mora da ima broj.");
            if (!wanted.TryAdd(number, "")) return new(false, $"Merno mesto {number} se ponavlja.");
            if (stations.TryGetValue(station, out var id)) wanted[number] = id;
            else
            {
                wanted.Remove(number);
                unknown.Add(station);
                skipped++;
            }
        }
        var existing = await db.MeteringPoints.ToDictionaryAsync(p => p.Number, StringComparer.OrdinalIgnoreCase);
        foreach (var (number, station) in wanted)
        {
            if (!existing.Remove(number, out var row)) db.MeteringPoints.Add(new() { Number = number, Station = station });
            else if (row.Station != station) row.Station = station;
        }
        db.MeteringPoints.RemoveRange(existing.Values);
        // A meter that is no longer on the list says nothing about the network. One that moved belongs to its new station.
        var gone = existing.Keys.ToList();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.SaveChangesAsync();
        foreach (var chunk in gone.Chunk(1000)) await db.MeterStates.Where(s => chunk.Contains(s.Number)).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlRawAsync(db.Database.IsNpgsql()
            ? "UPDATE \"MeterStates\" AS s SET \"Station\" = p.\"Station\" FROM \"MeteringPoints\" AS p WHERE p.\"Number\" = s.\"Number\" AND p.\"Station\" <> s.\"Station\""
            : "UPDATE MeterStates SET Station = (SELECT p.Station FROM MeteringPoints AS p WHERE p.Number = MeterStates.Number) WHERE Station <> (SELECT p.Station FROM MeteringPoints AS p WHERE p.Number = MeterStates.Number)");
        await transaction.CommitAsync();
        return new(true, $"Merna mesta su uvezena: {wanted.Count:N0}." + (skipped > 0 ? $" Bez stanice u mreži ostalo je {skipped:N0}." : ""),
            wanted.Count, skipped, [.. unknown.Take(20)]);
    }

    public static async Task<MeterPicture> PictureAsync(DmsDb db, DateTime utcNow)
    {
        var points = await db.MeteringPoints.CountAsync();
        var feed = await db.ExternalSystems.AsNoTracking().Where(s => s.Kind == SystemKind.Meters && s.Active).OrderBy(s => s.Id).FirstOrDefaultAsync();
        if (points == 0) return MeterPicture.Empty with { Feed = feed is null ? null : SystemHealth.Of(feed, utcNow) };
        var meters = await db.MeteringPoints.GroupBy(p => p.Station).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var dark = (await db.MeterStates.Where(s => s.Dark).GroupBy(s => s.Station).Select(g => new { g.Key, Count = g.Count(), Since = g.Min(s => s.Since) }).ToListAsync())
            .ToDictionary(d => d.Key);
        var stations = meters.ToDictionary(m => m.Key, m => dark.TryGetValue(m.Key, out var d) ? new StationMeters(m.Count, d.Count, d.Since) : new StationMeters(m.Count, 0, null),
            StringComparer.OrdinalIgnoreCase);
        return new(points, stations, feed is null ? null : SystemHealth.Of(feed, utcNow));
    }

    /// <summary>
    /// Stations with voltage whose meters say otherwise. Several of them on one feeder point to a switch whose position
    /// the system does not know. Stations with an outage already recorded in the low-voltage network are left out.
    /// </summary>
    public static IReadOnlyList<MeterAlert> Alerts(GridModel model, Topology topology, MeterPicture picture, IReadOnlySet<string> reported)
    {
        var counts = new Dictionary<int, int>();
        var since = new Dictionary<int, DateTime>();
        foreach (var bus in model.Buses)
        {
            if (bus.IsSource || !topology.IsLive(bus.Index) || reported.Contains(bus.Id)) continue;
            if (picture.Stations.GetValueOrDefault(bus.Id) is not { Dark: >= MetersForStation, DarkSince: { } from } m) continue;
            (counts[bus.Index], since[bus.Index]) = (m.Dark, from);
        }
        return [.. CallAnalysis.Suspect(model, topology, counts)
            .Select(c => new MeterAlert(c.Feeder, c.Switch, c.Stations, c.Calls, c.Stations.Min(s => since[s])))];
    }

    /// <summary>Meters of these stations that went dark before the time and have not come back.</summary>
    public static async Task<IReadOnlyList<MeterStateRow>> StillDarkAsync(DmsDb db, IReadOnlyCollection<string> stations, DateTime before) =>
        await db.MeterStates.AsNoTracking().Where(s => s.Dark && s.Since <= before && stations.Contains(s.Station))
            .OrderBy(s => s.Station).ThenBy(s => s.Number).Take(200).ToListAsync();
}

/// <summary>Connections with other systems: their keys, how they are doing, and the list of metering points.</summary>
public sealed class IntegrationDesk(AccessGuard guard, GridHost host, WorkFeed feed, IDbContextFactory<DmsDb> factory, TimeProvider clock)
{
    private static readonly CommandResult Denied = new(false, "Veze sa drugim sistemima menja administrator.");

    /// <param name="Key">A new key, returned only once.</param>
    public sealed record Result(bool Ok, string Message, string? Key = null);

    public async Task<IReadOnlyList<SystemHealth>> SystemsAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        var now = clock.GetUtcNow().UtcDateTime;
        return [.. (await db.ExternalSystems.AsNoTracking().OrderBy(s => s.Kind).ThenBy(s => s.Name).ToListAsync()).Select(s => SystemHealth.Of(s, now))];
    }

    public async Task<MeterPicture> MetersAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return MeterPicture.Empty;
        await using var db = await factory.CreateDbContextAsync();
        return await Integration.PictureAsync(db, clock.GetUtcNow().UtcDateTime);
    }

    /// <summary>Stations whose meters say there is an outage in the low-voltage network.</summary>
    public async Task<(MeterPicture Picture, IReadOnlyList<MeterAlert> Alerts)> AlertsAsync()
    {
        var picture = await MetersAsync();
        if (picture.Points == 0) return (picture, []);
        var engine = host.Current;
        var scope = engine.Scope;
        await using var db = await factory.CreateDbContextAsync();
        var reported = (await db.Outages.Where(o => o.Scope == scope && o.Origin == OutageOrigin.Reported && o.EndedAt == null).Select(o => o.Device).ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (picture, Integration.Alerts(engine.Model, engine.Snapshot.Topology, picture, reported));
    }

    public async Task<IReadOnlyList<MeterStateRow>> StillDarkAsync(OutageRow outage)
    {
        if (outage.EndedAt is not { } end || await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await Integration.StillDarkAsync(db, [.. outage.Stations.Select(s => s.Station).Distinct()], end);
    }

    public Task<Result> AddAsync(string name, SystemKind kind, int staleMinutes) => AdminAsync(async (db, admin) =>
    {
        name = OutageDesk.Clip(name, Integration.MaxNameLength);
        if (name == "") return new(false, "Upiši naziv sistema.");
        if (staleMinutes is < 0 or > 7 * 24 * 60) return new(false, "Dozvoljeno ćutanje je od 0 do 10.080 minuta (sedam dana).");
        if (await db.ExternalSystems.AnyAsync(s => s.Name == name)) return new(false, $"Sistem „{name}“ već postoji.");
        var key = Integration.NewKey();
        db.ExternalSystems.Add(new()
        {
            Name = name, Kind = kind, KeyHash = Integration.Hash(key), StaleMinutes = staleMinutes, CreatedAt = clock.GetUtcNow().UtcDateTime, CreatedBy = admin,
        });
        await db.SaveChangesAsync();
        host.Audit(admin, $"Dodat spoljni sistem {name} ({kind.Text()})");
        return new(true, $"Sistem „{name}“ je dodat. Ključ se prikazuje samo sada.", key);
    });

    public Task<Result> NewKeyAsync(int id) => ChangeAsync(id, "izdat novi ključ", s =>
    {
        var key = Integration.NewKey();
        s.KeyHash = Integration.Hash(key);
        return new(true, $"Novi ključ za „{s.Name}“. Stari više ne važi. Ključ se prikazuje samo sada.", key);
    });

    public Task<Result> SetActiveAsync(int id, bool active) => ChangeAsync(id, active ? "uključen" : "isključen", s =>
    {
        s.Active = active;
        return new(true, active ? $"„{s.Name}“ je uključen." : $"„{s.Name}“ je isključen. Njegov ključ ne važi dok se ponovo ne uključi.");
    });

    public Task<Result> SetStaleAsync(int id, int minutes) => minutes is < 0 or > 7 * 24 * 60
        ? Task.FromResult(new Result(false, "Dozvoljeno ćutanje je od 0 do 10.080 minuta (sedam dana)."))
        : ChangeAsync(id, $"dozvoljeno ćutanje {minutes} min", s =>
        {
            s.StaleMinutes = minutes;
            return new(true, "Sačuvano.");
        });

    public Task<Result> ImportPointsAsync(IReadOnlyList<MeteringLine> lines, string fileName) => AdminAsync(async (db, admin) =>
    {
        var result = await Integration.ReplacePointsAsync(db, host.Current.Model, lines.Select(l => (l.Number, l.Station)));
        if (result.Ok)
        {
            host.Audit(admin, $"Uvezena merna mesta iz {OutageDesk.Clip(fileName, 100)}: {result.Stored}, bez stanice {result.Skipped}");
            feed.Notify();
        }
        return new(result.Ok, result.Message + (result.Unknown is { Count: > 0 } u ? $" Stanice kojih nema: {string.Join(", ", u)}." : ""));
    });

    public async Task<byte[]?> PointsFileAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.MeteringPoints.AsNoTracking().OrderBy(p => p.Station).ThenBy(p => p.Number).ToListAsync();
        return ExcelMeteringPoints.Export(rows.Select((p, i) => new MeteringLine(i + 2, p.Number, p.Station)));
    }

    /// <summary>Stations whose number of metering points differs most from the number of customers in the network.</summary>
    public async Task<IReadOnlyList<(Bus Station, int Meters)>> DifferencesAsync(int count)
    {
        var picture = await MetersAsync();
        if (picture.Points == 0) return [];
        return [.. host.Current.Model.Buses.Where(b => !b.IsSource)
            .Select(b => (Station: b, Meters: picture.Of(b.Id).Meters)).Where(x => x.Meters != x.Station.Customers)
            .OrderByDescending(x => Math.Abs(x.Meters - x.Station.Customers)).Take(count)];
    }

    private Task<Result> ChangeAsync(int id, string what, Func<ExternalSystemRow, Result> change) => AdminAsync(async (db, admin) =>
    {
        if (await db.ExternalSystems.FindAsync(id) is not { } system) return new(false, "Sistem ne postoji.");
        var result = change(system);
        if (!result.Ok) return result;
        await db.SaveChangesAsync();
        host.Audit(admin, $"Spoljni sistem {system.Name}: {what}");
        return result;
    });

    private async Task<Result> AdminAsync(Func<DmsDb, string, Task<Result>> work)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, Denied.Message);
        await using var db = await factory.CreateDbContextAsync();
        return await work(db, admin.UserName!);
    }
}
