using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using SmartGrid.Core;
using SmartGrid.Web.Data;
using SmartGrid.Web.Regions;

namespace SmartGrid.Web.Security;

/// <summary>
/// Decides who may do what. It asks the database every time, because a control-room page stays open for
/// a whole shift and a role that was taken away must stop working at once.
/// </summary>
/// <param name="security">Two-step sign-in and the networks commands may come from. Without it neither is asked for.</param>
public sealed class AccessGuard(AuthenticationStateProvider authentication, IServiceScopeFactory scopes, SecurityOptions? security = null, ClientAddress? client = null)
{
    public async Task<DmsUser?> CurrentUserAsync()
    {
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        await using var scope = scopes.CreateAsyncScope();
        return await ValidateAsync(scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>(), principal);
    }

    public async Task<DmsUser?> RequireAsync(IReadOnlyCollection<string> roles) =>
        await CurrentUserAsync() is { MustChangePassword: false } user && roles.Contains(user.Role)
        && (security?.RequiresTwoFactor(user) != true || user.TwoFactorEnabled) ? user : null;

    /// <summary>For everything that moves a switch, places a ban or lets a crew begin. The rule about the duty applies too.</summary>
    /// <param name="offDuty">True for what makes the network safer and must never wait, such as stopping the control.</param>
    public async Task<(DmsUser? User, string? Refusal)> OperatorAsync(bool offDuty = false)
    {
        if (await RequireAsync(Roles.Operators) is not { } user) return (null, L("Nemaš pravo na ovu komandu ili je prijava istekla"));
        if (security?.CommandRefusal(client?.Value) is { } outside) return (null, outside);
        await using var scope = scopes.CreateAsyncScope();
        return !offDuty && scope.ServiceProvider.GetRequiredService<DutyRoster>().Refusal(user.UserName!) is { } refusal ? (null, refusal) : (user, null);
    }

    public static async Task<DmsUser?> ValidateAsync(UserManager<DmsUser> users, ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true) return null;
        var user = await users.GetUserAsync(principal);
        if (user is not { Active: true }) return null;
        var stamp = principal.FindFirstValue(users.Options.ClaimsIdentity.SecurityStampClaimType);
        return stamp == user.SecurityStamp ? user : null;
    }
}

/// <summary>The only way screens may change the grid. Checks the role and signs the command with the user's name.</summary>
public sealed class OperatorConsole(GridEngine engine, AccessGuard guard)
{
    private static CommandResult Denied => new(false, L("Nemaš pravo na ovu komandu ili je prijava istekla"));

    /// <param name="offDuty">See <see cref="AccessGuard.OperatorAsync"/>.</param>
    public Task<CommandResult> OperateAsync(Func<GridEngine, string, CommandResult> command, bool offDuty = false) => RunAsync(async () =>
    {
        var (user, refusal) = await guard.OperatorAsync(offDuty);
        return user is null ? new(false, refusal!) : command(engine, user.UserName!);
    });

    public Task<CommandResult> SimulateAsync(Func<GridEngine, string, CommandResult> command) => RunAsync(async () =>
        await guard.RequireAsync([Roles.Administrator]) is { } user ? command(engine, user.UserName!) : Denied);

    /// <summary>Whoever cannot be checked cannot give a command, but must learn why.</summary>
    private static async Task<CommandResult> RunAsync(Func<Task<CommandResult>> command)
    {
        try
        {
            return await command();
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            return new(false, L("Baza ne odgovara, pa pravo na komandu ne može da se proveri. Komanda nije data."));
        }
    }
}

/// <summary>Closes open pages of users who were deactivated or whose role or password has changed.</summary>
public sealed class DmsAuthenticationStateProvider(ILoggerFactory logger, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(logger)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await AccessGuard.ValidateAsync(scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>(), state.User) is not null;
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            // Watching the network goes on without the database. Commands are refused until it is back.
            return true;
        }
    }
}
