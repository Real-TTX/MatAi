using System.Security.Claims;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace MatAi.Web.Infrastructure;

/// <summary>Names for the authentication scheme and the claims MatAi keeps in its cookie.</summary>
public static class AuthConstants
{
    public const string CookieScheme = "MatAi";

    public const string SessionTokenClaim = "matai:session-token";
    public const string DisplayNameClaim = "matai:display-name";
    public const string MustChangePasswordClaim = "matai:must-change-password";
    public const string ThemeClaim = "matai:theme";
    public const string AdminPolicy = "AdminOnly";
}

/// <summary>Convenience accessors for the claims of the signed-in person.</summary>
public static class ClaimsPrincipalExtensions
{
    public static long? GetUserId(this ClaimsPrincipal principal)
        => long.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static string GetDisplayName(this ClaimsPrincipal principal)
        => principal.FindFirstValue(AuthConstants.DisplayNameClaim) ?? principal.Identity?.Name ?? "Unknown";

    public static string? GetUsername(this ClaimsPrincipal principal) => principal.Identity?.Name;

    public static string? GetSessionToken(this ClaimsPrincipal principal) => principal.FindFirstValue(AuthConstants.SessionTokenClaim);

    public static bool MustChangePassword(this ClaimsPrincipal principal)
        => string.Equals(principal.FindFirstValue(AuthConstants.MustChangePasswordClaim), "true", StringComparison.OrdinalIgnoreCase);

    public static UserRole GetRole(this ClaimsPrincipal principal)
        => Enum.TryParse<UserRole>(principal.FindFirstValue(ClaimTypes.Role), out var role) ? role : UserRole.User;

    public static string GetTheme(this ClaimsPrincipal principal) => principal.FindFirstValue(AuthConstants.ThemeClaim) ?? "system";

    public static bool IsAdmin(this ClaimsPrincipal principal) => principal.IsInRole(nameof(UserRole.Admin));
}

/// <summary>The id of the signed-in person for the audit columns.</summary>
public sealed class HttpCurrentUserAccessor : ICurrentUserAccessor
{
    private readonly IHttpContextAccessor _http;

    public HttpCurrentUserAccessor(IHttpContextAccessor http)
    {
        _http = http;
    }

    public long? UserId => _http.HttpContext?.User.GetUserId();
}

/// <summary>
/// The end of every sign-in (the form, the second step, MatIdentity, the setup): a session in SQLite and the cookie that carries its token. The cookie is
/// rebuilt from the user on every change of role, name or theme.
/// </summary>
public static class SignInFlow
{
    /// <summary>Between the password and the code of the authenticator app: five minutes, then the password again.</summary>
    public const string TwoFactorScheme = "MatAi.2fa";

    public static ClaimsPrincipal Principal(User user, string sessionToken)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Username),
            new(ClaimTypes.Role, user.Role.ToString()),
            new(AuthConstants.DisplayNameClaim, user.DisplayName),
            new(AuthConstants.SessionTokenClaim, sessionToken),
            new(AuthConstants.ThemeClaim, user.Theme),
        };
        if (user.MustChangePassword)
        {
            claims.Add(new Claim(AuthConstants.MustChangePasswordClaim, "true"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthConstants.CookieScheme, ClaimTypes.Name, ClaimTypes.Role));
    }

    /// <summary>Opens a session for <paramref name="user"/> and sets the cookie; an ID token and <c>sid</c> of MatIdentity are kept with the session.</summary>
    public static async Task SignInAsync(HttpContext http, User user, string? idToken = null, string? identitySessionId = null)
    {
        var sessions = http.RequestServices.GetRequiredService<SessionService>();
        var session = await sessions.CreateAsync(user.Id, http.Request.Headers.UserAgent.ToString(), http.Connection.RemoteIpAddress?.ToString(), idToken, identitySessionId, http.RequestAborted);
        await http.RequestServices.GetRequiredService<UserService>().MarkSignedInAsync(user.Id, http.RequestAborted);
        await http.SignInAsync(AuthConstants.CookieScheme, Principal(user, session.Token), new AuthenticationProperties { IsPersistent = true });
    }

    /// <summary>A new cookie for the same session (the theme, the name or the role changed).</summary>
    public static async Task RenewCookieAsync(HttpContext http, User user)
    {
        var token = http.User.GetSessionToken();
        if (!string.IsNullOrEmpty(token))
        {
            await http.SignInAsync(AuthConstants.CookieScheme, Principal(user, token), new AuthenticationProperties { IsPersistent = true });
        }
    }
}

/// <summary>
/// Cookie <c>OnValidatePrincipal</c>: every request checks the session against SQLite, so a session can end on the server (sign-out, a deleted or disabled user,
/// MatIdentity's back-channel logout) and survives a restart of the container. A changed role or name takes effect at the next request.
/// </summary>
public static class SessionValidation
{
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var token = principal?.GetSessionToken();
        var session = string.IsNullOrEmpty(token) ? null : await context.HttpContext.RequestServices.GetRequiredService<SessionService>().ValidateAsync(token, context.HttpContext.RequestAborted);
        if (principal is null || session?.User is null)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(AuthConstants.CookieScheme);
            return;
        }

        var user = session.User;
        if (principal.GetRole() != user.Role || principal.MustChangePassword() != user.MustChangePassword || principal.GetDisplayName() != user.DisplayName)
        {
            context.ReplacePrincipal(SignInFlow.Principal(user, token!));
            context.ShouldRenew = true;
        }
    }
}
