using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Import;
using SmartGrid.Web.Regions;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum SystemKind { Billing, Meters, ContactCenter, Weather, Transmission }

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

/// <summary>A metering point from the billing system and what supplies it.</summary>
public sealed class MeteringPointRow
{
    public string Number { get; set; } = "";
    public string Station { get; set; } = "";
    /// <summary>The 0.4 kV feeder of the station, empty when it is not known.</summary>
    public string LowFeeder { get; set; } = "";
    /// <summary>Place of the connection on the map, in the units of the network. Null when it is not known.</summary>
    public double? MapX { get; set; }
    public double? MapY { get; set; }
    /// <summary>L1, L2, L3, or 3F for a three-phase point; empty when it is not known. See <see cref="PhaseBalance"/>.</summary>
    public string Phase { get; set; } = "";
}

/// <summary>Where a station supplies, for announcements. The same for every mode of work.</summary>
public sealed class StationAreaRow
{
    public string Station { get; set; } = "";
    public string Place { get; set; } = "";
    /// <summary>Separated by commas; empty for the whole settlement.</summary>
    public string Streets { get; set; } = "";
}

/// <summary>An institution or company that must be told about an outage on its own.</summary>
public sealed class KeyCustomerRow
{
    public int Id { get; set; }
    public string Station { get; set; } = "";
    public string Name { get; set; } = "";
    public KeyCustomerKind Kind { get; set; }
    public string Contact { get; set; } = "";
}

/// <param name="Tamper">The meter says somebody has opened it or held a magnet to it.</param>
public enum MeterSignal { PowerOff, PowerOn, Tamper }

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
        SystemKind.Billing => L("Obračun i merna mesta"),
        SystemKind.Meters => L("Pametna brojila"),
        SystemKind.Weather => L("Prognoza vremena"),
        SystemKind.Transmission => L("Operator prenosnog sistema (EMS)"),
        _ => L("Kontakt centar"),
    };

    /// <summary>What is usual: billing sends the list daily, meters report often, a contact centre only when somebody calls.</summary>
    public static int DefaultStaleMinutes(this SystemKind kind) => kind switch
    {
        SystemKind.Billing => 2 * 24 * 60,
        SystemKind.Meters => 60,
        SystemKind.Weather => 12 * 60,
        _ => 0,
    };
}

/// <param name="Silent">Set when it has not been heard of for longer than agreed.</param>
public sealed record SystemHealth(ExternalSystemRow System, bool Silent)
{
    public static SystemHealth Of(ExternalSystemRow s, DateTime utcNow) =>
        new(s, s is { Active: true, StaleMinutes: > 0 } && (s.LastSeenAt is not { } seen || utcNow - seen > TimeSpan.FromMinutes(s.StaleMinutes)));

    public string State => !System.Active ? L("Isključen") : System.LastSeenAt is null ? L("Još se nije javio")
        : Silent ? L($"Ne javlja se od {Labels.Time(System.LastSeenAt.Value.ToLocalTime())}") : L("Radi");
}

/// <param name="Unknown">Stations of the list that are not in the network, the first few.</param>
/// <param name="WithoutFeeder">Stored points for which the list names no 0.4 kV feeder.</param>
/// <param name="UnknownFeeders">Feeders of the list that are not in the network, the first few. Their points are stored with them all the same.</param>
public sealed record PointsResult(bool Ok, string Message, int Stored = 0, int Skipped = 0, IReadOnlyList<string>? Unknown = null,
    int WithoutFeeder = 0, IReadOnlyList<string>? UnknownFeeders = null);

/// <summary>Meters of one station: how many there are and how many have no voltage now.</summary>
public sealed record StationMeters(int Meters, int Dark, DateTime? DarkSince);

/// <summary>What the meters say about a station that has voltage.</summary>
/// <param name="Switch">The common switch when several stations of one feeder are concerned, -1 for one station.</param>
/// <param name="LowFeeders">For one station, dark meters by 0.4 kV feeder. An empty one stands for those that are not known.</param>
public sealed record MeterAlert(int Feeder, int Switch, IReadOnlyList<int> Stations, int Dark, DateTime Since, IReadOnlyDictionary<string, int> LowFeeders);

