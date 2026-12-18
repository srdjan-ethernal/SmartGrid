using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Data;

public enum ConnectionKind { Consumer, Charger, Plant }
public enum ConnectionStatus { Received, Checked, Approved, Rejected }

/// <summary>A request to connect a new consumer, a charger for vehicles or a solar plant at a station.</summary>
public sealed class ConnectionRequestRow
{
    public int Id { get; set; }
    public string Scope { get; set; } = "";
    public string Applicant { get; set; } = "";
    public string Address { get; set; } = "";
    public string Station { get; set; } = "";
    public ConnectionKind Kind { get; set; }
    public double Kw { get; set; }
    public string Note { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public string ReceivedBy { get; set; } = "";
    public ConnectionStatus Status { get; set; }
    /// <summary>What the check of the network said, as it was then; the network may change later.</summary>
    public string Check { get; set; } = "";
    public bool? Fits { get; set; }
    public double? LargestKw { get; set; }
    public DateTime? CheckedAt { get; set; }
    /// <summary>Proposed by the check, then as the one who decided wrote them.</summary>
    public string Conditions { get; set; } = "";
    public DateTime? DecidedAt { get; set; }
    public string DecidedBy { get; set; } = "";
}

/// <summary>Requests for a connection, the check of the network for each, and the decision with its conditions.</summary>
public sealed class Connections(AccessGuard guard, GridHost host, GridEngine engine, IDbContextFactory<DmsDb> factory)
{
    public const int MaxText = 200, MaxLong = 2000, MaxShown = 500;
    public const double MaxKw = 50_000;
    private static readonly CultureInfo Serbian = CultureInfo.GetCultureInfo("sr-Latn-RS");

    public static string Text(ConnectionKind kind) => kind switch
    {
        ConnectionKind.Consumer => "Potrošač", ConnectionKind.Charger => "Punjač za vozila", _ => "Solarna elektrana",
    };

    public static string Text(ConnectionStatus status) => status switch
    {
        ConnectionStatus.Received => "Primljen", ConnectionStatus.Checked => "Mreža proverena", ConnectionStatus.Approved => "Odobren", _ => "Odbijen",
    };

    public async Task<IReadOnlyList<ConnectionRequestRow>> ListAsync()
    {
        if (await guard.RequireAsync(Roles.All) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        return await db.Set<ConnectionRequestRow>().AsNoTracking().Where(r => r.Scope == engine.Scope).OrderByDescending(r => r.Id).Take(MaxShown).ToListAsync();
    }

    public async Task<ConnectionRequestRow?> FindAsync(int id)
    {
        if (await guard.RequireAsync(Roles.All) is null) return null;
        await using var db = await factory.CreateDbContextAsync();
        return await db.Set<ConnectionRequestRow>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.Scope == engine.Scope);
    }

    public async Task<(CommandResult Result, int? Id)> AddAsync(string applicant, string address, string station, ConnectionKind kind, double kw, string note)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return (new(false, "Zahteve upisuje dispečer ili administrator."), null);
        (applicant, address, station, note) = (applicant.Trim(), address.Trim(), station.Trim(), note.Trim());
        if (applicant.Length is 0 or > MaxText || address.Length > MaxText || note.Length > MaxLong) return (new(false, "Upiši podnosioca; tekstovi su predugački."), null);
        if (kw is <= 0 or > MaxKw) return (new(false, $"Snaga mora biti između 0 i {MaxKw:N0} kW."), null);
        if (engine.Model.Buses.FirstOrDefault(b => !b.IsSource && string.Equals(b.Id, station, StringComparison.OrdinalIgnoreCase)) is not { } bus)
            return (new(false, $"U mreži nema trafostanice {station}."), null);
        await using var db = await factory.CreateDbContextAsync();
        var row = new ConnectionRequestRow
        {
            Scope = engine.Scope, Applicant = applicant, Address = address, Station = bus.Id, Kind = kind, Kw = kw, Note = note,
            ReceivedAt = engine.Snapshot.Time, ReceivedBy = user.UserName!, Status = ConnectionStatus.Received,
        };
        db.Add(row);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Zahtev za priključenje {row.Id}: {Text(kind).ToLowerInvariant()} {kw:N0} kW na TS {bus.Id}, {applicant}");
        return (new(true, $"Zahtev {row.Id} je upisan."), row.Id);
    }

