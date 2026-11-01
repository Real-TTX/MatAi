using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Claims;
using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Account;

/// <summary>
/// The local sign-in with user name (or address) and password, then the code of the authenticator app when the account has one. With MatIdentity
/// (<c>MATIDENTITY_AUTHORITY</c>) a visit goes straight on to MatIdentity; the local form stays reachable with <c>?local=1</c> (the way in when MatIdentity is
/// down), <c>?signedOut=1</c> (back from the sign-out there) and <c>?ssoError=1</c> (the sign-in there failed). After a sign-in through MatIdentity whose address
/// matches an account here that is not linked yet, the page shows <c>?local=1&amp;link=1</c>: a complete sign-in of exactly that account links it
/// (<see cref="MatIdentityPendingLink"/>); another account signs in without linking anything; Cancel deletes the pending link.
/// </summary>
[AllowAnonymous]
public class LoginModel : PageModel
{
    private readonly UserService _users;
    private readonly ActivityService _activity;
    private readonly MatPlatformSettings _platform;
    private readonly SystemConfigService _config;
    private readonly ILogger<LoginModel> _logger;

    public LoginModel(UserService users, ActivityService activity, MatPlatformSettings platform, SystemConfigService config, ILogger<LoginModel> logger)
    {
        _users = users;
        _activity = activity;
        _platform = platform;
        _config = config;
        _logger = logger;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string InstanceName { get; private set; } = "MatAi";

    public bool IdentityEnabled => _platform.IdentityEnabled;

    public bool SignedOut { get; private set; }

    public bool SsoError { get; private set; }

    public MatIdentityPendingLink? PendingLink { get; private set; }

    public bool LinkExpired { get; private set; }

    public string? ErrorMessage { get; private set; }

    /// <summary>The address that starts the sign-in at MatIdentity again.</summary>
    public string IdentitySignInUrl => "/Account/Login" + (string.IsNullOrEmpty(ReturnUrl) ? string.Empty : "?returnUrl=" + Uri.EscapeDataString(ReturnUrl));

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter your user name or e-mail.")]
        public string Username { get; set; } = string.Empty;

        [Required(ErrorMessage = "Please enter your password.")]
        [DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (User.Identity?.IsAuthenticated == true)
        {
            return LocalRedirect(Landing());
        }

        var local = Flag("local");
        if (IdentityEnabled && !local && !SignedOut && !SsoError)
        {
            try
            {
                await HttpContext.ChallengeAsync(MatIdentitySignIn.Scheme, new AuthenticationProperties { RedirectUri = Landing() });
                return new EmptyResult();
            }
            catch (InvalidOperationException ex)
            {
                // MatIdentity cannot be reached (its configuration cannot be read): the local form is the way in.
                _logger.LogWarning(ex, "MatIdentity is not reachable, showing the local sign-in.");
                SsoError = true;
            }
        }

        if (PendingLink is not null && string.IsNullOrEmpty(Input.Username))
        {
            Input.Username = PendingLink.Email ?? PendingLink.PreferredUserName ?? string.Empty;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await PrepareAsync();
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var check = await _users.CheckPasswordAsync(Input.Username, Input.Password, HttpContext.RequestAborted);
        switch (check.Outcome)
        {
            case SignInOutcome.Success:
                await CompleteAsync(HttpContext, check.User!, _users, _activity);
                return LocalRedirect(Landing());

            case SignInOutcome.SecondFactor:
                // The pending link of MatIdentity waits for the second step (TwoFactor takes it).
                var ticket = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, check.User!.Id.ToString(CultureInfo.InvariantCulture))], SignInFlow.TwoFactorScheme));
                await HttpContext.SignInAsync(SignInFlow.TwoFactorScheme, ticket);
                return RedirectToPage("/Account/TwoFactor", new { returnUrl = Landing() });

            case SignInOutcome.LockedOut:
                ErrorMessage = "Too many wrong passwords. The account is locked for a few minutes.";
                break;

            case SignInOutcome.Inactive:
                ErrorMessage = "This account is disabled. Ask an administrator.";
                break;

            default:
                ErrorMessage = "The user name or the password is wrong.";
                break;
        }

        await _activity.WriteAsync(ActivityKind.SignInFailed, Input.Username, ErrorMessage, ip, HttpContext.RequestAborted);
        return Page();
    }

    /// <summary>Cancel on <c>?link=1</c>: the account is not linked, the pending link is deleted.</summary>
    public IActionResult OnPostCancelLink()
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect("/Account/Login?local=1");
    }

    /// <summary>
    /// Opens the session of a local sign-in that passed every step. A pending link of MatIdentity is only ever for the account that matched (and is deleted either
    /// way): that account gets the subject, the role of the claim and the ID token and the <c>sid</c> with its session.
    /// </summary>
    public static async Task CompleteAsync(HttpContext http, User user, UserService users, ActivityService activity)
    {
        string? idToken = null;
        string? sessionId = null;
        if (MatIdentityPendingLink.TakeFor(http, user.Id.ToString(CultureInfo.InvariantCulture)) is { } pending
            && await users.LinkExternalAsync(user.Id, AiIdentityUsers.ToPerson(pending), http.RequestAborted) is { } linked)
        {
            user = linked;
            idToken = pending.IdToken;
            sessionId = pending.SessionId;
            await activity.WriteAsync(ActivityKind.LinkedWithIdentity, user.Username, "Linked with MatIdentity", http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted);
        }

        await SignInFlow.SignInAsync(http, user, idToken, sessionId);
        await activity.WriteAsync(ActivityKind.SignIn, user.Username, null, http.Connection.RemoteIpAddress?.ToString(), http.RequestAborted);
    }

    private async Task PrepareAsync()
    {
        InstanceName = (await _config.GetAsync(HttpContext.RequestAborted)).InstanceName;
        SignedOut = Flag("signedOut");
        SsoError = Flag("ssoError");
        PendingLink = MatIdentityPendingLink.Peek(HttpContext);
        LinkExpired = PendingLink is null && Flag("link");
    }

    private bool Flag(string name) => Request.Query[name].ToString() is "1" or "true" or "True";

    private string Landing() => !string.IsNullOrEmpty(ReturnUrl) && LocalUrl.IsLocal(ReturnUrl) ? ReturnUrl : "/";
}