/// <summary>Dark meters on one 0.4 kV feeder of a station.</summary>
public sealed record DarkFeeder(string Feeder, int Dark, DateTime Since);

/// <summary>A 0.4 kV feeder of a station as it is now.</summary>
/// <param name="Id">Empty for the metering points whose feeder is not known.</param>
/// <param name="InNetwork">False when only the list of metering points mentions it.</param>
/// <param name="OutageId">The open outage recorded for it, or for the whole low-voltage network of the station.</param>
public sealed record LowFeederState(string Id, string Name, double? FuseA, bool InNetwork, int Customers, int Dark, int? OutageId);

/// <summary>Everything about the meters that pages need.</summary>
public sealed record MeterPicture(int Points, IReadOnlyDictionary<string, StationMeters> Stations, SystemHealth? Feed)
{
    public static readonly MeterPicture Empty = new(0, new Dictionary<string, StationMeters>(), null);

    /// <summary>By station, only where some meters are dark.</summary>
    public ILookup<string, DarkFeeder> DarkFeeders { get; init; } = Array.Empty<DarkFeeder>().ToLookup(_ => "");

    public StationMeters Of(string station) => Stations.GetValueOrDefault(station) ?? new(0, 0, null);
}

/// <summary>Rules about the data of other systems, shared by the pages and by the interface those systems use.</summary>
public static class Integration
{
    /// <summary>So many dark meters in a station with voltage are no longer somebody's own fuse.</summary>
    public const int MetersForStation = CallAnalysis.CallsForStation;
    public const int MaxNameLength = 80;
    public const int MaxFeederLength = NetworkBuilder.MaxLowFeederId;

