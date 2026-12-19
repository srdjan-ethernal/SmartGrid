using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Web.Data;
using SmartGrid.Web.Security;

namespace SmartGrid.Web.Regions;

/// <param name="Online">It has reported a moment ago.</param>
/// <param name="Status">The last one received, null when the region has never reported.</param>
public sealed record RegionView(string Code, string Name, string Url, bool Active, DateTime? LastSeenAt, bool Online, RegionStatus? Status);

/// <param name="Access">Role by region.</param>
public sealed record CentralAccount(DmsUser User, IReadOnlyDictionary<string, string> Access);

/// <param name="Key">A new key for a region, returned only once.</param>
public sealed record CenterResult(bool Ok, string Message, string? Key = null);

/// <summary>Everything people do in the centre. Nothing here can reach a network.</summary>
public sealed class CenterDesk(AccessGuard guard, IDbContextFactory<DmsDb> factory, IAuditLog log, TimeProvider clock)
{
    private const int PageSize = 100;

    /// <summary>The regions this user may see: all of them, or only those where the user works.</summary>
    public async Task<IReadOnlyList<RegionView>> RegionsAsync()
    {
        if (await guard.RequireAsync(Roles.Center) is not { } user) return [];
        await using var db = await factory.CreateDbContextAsync();
        var query = db.Regions.AsNoTracking();
        if (user.Role == Roles.RegionsOnly) query = query.Where(r => db.RegionAccess.Any(a => a.UserId == user.Id && a.Region == r.Code));
        var now = clock.GetUtcNow().UtcDateTime;
        return [.. (await query.OrderBy(r => r.Name).ToListAsync()).Select(r => new RegionView(r.Code, r.Name, r.Url, r.Active, r.LastSeenAt,
            r.Active && r.LastSeenAt > now - CenterExchange.Silence, r.StatusJson is { } json ? JsonSerializer.Deserialize<RegionStatus>(json) : null))];
    }

    public Task<CenterResult> AddRegionAsync(string code, string name, string url) => ChangeAsync(async (db, admin) =>
    {
        (code, name, url) = (code.Trim().ToUpperInvariant(), name.Trim(), url.Trim());
        if (!NodeOptions.CodePattern().IsMatch(code)) return new(false, L("Oznaka ima od 2 do 10 slova bez kvačica ili cifara."));
        if (Wrong(name, url) is { } wrong) return new(false, wrong);
        if (await db.Regions.AnyAsync(r => r.Code == code)) return new(false, L($"Oblast {code} već postoji."));
        var key = NewKey();
        db.Regions.Add(new() { Code = code, Name = name, Url = url, KeyHash = CenterExchange.Hash(key) });
        await db.SaveChangesAsync();
        log.Audit(admin, L($"Dodata oblast {code}, {name}"));
        return new(true, L($"Oblast {name} je dodata"), key);
    });

    public Task<CenterResult> EditRegionAsync(string code, string name, string url) => ChangeRegionAsync(code, L("izmenjeni podaci"), region =>
    {
        if (Wrong(name.Trim(), url.Trim()) is { } wrong) return new(false, wrong);
        (region.Name, region.Url) = (name.Trim(), url.Trim());
        return new(true, L("Podaci oblasti su sačuvani"));
    });

    public Task<CenterResult> NewKeyAsync(string code) => ChangeRegionAsync(code, L("izdat novi ključ"), region =>
    {
        var key = NewKey();
        region.KeyHash = CenterExchange.Hash(key);
        return new(true, L($"Oblast {region.Name} ima novi ključ. Stari više ne važi."), key);
    });

    public Task<CenterResult> SetRegionActiveAsync(string code, bool active) => ChangeRegionAsync(code, active ? L("veza dozvoljena") : L("veza isključena"), region =>
    {
        region.Active = active;
        return new(true, active ? L("Veza sa oblašću je dozvoljena") : L("Veza sa oblašću je isključena. Oblast i dalje upravlja svojom mrežom, sa nalozima koje već ima."));
    });

