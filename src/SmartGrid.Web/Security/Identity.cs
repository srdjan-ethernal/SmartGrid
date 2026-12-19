using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SmartGrid.Web.Data;

namespace SmartGrid.Web.Security;

public static class Roles
{
    public const string Viewer = "Pregled";
    public const string Dispatcher = "Dispečer";
    public const string Administrator = "Administrator";

    /// <summary>Works in the field with a phone. Sees only the orders of its own crew, and nothing of the network.</summary>
    public const string Crew = "Ekipa";

    /// <summary>Roles that see the screens of the region.</summary>
    public static readonly string[] All = [Viewer, Dispatcher, Administrator];
    /// <summary>Every role an account opened in the region can have.</summary>
    public static readonly string[] Region = [.. All, Crew];
    /// <summary>Roles allowed to change the state of the grid.</summary>
    public static readonly string[] Operators = [Dispatcher, Administrator];

    /// <summary>In the centre: works only in the regions, and sees only those.</summary>
    public const string RegionsOnly = "Samo oblasti";
    /// <summary>Roles in the centre. There is no dispatcher among them, because the centre cannot give commands.</summary>
    public static readonly string[] Center = [RegionsOnly, Viewer, Administrator];

    /// <summary>The name of a role in the language of the installation; the role itself keeps its Serbian name.</summary>
    public static string Text(string? role) => role switch
    {
        Viewer => L("Pregled"),
        Dispatcher => L("Dispečer"),
        Administrator => L("Administrator"),
        Crew => L("Ekipa"),
        RegionsOnly => L("Samo oblasti"),
        _ => role ?? "",
    };
}

public static class DmsClaims
{
    public const string DisplayName = "dms:display_name";
    public const string MustChangePassword = "dms:must_change_password";
    /// <summary>The role signs in with a code from a phone, and this user has not set that up yet.</summary>
    public const string MustSetUpTwoFactor = "dms:must_set_up_two_factor";
}

/// <summary>Puts the role, the display name and the password flag into the sign-in cookie.</summary>
public sealed class DmsClaimsFactory(UserManager<DmsUser> users, IOptions<IdentityOptions> options, SecurityOptions? security = null)
    : UserClaimsPrincipalFactory<DmsUser>(users, options)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(DmsUser user)
    {
        var identity = await base.GenerateClaimsAsync(user);
        identity.AddClaim(new Claim(Options.ClaimsIdentity.RoleClaimType, user.Role));
        identity.AddClaim(new Claim(DmsClaims.DisplayName, user.DisplayName));
        if (user.MustChangePassword) identity.AddClaim(new Claim(DmsClaims.MustChangePassword, "1"));
        if (security?.RequiresTwoFactor(user) == true && !user.TwoFactorEnabled) identity.AddClaim(new Claim(DmsClaims.MustSetUpTwoFactor, "1"));
        return identity;
    }
}

/// <summary>Refuses sign-in for deactivated users.</summary>
public sealed class DmsSignInManager(UserManager<DmsUser> users, IHttpContextAccessor http, IUserClaimsPrincipalFactory<DmsUser> claims,
    IOptions<IdentityOptions> options, ILogger<SignInManager<DmsUser>> logger, IAuthenticationSchemeProvider schemes,
    IUserConfirmation<DmsUser> confirmation) : SignInManager<DmsUser>(users, http, claims, options, logger, schemes, confirmation)
{
    public override Task<bool> CanSignInAsync(DmsUser user) => Task.FromResult(user.Active);
}

public sealed class SerbianIdentityErrors : IdentityErrorDescriber
{
    public override IdentityError PasswordTooShort(int length) => Error(nameof(PasswordTooShort), L($"Lozinka mora imati najmanje {length} znakova."));
    public override IdentityError PasswordRequiresUniqueChars(int count) => Error(nameof(PasswordRequiresUniqueChars), L($"Lozinka mora imati najmanje {count} različitih znakova."));
    public override IdentityError PasswordMismatch() => Error(nameof(PasswordMismatch), L("Trenutna lozinka nije tačna."));
    public override IdentityError DuplicateUserName(string userName) => Error(nameof(DuplicateUserName), L($"Korisničko ime {userName} već postoji."));
    public override IdentityError InvalidUserName(string? userName) => Error(nameof(InvalidUserName), L("Korisničko ime sme da sadrži samo slova bez kvačica, cifre i znakove - . _ @ +"));
    public override IdentityError ConcurrencyFailure() => Error(nameof(ConcurrencyFailure), L("Nalog je u međuvremenu izmenjen. Pokušaj ponovo."));
    public override IdentityError DefaultError() => Error(nameof(DefaultError), L("Izmena nije sačuvana."));

    private static IdentityError Error(string code, string text) => new() { Code = code, Description = text };
}

/// <summary>
/// Checks every minute that a sign-in still holds. When the database does not answer, the check waits for the next
/// time instead of signing the dispatcher out in the middle of watching the network.
/// </summary>
public sealed class DmsStampValidator(IOptions<SecurityStampValidatorOptions> options, SignInManager<DmsUser> signIn, ILoggerFactory logger)
    : SecurityStampValidator<DmsUser>(options, signIn, logger)
{
    public override async Task ValidateAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieValidatePrincipalContext context)
    {
        try
        {
            await base.ValidateAsync(context);
        }
        catch (Exception ex) when (DatabaseSetup.IsDatabaseFailure(ex))
        {
            Logger.LogWarning("The sign-in of {User} could not be checked, the database does not answer", context.Principal?.Identity?.Name);
        }
    }
}
