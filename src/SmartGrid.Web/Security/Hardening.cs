using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Security;

/// <param name="TwoFactorRoles">Roles that sign in with a password and a code from a phone.</param>
/// <param name="CommandNetworks">Networks from which commands may be given. Empty: from anywhere.</param>
/// <param name="Proxies">Reverse proxies whose word about the client's address is trusted.</param>
/// <param name="RequireHttps">Nothing is served without encryption, and the browser keeps the sign-in only for encrypted pages.</param>
public sealed record SecurityOptions(IReadOnlySet<string> TwoFactorRoles, IReadOnlyList<IPNetwork> CommandNetworks, IReadOnlyList<IPAddress> Proxies, bool RequireHttps = false)
{
    public static readonly SecurityOptions Open = new(new HashSet<string>(), [], []);

    public static SecurityOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Security");
        var twoFactor = (section["TwoFactor"] ?? "Operators") switch
        {
            "Off" => [],
            "Operators" => [.. Roles.Operators],
            "All" => new HashSet<string>([.. Roles.Region, .. Roles.Center]),
            var other => throw new InvalidOperationException($"Security:TwoFactor must be Off, Operators or All, not {other}."),
        };
        var networks = List(section, "CommandNetworks").Select(text => IPNetwork.TryParse(text, out var n) ? n
            : IPAddress.TryParse(text, out var a) ? new IPNetwork(a, a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128)
            : throw new InvalidOperationException($"Security:CommandNetworks: {text} is neither a network (10.1.0.0/16) nor an address."));
        var proxies = List(section, "Proxies").Select(text => IPAddress.TryParse(text, out var a) ? a
            : throw new InvalidOperationException($"Security:Proxies: {text} is not an address."));
        return new(twoFactor, [.. networks], [.. proxies], section.GetValue("RequireHttps", false));
    }

    /// <summary>Either a list in the configuration file or one line separated by commas or semicolons.</summary>
    private static IEnumerable<string> List(IConfigurationSection section, string key)
    {
        var part = section.GetSection(key);
        var values = part.Value is { } line ? line.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries) : part.GetChildren().Select(c => c.Value ?? "");
        return values.Select(v => v.Trim()).Where(v => v != "");
    }

    public bool RequiresTwoFactor(DmsUser user) => TwoFactorRoles.Contains(user.Role);

    /// <returns>Null when commands may be given from this address.</returns>
    public string? CommandRefusal(IPAddress? client)
    {
        if (CommandNetworks.Count == 0) return null;
        if (client is { IsIPv4MappedToIPv6: true }) client = client.MapToIPv4();
        return client is not null && CommandNetworks.Any(n => n.Contains(client))
            ? null
            : L($"Komande se daju samo iz mreže dispečerskog centra, a ova stranica je otvorena sa adrese {client?.ToString() ?? L("nepoznate")}");
    }
}

/// <summary>Where the person in front of this page sits. Set once per request, and once per open page.</summary>
public sealed class ClientAddress
{
    public IPAddress? Value { get; set; }
}

/// <summary>
/// Seals the journal: every entry carries a code computed from its content and from the code of the entry before it.
/// Whoever changes, removes or inserts an entry in the database breaks the chain from there on, and the check shows
/// where. With Security:JournalKey the code is a keyed one (HMAC), so it cannot be recomputed without the key, which
/// is kept apart from the database. Entries are also protected by the database itself, which refuses to change them.
/// </summary>
public sealed class JournalSeal(IConfiguration configuration)
{
    private readonly byte[]? _key = configuration["Security:JournalKey"] is { Length: > 0 } key
        ? key.Length >= 16 ? Encoding.UTF8.GetBytes(key) : throw new InvalidOperationException("Security:JournalKey must have at least 16 characters.")
        : null;

    public bool Keyed => _key is not null;

    /// <summary>The database keeps time to a microsecond, so the code is computed from what it will give back.</summary>
    public static DateTime Stored(DateTime time) => new(time.Ticks - time.Ticks % 10, time.Kind);

    public string Seal(string previous, EventRow row)
    {
        var text = string.Join('\n', previous, row.Time.ToString("O", CultureInfo.InvariantCulture), row.RecordedAt.ToString("O", CultureInfo.InvariantCulture),
            row.Source, (int)row.Severity, (int)row.Mode, row.Text);
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(_key is null ? SHA256.HashData(bytes) : HMACSHA256.HashData(_key, bytes));
    }

    /// <summary>Call inside the transaction that adds the entries, after the right to write has been checked.</summary>
    public async Task SealAsync(DmsDb db, IReadOnlyList<EventRow> rows, CancellationToken cancel)
    {
        if (rows.Count == 0) return;
        var previous = await db.Events.OrderByDescending(e => e.Id).Select(e => e.Hash).FirstOrDefaultAsync(cancel) ?? "";
        foreach (var row in rows)
        {
            (row.Time, row.RecordedAt) = (Stored(row.Time), Stored(row.RecordedAt));
            row.Hash = previous = Seal(previous, row);
        }
    }

    /// <param name="Unsealed">Entries written before the journal was sealed.</param>
    /// <param name="BrokenAt">The first entry whose code does not fit, null when the chain is whole.</param>
    public sealed record Check(long Sealed, long Unsealed, long? BrokenAt, string? LastHash);

    public async Task<Check> VerifyAsync(DmsDb db, CancellationToken cancel)
    {
        long sealedCount = 0, unsealed = 0;
        var previous = "";
        await foreach (var row in db.Events.AsNoTracking().OrderBy(e => e.Id).AsAsyncEnumerable().WithCancellation(cancel))
        {
            if (row.Hash == "" && sealedCount == 0)
            {
                unsealed++;
                continue;
            }
            if (Seal(previous, row) != row.Hash) return new(sealedCount, unsealed, row.Id, previous);
            previous = row.Hash;
            sealedCount++;
        }
        return new(sealedCount, unsealed, null, previous == "" ? null : previous);
    }
}