    public async Task<IReadOnlyList<CentralAccount>> AccountsAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return [];
        await using var db = await factory.CreateDbContextAsync();
        var access = (await db.RegionAccess.AsNoTracking().ToListAsync()).ToLookup(a => a.UserId);
        return [.. (await db.Users.AsNoTracking().OrderByDescending(u => u.Active).ThenBy(u => u.UserName).ToListAsync())
            .Select(u => new CentralAccount(u, access[u.Id].ToDictionary(a => a.Region, a => a.Role)))];
    }

    /// <param name="role">Empty takes the access away.</param>
    public Task<CenterResult> SetAccessAsync(string userId, string region, string role) => ChangeAsync(async (db, admin) =>
    {
        if (role != "" && !Roles.All.Contains(role)) return new(false, L("Izaberi ulogu."));
        if (await db.Users.FindAsync(userId) is not { } user) return new(false, L("Nalog ne postoji."));
        if (!await db.Regions.AnyAsync(r => r.Code == region)) return new(false, L("Oblast ne postoji."));
        var row = await db.RegionAccess.FindAsync(userId, region);
        if ((row?.Role ?? "") == role) return new(true, L("Pravo je isto"));
        if (role == "") db.RegionAccess.Remove(row!);
        else if (row is null) db.RegionAccess.Add(new() { UserId = userId, Region = region, Role = role });
        else row.Role = role;
        await db.SaveChangesAsync();
        log.Audit(admin, role == "" ? L($"Nalogu {user.UserName} oduzet pristup oblasti {region}") : L($"Nalog {user.UserName} u oblasti {region} ima ulogu {role}"));
        return new(true, role == "" ? L($"{user.DisplayName} više nema pristup oblasti {region}") : L($"{user.DisplayName} u oblasti {region}: {role}"));
    });

    /// <param name="region">Null for all that the user may see, empty for the centre itself.</param>
    public async Task<(IReadOnlyList<RegionEventRow> Rows, bool More)> JournalAsync(string? region, string text, bool simulated, int page)
    {
        if (await guard.RequireAsync(Roles.Center) is not { } user) return ([], false);
        await using var db = await factory.CreateDbContextAsync();
        var query = db.RegionEvents.AsNoTracking();
        if (user.Role == Roles.RegionsOnly) query = query.Where(e => db.RegionAccess.Any(a => a.UserId == user.Id && a.Region == e.Region));
        if (region is not null) query = query.Where(e => e.Region == region);
        if (!simulated) query = query.Where(e => e.Mode == OperatingMode.Live);
        if (text.Trim() is { Length: > 0 } find) query = query.Where(e => e.Text.Contains(find) || e.Source == find);
        var rows = await query.OrderByDescending(e => e.RecordedAt).ThenByDescending(e => e.Id).Skip(page * PageSize).Take(PageSize + 1).ToListAsync();
        return ([.. rows.Take(PageSize)], rows.Count > PageSize);
    }

    // The address becomes a link, so nothing but a web address may get in.
    private static string? Wrong(string name, string url) =>
        name is not { Length: > 0 and <= 100 } ? L("Unesi naziv oblasti, do 100 znakova.")
        : !Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https") ? L("Unesi celu adresu ekrana oblasti, sa https:// na početku.")
        : null;

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private Task<CenterResult> ChangeRegionAsync(string code, string note, Func<RegionRow, CenterResult> change) => ChangeAsync(async (db, admin) =>
    {
        if (await db.Regions.FindAsync(code) is not { } region) return new(false, L("Oblast ne postoji."));
        var result = change(region);
        if (!result.Ok) return result;
        await db.SaveChangesAsync();
        log.Audit(admin, L($"Oblast {code}: {note}"));
        return result;
    });

    private async Task<CenterResult> ChangeAsync(Func<DmsDb, string, Task<CenterResult>> change)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Samo administrator centra može ovo da menja."));
        await using var db = await factory.CreateDbContextAsync();
        return await change(db, admin.UserName!);
    }
}