    public static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string key) => CenterExchange.Hash(key);

    /// <summary>
    /// Replaces the whole list. Points whose station is not in the network are left out and named. A feeder that the
    /// network does not know is kept, because those points still lose supply together.
    /// </summary>
    public static async Task<PointsResult> ReplacePointsAsync(DmsDb db, GridModel model, IEnumerable<(string Number, string Station, string Feeder, double? X, double? Y, string Phase)> lines)
    {
        var feeders = model.LowFeeders.GroupBy(f => $"{f.Station}\n{f.Id}", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var strangers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var without = 0;
        var stations = model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Id, b => b.Id, StringComparer.OrdinalIgnoreCase);
        var wanted = new Dictionary<string, (string Station, string Feeder, double? X, double? Y, string Phase)>(StringComparer.OrdinalIgnoreCase);
        var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var (rawNumber, rawStation, rawFeeder, rawX, rawY, rawPhase) in lines)
        {
            var (number, station) = (OutageDesk.Clip(rawNumber, 40), OutageDesk.Clip(rawStation, 60));
            if (number == "") return new(false, L("Svako merno mesto mora da ima broj."));
            if (!wanted.TryAdd(number, ("", "", null, null, ""))) return new(false, L($"Merno mesto {number} se ponavlja."));
            // Half a place, or one that is not a number, is no place.
            var (x, y) = rawX is { } px && rawY is { } py && double.IsFinite(px) && double.IsFinite(py) ? (rawX, rawY) : (null, null);
            if (stations.TryGetValue(station, out var id))
            {
                var feeder = OutageDesk.Clip(rawFeeder, MaxFeederLength);
                if (feeder == "") without++;
                else if (feeders.TryGetValue($"{id}\n{feeder}", out var known)) feeder = known;
                // The same strange name in another case is still the same feeder.
                else if (!strangers.TryAdd($"{id}\n{feeder}", feeder)) feeder = strangers[$"{id}\n{feeder}"];
                wanted[number] = (id, feeder, x, y, PhaseBalance.Text(PhaseBalance.Parse(rawPhase)));
            }
            else
            {
                wanted.Remove(number);
                unknown.Add(station);
                skipped++;
            }
        }
        var existing = await db.MeteringPoints.ToDictionaryAsync(p => p.Number, StringComparer.OrdinalIgnoreCase);
        foreach (var (number, (station, feeder, x, y, phase)) in wanted)
        {
            if (!existing.Remove(number, out var row)) db.MeteringPoints.Add(new() { Number = number, Station = station, LowFeeder = feeder, MapX = x, MapY = y, Phase = phase });
            else if (row.Station != station || row.LowFeeder != feeder || row.MapX != x || row.MapY != y || row.Phase != phase)
                (row.Station, row.LowFeeder, row.MapX, row.MapY, row.Phase) = (station, feeder, x, y, phase);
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
        return new(true, L($"Merna mesta su uvezena: {wanted.Count:N0}.") + (skipped > 0 ? L($" Bez stanice u mreži ostalo je {skipped:N0}.") : ""),
            wanted.Count, skipped, [.. unknown.Take(20)], without, [.. strangers.Keys.Select(k => k.Split('\n')).Select(k => NetworkComparison.LowFeederId(k[0], k[1])).Order().Take(20)]);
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
        var byFeeder = dark.Count == 0 ? [] : await db.MeterStates.Where(s => s.Dark).Join(db.MeteringPoints, s => s.Number, p => p.Number, (s, p) => new { p.Station, p.LowFeeder, s.Since })
            .GroupBy(x => new { x.Station, x.LowFeeder }).Select(g => new { g.Key.Station, g.Key.LowFeeder, Count = g.Count(), Since = g.Min(x => x.Since) }).ToListAsync();
        return new(points, stations, feed is null ? null : SystemHealth.Of(feed, utcNow))
        {
            DarkFeeders = byFeeder.ToLookup(x => x.Station, x => new DarkFeeder(x.LowFeeder, x.Count, x.Since), StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>
    /// Stations with voltage whose meters say otherwise. Several of them on one feeder point to a switch whose position
    /// the system does not know. Feeders with an outage already recorded in the low-voltage network are left out.
    /// </summary>
    /// <param name="reported">By station, the 0.4 kV feeders with an open outage. An empty one stands for the whole station.</param>
    public static IReadOnlyList<MeterAlert> Alerts(GridModel model, Topology topology, MeterPicture picture, ILookup<string, string> reported)
    {
        var feeders = new Dictionary<int, IReadOnlyDictionary<string, int>>();
        var counts = new Dictionary<int, int>();
        var since = new Dictionary<int, DateTime>();
        foreach (var bus in model.Buses)
        {
            if (bus.IsSource || !topology.IsLive(bus.Index)) continue;
            if (picture.Stations.GetValueOrDefault(bus.Id) is not { Dark: >= MetersForStation }) continue;
            var known = reported[bus.Id].ToList();
            if (known.Contains("")) continue;
            // Next to a recorded outage, dark meters on an unknown feeder most likely belong to it.
            var dark = picture.DarkFeeders[bus.Id].Where(d => known.Count == 0 || d.Feeder != "" && !known.Contains(d.Feeder, StringComparer.OrdinalIgnoreCase)).ToList();
            if (dark.Sum(d => d.Dark) is not (>= MetersForStation and var count)) continue;
            (counts[bus.Index], since[bus.Index]) = (count, dark.Min(d => d.Since));
            feeders[bus.Index] = dark.ToDictionary(d => d.Feeder, d => d.Dark);
        }
        return [.. CallAnalysis.Suspect(model, topology, counts)
            .Select(c => new MeterAlert(c.Feeder, c.Switch, c.Stations, c.Calls, c.Stations.Min(s => since[s]), c.Switch < 0 ? feeders[c.Stations[0]] : new Dictionary<string, int>()))];
    }

    /// <summary>
    /// Meters of these stations that went dark before the time and have not come back. Those on a feeder with an outage
    /// that is still open are no secret and are left out.
    /// </summary>
    /// <param name="feeder">Only this 0.4 kV feeder, unless it is empty.</param>
    public static async Task<IReadOnlyList<MeterStateRow>> StillDarkAsync(DmsDb db, string scope, IReadOnlyCollection<string> stations, string feeder, DateTime before)
    {
        var open = await OpenLowAsync(db, scope, stations);
        var dark = await db.MeterStates.AsNoTracking().Where(s => s.Dark && s.Since <= before && stations.Contains(s.Station))
            .Join(db.MeteringPoints, s => s.Number, p => p.Number, (s, p) => new { State = s, p.LowFeeder }).Where(x => feeder == "" || x.LowFeeder == feeder)
            .OrderBy(x => x.State.Station).ThenBy(x => x.State.Number).Take(5000).ToListAsync();
        return [.. dark.Where(x => !open[x.State.Station].Any(o => o.LowFeeder == "" || o.LowFeeder == x.LowFeeder)).Select(x => x.State).Take(200)];
    }

    /// <summary>Open outages of the low-voltage network by station, in all of it or in these stations.</summary>
    public static async Task<ILookup<string, OutageRow>> OpenLowAsync(DmsDb db, string scope, IReadOnlyCollection<string>? stations = null) =>
        (await db.Outages.AsNoTracking().Include(o => o.Stations).Where(o => o.Scope == scope && o.Origin == OutageOrigin.Reported && o.EndedAt == null
            && (stations == null || stations.Contains(o.Device))).OrderBy(o => o.Id).ToListAsync()).ToLookup(o => o.Device, StringComparer.OrdinalIgnoreCase);

    /// <summary>The 0.4 kV feeders of a station, from the network and from the list of metering points.</summary>
    public static async Task<IReadOnlyList<LowFeederState>> LowFeedersAsync(DmsDb db, GridModel model, string scope, string station)
    {
        var points = await db.MeteringPoints.Where(p => p.Station == station).GroupBy(p => p.LowFeeder).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        var dark = await db.MeterStates.Where(s => s.Dark && s.Station == station).Join(db.MeteringPoints, s => s.Number, p => p.Number, (_, p) => p.LowFeeder)
            .GroupBy(f => f).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        var open = (await OpenLowAsync(db, scope, [station]))[station].ToList();
        LowFeederState State(string id, string name, double? fuse, bool inNetwork) => new(id, name, fuse, inNetwork, points.GetValueOrDefault(id), dark.GetValueOrDefault(id),
            open.FirstOrDefault(o => o.LowFeeder == "" || o.LowFeeder == id)?.Id);
        var known = model.LowFeedersOf(station).Select(f => State(f.Id, f.Name, f.FuseA, true)).ToList();
        var others = points.Keys.Where(p => !known.Any(k => k.Id == p)).OrderBy(p => p == "").ThenBy(p => p).Select(p => State(p, "", null, false));
        return [.. known, .. others];
    }
}

/// <summary>Connections with other systems: their keys, how they are doing, and the list of metering points.</summary>
public sealed class IntegrationDesk(AccessGuard guard, GridHost host, WorkFeed feed, IDbContextFactory<DmsDb> factory, TimeProvider clock)
{
    private static CommandResult Denied => new(false, L("Veze sa drugim sistemima menja administrator."));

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
        var reported = (await db.Outages.Where(o => o.Scope == scope && o.Origin == OutageOrigin.Reported && o.EndedAt == null).Select(o => new { o.Device, o.LowFeeder }).ToListAsync())
            .ToLookup(o => o.Device, o => o.LowFeeder, StringComparer.OrdinalIgnoreCase);
        return (picture, Integration.Alerts(engine.Model, engine.Snapshot.Topology, picture, reported));
    }

    public async Task<IReadOnlyList<MeterStateRow>> StillDarkAsync(OutageRow outage)
    {
        if (outage.EndedAt is not { } end || await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await Integration.StillDarkAsync(db, outage.Scope, [.. outage.Stations.Select(s => s.Station).Distinct()], outage.LowFeeder, end);
    }

    /// <summary>
    /// Whether meters that this outage concerns reported the return of voltage after it began. Without it, the silence of
    /// the meters says nothing: perhaps they never reported the loss.
    /// </summary>
    public async Task<bool> ReturnReportedAsync(OutageRow outage)
    {
        if (await guard.RequireAsync(Roles.All) is null) return false;
        await using var db = await factory.CreateDbContextAsync();
        var stations = outage.Stations.Select(s => s.Station).Distinct().ToList();
        return await db.MeterStates.Where(s => !s.Dark && s.Since >= outage.StartedAt && stations.Contains(s.Station))
            .Join(db.MeteringPoints, s => s.Number, p => p.Number, (_, p) => p.LowFeeder).AnyAsync(f => outage.LowFeeder == "" || f == outage.LowFeeder);
    }

    /// <summary>The 0.4 kV feeders of a station, with customers, dark meters and open outages.</summary>
    public async Task<IReadOnlyList<LowFeederState>> LowFeedersAsync(string station)
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        var engine = host.Current;
        await using var db = await factory.CreateDbContextAsync();
        return await Integration.LowFeedersAsync(db, engine.Model, engine.Scope, station);
    }

    /// <summary>How many metering points have their 0.4 kV feeder.</summary>
    public async Task<int> PointsWithFeederAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return 0;
        await using var db = await factory.CreateDbContextAsync();
        return await db.MeteringPoints.CountAsync(p => p.LowFeeder != "");
    }

    public Task<Result> AddAsync(string name, SystemKind kind, int staleMinutes) => AdminAsync(async (db, admin) =>
    {
        name = OutageDesk.Clip(name, Integration.MaxNameLength);
        if (name == "") return new(false, L("Upiši naziv sistema."));
        if (staleMinutes is < 0 or > 7 * 24 * 60) return new(false, L("Dozvoljeno ćutanje je od 0 do 10.080 minuta (sedam dana)."));
        if (await db.ExternalSystems.AnyAsync(s => s.Name == name)) return new(false, L($"Sistem „{name}“ već postoji."));
        var key = Integration.NewKey();
        db.ExternalSystems.Add(new()
        {
            Name = name, Kind = kind, KeyHash = Integration.Hash(key), StaleMinutes = staleMinutes, CreatedAt = clock.GetUtcNow().UtcDateTime, CreatedBy = admin,
        });
        await db.SaveChangesAsync();
        host.Audit(admin, L($"Dodat spoljni sistem {name} ({kind.Text()})"));
        return new(true, L($"Sistem „{name}“ je dodat. Ključ se prikazuje samo sada."), key);
    });

    public Task<Result> NewKeyAsync(int id) => ChangeAsync(id, L("izdat novi ključ"), s =>
    {
        var key = Integration.NewKey();
        s.KeyHash = Integration.Hash(key);
        return new(true, L($"Novi ključ za „{s.Name}“. Stari više ne važi. Ključ se prikazuje samo sada."), key);
    });

    public Task<Result> SetActiveAsync(int id, bool active) => ChangeAsync(id, active ? L("uključen") : L("isključen"), s =>
    {
        s.Active = active;
        return new(true, active ? L($"„{s.Name}“ je uključen.") : L($"„{s.Name}“ je isključen. Njegov ključ ne važi dok se ponovo ne uključi."));
    });

    public Task<Result> SetStaleAsync(int id, int minutes) => minutes is < 0 or > 7 * 24 * 60
        ? Task.FromResult(new Result(false, L("Dozvoljeno ćutanje je od 0 do 10.080 minuta (sedam dana).")))
        : ChangeAsync(id, L($"dozvoljeno ćutanje {minutes} min"), s =>
        {
            s.StaleMinutes = minutes;
            return new(true, L("Sačuvano."));
        });

    public Task<Result> ImportPointsAsync(IReadOnlyList<MeteringLine> lines, string fileName) => AdminAsync(async (db, admin) =>
    {
        var result = await Integration.ReplacePointsAsync(db, host.Current.Model, lines.Select(l => (l.Number, l.Station, l.Feeder, l.X, l.Y, l.Phase)));
        if (result.Ok)
        {
            host.Audit(admin, L($"Uvezena merna mesta iz {OutageDesk.Clip(fileName, 100)}: {result.Stored}, bez stanice {result.Skipped}"));
            feed.Notify();
        }
        return new(result.Ok, result.Message + (result.Unknown is { Count: > 0 } u ? L($" Stanice kojih nema: {string.Join(", ", u)}.") : "")
            + (result.UnknownFeeders is { Count: > 0 } f ? L($" Izvodi 0,4 kV kojih nema u mreži, a merna mesta su im ipak vezana: {string.Join("; ", f)}.") : ""));
    });

    /// <summary>Replaces both lists. Rows of stations that are not in the network are left out and named.</summary>
    public Task<Result> ImportAreasAsync(IReadOnlyList<AreaLine> areas, IReadOnlyList<KeyCustomerLine> customers, string fileName) => AdminAsync(async (db, admin) =>
    {
        var stations = host.Current.Model.Buses.Where(b => !b.IsSource).ToDictionary(b => b.Id, b => b.Id, StringComparer.OrdinalIgnoreCase);
        var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Known(string station)
        {
            if (stations.TryGetValue(station.Trim(), out var id)) return id;
            unknown.Add(station.Trim());
            return null;
        }
        var newAreas = areas.Select(a => (Id: Known(a.Station), a)).Where(x => x.Id is not null)
            .Select(x => new StationAreaRow { Station = x.Id!, Place = OutageDesk.Clip(x.a.Place, 200), Streets = OutageDesk.Clip(x.a.Streets, ExcelStationAreas.MaxStreets) })
            .DistinctBy(a => a.Station, StringComparer.OrdinalIgnoreCase).ToList();
        var newCustomers = customers.Select(c => (Id: Known(c.Station), c)).Where(x => x.Id is not null)
            .Select(x => new KeyCustomerRow { Station = x.Id!, Name = OutageDesk.Clip(x.c.Name, ExcelStationAreas.MaxName), Kind = x.c.Kind, Contact = OutageDesk.Clip(x.c.Contact, ExcelStationAreas.MaxContact) }).ToList();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.StationAreas.ExecuteDeleteAsync();
            await db.KeyCustomers.ExecuteDeleteAsync();
            db.StationAreas.AddRange(newAreas);
            db.KeyCustomers.AddRange(newCustomers);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        host.Audit(admin, L($"Uvezena područja stanica iz {OutageDesk.Clip(fileName, 100)}: {newAreas.Count} područja, {newCustomers.Count} važnih potrošača, nepoznatih stanica {unknown.Count}"));
        feed.Notify();
        return new(true, L($"Uvezeno je {newAreas.Count:N0} područja i {newCustomers.Count:N0} važnih potrošača.")
            + (unknown.Count > 0 ? L($" Stanice kojih nema u mreži, pa njihovi redovi nisu uvezeni: {string.Join(", ", unknown.Take(30))}{(unknown.Count > 30 ? " …" : "")}.") : ""));
    });

    public async Task<byte[]?> AreasFileAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var areas = await db.StationAreas.AsNoTracking().OrderBy(a => a.Station).ToListAsync();
        var customers = await db.KeyCustomers.AsNoTracking().OrderBy(c => c.Station).ThenBy(c => c.Name).ToListAsync();
        return ExcelStationAreas.Export(areas.Select((a, i) => new AreaLine(i + 2, a.Station, a.Place, a.Streets)),
            customers.Select((c, i) => new KeyCustomerLine(i + 2, c.Station, c.Name, c.Kind, c.Contact)));
    }

    /// <summary>How many stations have their area, and how many key customers there are.</summary>
    public async Task<(int Areas, int Customers)> AreaCountsAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return (0, 0);
        await using var db = await factory.CreateDbContextAsync();
        return (await db.StationAreas.CountAsync(), await db.KeyCustomers.CountAsync());
    }

    public async Task<byte[]?> PointsFileAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.MeteringPoints.AsNoTracking().OrderBy(p => p.Station).ThenBy(p => p.LowFeeder).ThenBy(p => p.Number).ToListAsync();
        return ExcelMeteringPoints.Export(rows.Select((p, i) => new MeteringLine(i + 2, p.Number, p.Station, p.LowFeeder, p.MapX, p.MapY, p.Phase)));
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
        if (await db.ExternalSystems.FindAsync(id) is not { } system) return new(false, L("Sistem ne postoji."));
        var result = change(system);
        if (!result.Ok) return result;
        await db.SaveChangesAsync();
        host.Audit(admin, L($"Spoljni sistem {system.Name}: {what}"));
        return result;
    });

    private async Task<Result> AdminAsync(Func<DmsDb, string, Task<Result>> work)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, Denied.Message);
        await using var db = await factory.CreateDbContextAsync();
        return await work(db, admin.UserName!);
    }
}
