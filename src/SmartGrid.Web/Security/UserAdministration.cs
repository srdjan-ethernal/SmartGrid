using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;

namespace SmartGrid.Web.Security;

/// <param name="Password">A new one-time password, returned only once.</param>
public sealed record UserResult(bool Ok, string Message, string? Password = null);

/// <summary>User management. Every method checks that the caller is an administrator.</summary>
public sealed class UserAdministration(AccessGuard guard, IServiceScopeFactory scopes, IAuditLog host, NodeOptions? node = null)
{
    // Names the system itself uses as event sources; a user must not be able to pose as one.
    private static readonly string[] Reserved = ["Sistem", "FLISR", "Alarm", "Ekipa", "Zastita", "Oprema", "Centar"];
    private readonly string[] _roles = node?.IsCenter == true ? Roles.Center : Roles.Region;

    // No characters that are easily confused when read out or copied by hand.
    private const string PasswordAlphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public async Task<IReadOnlyList<DmsUser>> ListAsync()
    {
        if (await guard.RequireAsync([Roles.Administrator]) is null) return [];
        await using var scope = scopes.CreateAsyncScope();
        return await Users(scope).Users.AsNoTracking().OrderByDescending(u => u.Active).ThenBy(u => u.UserName).ToListAsync();
    }

    /// <param name="crew">Needed for the crew role, and only for it.</param>
    public Task<UserResult> CreateAsync(string userName, string displayName, string role, int? crew = null) => RunAsync(async (users, admin) =>
    {
        userName = userName.Trim();
        if (string.IsNullOrWhiteSpace(displayName)) return new(false, L("Unesi ime i prezime."));
        if (!_roles.Contains(role)) return new(false, L("Izaberi ulogu."));
        if (IsReserved(userName)) return new(false, L("To korisničko ime koristi sam sistem."));
        if (role != Roles.Crew) crew = null;
        else if (await CrewNameAsync(crew) is null) return new(false, L("Izaberi ekipu kojoj korisnik pripada."));
        var password = NewPassword();
        var user = new DmsUser { UserName = userName, DisplayName = displayName.Trim(), Role = role, CrewId = crew, MustChangePassword = true };
        var result = await users.CreateAsync(user, password);
        if (!result.Succeeded) return Failed(result);
        host.Audit(admin.UserName!, L($"Otvoren nalog {userName}, uloga {Roles.Text(role)}"));
        return new(true, L($"Nalog {userName} je otvoren"), password);
    });

    public Task<UserResult> SetRoleAsync(string id, string role) => ChangeAsync(id, async (users, admin, user) =>
    {
        if (!_roles.Contains(role)) return new(false, L("Izaberi ulogu."));
        if (user.Role == role) return new(true, L("Uloga je ista"));
        if (role != Roles.Administrator && await IsLastAdministratorAsync(users, user))
            return new(false, L("Mora da ostane bar jedan aktivan administrator."));
        (user.Role, user.CrewId) = (role, null);
        return await SaveAsync(users, user, admin, L($"Nalog {user.UserName} dobio ulogu {Roles.Text(role)}"), role == Roles.Crew ? L("Nova uloga: Ekipa. Izaberi još i kojoj ekipi korisnik pripada.") : L($"Nova uloga: {Roles.Text(role)}"));
    });

    public Task<UserResult> SetCrewAsync(string id, int crew) => ChangeAsync(id, async (users, admin, user) =>
    {
        if (user.Role != Roles.Crew) return new(false, L("Ekipa se bira samo za ulogu Ekipa."));
        if (await CrewNameAsync(crew) is not { } name) return new(false, L("Izaberi ekipu."));
        if (user.CrewId == crew) return new(true, L("Ekipa je ista"));
        user.CrewId = crew;
        return await SaveAsync(users, user, admin, L($"Nalog {user.UserName} vezan za ekipu {name}"), L($"{user.DisplayName} sada pripada ekipi {name}"));
    });

    private async Task<string?> CrewNameAsync(int? crew)
    {
        if (crew is null) return null;
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DmsDb>().Crews.Where(c => c.Id == crew && c.Active).Select(c => c.Name).FirstOrDefaultAsync();
    }

