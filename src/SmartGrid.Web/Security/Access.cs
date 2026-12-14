using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using SmartGrid.Core;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Security;

/// <summary>
/// Decides who may do what. It asks the database every time, because a control-room page stays open for
/// a whole shift and a role that was taken away must stop working at once.
/// </summary>
public sealed class AccessGuard(AuthenticationStateProvider authentication, IServiceScopeFactory scopes)
{
    public async Task<DmsUser?> CurrentUserAsync()
    {
        var principal = (await authentication.GetAuthenticationStateAsync()).User;
        await using var scope = scopes.CreateAsyncScope();
        return await ValidateAsync(scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>(), principal);
    }

    public async Task<DmsUser?> RequireAsync(IReadOnlyCollection<string> roles) =>
        await CurrentUserAsync() is { MustChangePassword: false } user && roles.Contains(user.Role) ? user : null;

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
    private static readonly CommandResult Denied = new(false, "Nemaš pravo na ovu komandu ili je prijava istekla");

    public Task<CommandResult> OperateAsync(Func<GridEngine, string, CommandResult> command) => RunAsync(Roles.Operators, command);

    public Task<CommandResult> SimulateAsync(Func<GridEngine, string, CommandResult> command) => RunAsync([Roles.Administrator], command);

    private async Task<CommandResult> RunAsync(IReadOnlyCollection<string> roles, Func<GridEngine, string, CommandResult> command) =>
        await guard.RequireAsync(roles) is { } user ? command(engine, user.UserName!) : Denied;
}

/// <summary>Closes open pages of users who were deactivated or whose role or password has changed.</summary>
public sealed class DmsAuthenticationStateProvider(ILoggerFactory logger, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(logger)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await AccessGuard.ValidateAsync(scope.ServiceProvider.GetRequiredService<UserManager<DmsUser>>(), state.User) is not null;
    }
}
