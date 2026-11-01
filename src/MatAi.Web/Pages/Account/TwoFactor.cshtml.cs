using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Account;

/// <summary>The second step: the code of the authenticator app, within five minutes of the password (the cookie of <see cref="SignInFlow.TwoFactorScheme"/>).</summary>
[AllowAnonymous]
public class TwoFactorModel : PageModel
{
    private readonly UserService _users;
    private readonly ActivityService _activity;

    public TwoFactorModel(UserService users, ActivityService activity)
    {
        _users = users;
        _activity = activity;
    }

    [BindProperty]
    [Required(ErrorMessage = "Please enter the code.")]
    public string Code { get; set; } = string.Empty;

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync()
        => await PendingUserAsync() is null ? RedirectToPage("/Account/Login") : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        var userId = await PendingUserAsync();
        if (userId is null)
        {
            return RedirectToPage("/Account/Login");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        if (!await _users.VerifyTwoFactorAsync(userId.Value, Code, HttpContext.RequestAborted))
        {
            var failed = await _users.FindAsync(userId.Value, HttpContext.RequestAborted);
            await _activity.WriteAsync(ActivityKind.SignInFailed, failed?.Username, "Wrong code of the authenticator app", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
            ErrorMessage = "The code is not right (or it was used already). Wait for the next one.";
            return Page();
        }

        var user = (await _users.FindAsync(userId.Value, HttpContext.RequestAborted))!;
        await HttpContext.SignOutAsync(SignInFlow.TwoFactorScheme);
        await LoginModel.CompleteAsync(HttpContext, user, _users, _activity);
        return LocalRedirect(!string.IsNullOrEmpty(ReturnUrl) && LocalUrl.IsLocal(ReturnUrl) ? ReturnUrl : "/");
    }

    private async Task<long?> PendingUserAsync()
    {
        var result = await HttpContext.AuthenticateAsync(SignInFlow.TwoFactorScheme);
        return long.TryParse(result.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
    }
}