    public Task<UserResult> SetActiveAsync(string id, bool active) => ChangeAsync(id, async (users, admin, user) =>
    {
        if (!active && await IsLastAdministratorAsync(users, user))
            return new(false, L("Mora da ostane bar jedan aktivan administrator."));
        user.Active = active;
        return await SaveAsync(users, user, admin, L($"Nalog {user.UserName} {(active ? L("aktiviran") : L("deaktiviran"))}"),
            active ? L("Nalog je aktiviran") : L("Nalog je deaktiviran"));
    });

    public Task<UserResult> ResetPasswordAsync(string id) => ChangeAsync(id, async (users, admin, user) =>
    {
        if (user.Id == admin.Id) return new(false, L("Svoju lozinku menjaš na stranici Promena lozinke."));
        var password = NewPassword();
        var result = await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password);
        if (!result.Succeeded) return Failed(result);
        user.MustChangePassword = true;
        await users.SetLockoutEndDateAsync(user, null);
        var saved = await SaveAsync(users, user, admin, L($"Nalogu {user.UserName} postavljena nova lozinka"), L("Lozinka je promenjena"));
        return saved with { Password = saved.Ok ? password : null };
    });

    /// <summary>For a lost phone. The user sets up the code anew at the next sign-in, and every open page of theirs closes.</summary>
    /// <remarks>Also for accounts kept in the centre, because the code is set up separately for each region.</remarks>
    public Task<UserResult> ResetTwoFactorAsync(string id) => RunAsync(async (users, admin) =>
    {
        if (await users.FindByIdAsync(id) is not { } user) return new(false, L("Nalog ne postoji."));
        if (!user.TwoFactorEnabled) return new(true, L($"Nalog {user.UserName} još nema podešen kod"));
        await users.SetTwoFactorEnabledAsync(user, false);
        await users.ResetAuthenticatorKeyAsync(user);
        return await SaveAsync(users, user, admin, L($"Nalogu {user.UserName} poništena prijava u dva koraka"),
            L($"Korisnik {user.UserName} pri sledećoj prijavi ponovo podešava kod na telefonu"));
    });

    public static bool IsReserved(string userName) => Reserved.Contains(userName.Trim(), StringComparer.OrdinalIgnoreCase);

    private async Task<UserResult> SaveAsync(UserManager<DmsUser> users, DmsUser user, DmsUser admin, string audit, string message)
    {
        // Also saves the changed properties. The new stamp ends all sessions of this user.
        var result = await users.UpdateSecurityStampAsync(user);
        if (!result.Succeeded) return Failed(result);
        host.Audit(admin.UserName!, audit);
        return new(true, message);
    }

    private Task<UserResult> ChangeAsync(string id, Func<UserManager<DmsUser>, DmsUser, DmsUser, Task<UserResult>> change) =>
        RunAsync(async (users, admin) => await users.FindByIdAsync(id) switch
        {
            null => new(false, L("Nalog ne postoji.")),
            { Central: true } => new(false, L("Ovaj nalog se vodi u centru i samo tamo može da se menja.")),
            var user => await change(users, admin, user),
        });

    private async Task<UserResult> RunAsync(Func<UserManager<DmsUser>, DmsUser, Task<UserResult>> action)
    {
        if (await guard.RequireAsync([Roles.Administrator]) is not { } admin) return new(false, L("Samo administrator može da menja naloge."));
        await using var scope = scopes.CreateAsyncScope();
        return await action(Users(scope), admin);
    }

    private static async Task<bool> IsLastAdministratorAsync(UserManager<DmsUser> users, DmsUser user) =>
        user is { Role: Roles.Administrator, Active: true }
        && !await users.Users.AnyAsync(u => u.Id != user.Id && u.Active && u.Role == Roles.Administrator);

    private static UserManager<DmsUser> Users(AsyncServiceScope scope) => scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>();
    private static string NewPassword() => RandomNumberGenerator.GetString(PasswordAlphabet, 14);
    private static UserResult Failed(IdentityResult result) => new(false, string.Join(" ", result.Errors.Select(e => e.Description)));
}