    /// <summary>Checks the network for the request and proposes the conditions. Can be repeated until it is decided.</summary>
    public async Task<CommandResult> CheckAsync(int id)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "Proveru pokreće dispečer ili administrator.");
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Set<ConnectionRequestRow>().FirstOrDefaultAsync(r => r.Id == id && r.Scope == engine.Scope) is not { } row) return new(false, "Nema tog zahteva.");
        if (row.Status is ConnectionStatus.Approved or ConnectionStatus.Rejected) return new(false, "O zahtevu je već odlučeno.");
        if (engine.Model.Buses.FirstOrDefault(b => b.Id == row.Station) is not { } bus) return new(false, $"Trafostanice {row.Station} više nema u mreži.");
        var (summary, fits, largest, conditions) = row.Kind == ConnectionKind.Plant
            ? await Task.Run(() => Describe(engine.CheckConnection(bus.Index, row.Kw, VoltageStudy.High, 2), row.Kw))
            : await Task.Run(() => Describe(engine.CheckLoad(bus.Index, row.Kw), row.Kw, row.Kind));
        (row.Check, row.Fits, row.LargestKw, row.Conditions, row.CheckedAt, row.Status) = (summary, fits, largest, conditions, DateTime.UtcNow, ConnectionStatus.Checked);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Zahtev za priključenje {row.Id}: provera mreže, {(fits == true ? "može bez pojačanja" : "ne može bez uslova")}");
        return new(true, fits == true ? "Priključenje je moguće bez pojačanja mreže." : "Priključenje traži uslove; pogledaj predlog.");
    }

    internal static (string Summary, bool? Fits, double? Largest, string Conditions) Describe(LoadCheck? c, double kw, ConnectionKind kind)
    {
        if (c is null) return ("Stanica nema napajanje u osnovnom stanju ili proračun nema rešenje.", null, null, "");
        var what = kind == ConnectionKind.Charger ? "punjač" : "potrošač";
        var summary = $"Najveće opterećenje zimi ({c.At.ToString("dddd HH:mm", Serbian)}): napon na stanici {c.VoltageBefore:0.000} → {c.VoltageAfter:0.000} r.j., "
            + $"najniži u delu mreže {c.MinVoltage:0.000} ({c.MinAt}); najopterećenije {c.LoadingAt} {c.Loading:0}% (bez njega {c.LoadingBefore:0}%).";
        if (c.Fits) return (summary, true, c.Largest, $"Priključenje {kw:N0} kW moguće bez pojačanja mreže.");
        var reason = c.Reason == "opterećenje" ? $"{c.LoadingAt} bi bio opterećen {c.Loading:0}%" : $"napon bi pao na {c.MinVoltage:0.000} r.j. ({c.MinAt})";
        var conditions = $"Bez pojačanja mreže najviše {c.Largest:N0} kW ({reason})."
            + (kind == ConnectionKind.Charger ? $" Uslov: punjač sa upravljanjem snagom, ograničen na {c.Largest:N0} kW u vreme najvećeg opterećenja, ili pojačanje mreže." : " Uslov: pojačanje mreže pre priključenja ili manja snaga.");
        return (summary, false, c.Largest, conditions);
    }

    internal static (string Summary, bool? Fits, double? Largest, string Conditions) Describe(ConnectionCheck? c, double kw)
    {
        if (c is null) return ("Stanica nema napajanje u osnovnom stanju ili proračun nema rešenje.", null, null, "");
        var summary = $"Sunčano podne sa malom potrošnjom: napon na stanici {c.VoltageBefore:0.000} → {c.VoltageAfter:0.000} r.j. (promena {c.Change:0.0}%), "
            + $"najviši {c.MaxVoltage:0.000} ({c.MaxAt}); najopterećenije {c.LoadingAt} {c.Loading:0}%.";
        if (c.Fits) return (summary, true, c.Largest, $"Priključenje {kw:N0} kW moguće bez pojačanja mreže. Invertor sa regulacijom reaktivne snage (cos φ {VoltageStudy.PlantPowerFactor:0.00}).");
        return (summary, false, c.Largest, $"Bez pojačanja mreže najviše {c.Largest:N0} kW (ograničava: {c.Reason}). Uslov: izlazna snaga ograničena na {c.Largest:N0} kW, regulacija reaktivne snage, ili pojačanje mreže.");
    }

    public async Task<CommandResult> DecideAsync(int id, bool approve, string conditions)
    {
        if (await guard.RequireAsync(Roles.Operators) is not { } user) return new(false, "O zahtevu odlučuje dispečer ili administrator.");
        conditions = conditions.Trim();
        if (conditions.Length > MaxLong) return new(false, "Uslovi su predugački.");
        if (!approve && conditions.Length == 0) return new(false, "Upiši zašto se zahtev odbija.");
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Set<ConnectionRequestRow>().FirstOrDefaultAsync(r => r.Id == id && r.Scope == engine.Scope) is not { } row) return new(false, "Nema tog zahteva.");
        if (row.Status != ConnectionStatus.Checked) return new(false, row.Status == ConnectionStatus.Received ? "Prvo proveri mrežu." : "O zahtevu je već odlučeno.");
        (row.Status, row.Conditions, row.DecidedAt, row.DecidedBy) = (approve ? ConnectionStatus.Approved : ConnectionStatus.Rejected, conditions, DateTime.UtcNow, user.UserName!);
        await db.SaveChangesAsync();
        host.Audit(user.UserName!, $"Zahtev za priključenje {row.Id} {(approve ? "odobren" : "odbijen")}{(conditions.Length > 0 ? ": " + conditions : "")}");
        return new(true, approve ? "Zahtev je odobren." : "Zahtev je odbijen.");
    }
}
