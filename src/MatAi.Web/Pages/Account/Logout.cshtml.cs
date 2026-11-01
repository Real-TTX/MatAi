using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Account;

/// <summary>Signs out: ends the session here, and at MatIdentity too when the session came from there (its ID token is the hint).</summary>
[AllowAnonymous]
public class LogoutModel : PageModel
{
    private readonly SessionService _sessions;
    private readonly ActivityService _activity;

    public LogoutModel(SessionService sessions, ActivityService activity)
    {
        _sessions = sessions;
        _activity = activity;
    }

    public IActionResult OnGet() => User.Identity?.IsAuthenticated == true ? Page() : Redirect("/Account/Login?signedOut=1");

    public async Task<IActionResult> OnPostAsync()
    {
        var token = User.GetSessionToken();
        var session = string.IsNullOrEmpty(token) ? null : await _sessions.FindAsync(token, HttpContext.RequestAborted);
        await _sessions.InvalidateAsync(token, HttpContext.RequestAborted);
        if (User.Identity?.IsAuthenticated == true)
        {
            await _activity.WriteAsync(ActivityKind.SignOut, User.GetUsername(), null, HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
        }

        await HttpContext.SignOutAsync(AuthConstants.CookieScheme);
        if (session?.IdToken is { Length: > 0 } idToken && HttpContext.RequestServices.GetRequiredService<MatPlatformSettings>().IdentityEnabled)
        {
            return MatIdentitySignIn.SignOutAtIdentity(HttpContext, idToken);
        }

        return Redirect("/Account/Login?signedOut=1");
    }
}
