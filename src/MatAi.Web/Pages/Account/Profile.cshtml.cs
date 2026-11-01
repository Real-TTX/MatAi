using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Account;

/// <summary>The own account: name and address (tab General), the password (tab Password; a new one ends the other sessions).</summary>
public class ProfileModel : PageModel
{
    private readonly UserService _users;
    private readonly SessionService _sessions;
    private readonly ActivityService _activity;

    public ProfileModel(UserService users, SessionService sessions, ActivityService activity)
    {
        _users = users;
        _sessions = sessions;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true)]
    public string Tab { get; set; } = "general";

    [BindProperty]
    public GeneralInput General { get; set; } = new();

    [BindProperty]
    public PasswordInput Password { get; set; } = new();

    public User? Account { get; private set; }

    public bool MustChange => User.MustChangePassword();

    public TabBarModel Tabs => new()
    {
        Tabs =
        [
            new TabItem { Title = "General", Href = "/Account/Profile", Active = Tab != "password", Icon = "user" },
            new TabItem { Title = "Password", Href = "/Account/Profile?tab=password", Active = Tab == "password", Icon = "key" },
        ],
    };

    public class GeneralInput
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(256)]
        public string DisplayName { get; set; } = string.Empty;

        [StringLength(256)]
        [EmailAddress(ErrorMessage = "Please enter a valid e-mail address.")]
        public string? Email { get; set; }
    }

    public class PasswordInput
    {
        [DataType(DataType.Password)]
        public string? Current { get; set; }

        [DataType(DataType.Password)]
        public string? New { get; set; }

        [DataType(DataType.Password)]
        public string? Confirm { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        Account = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (Account is null)
        {
            return NotFound();
        }

        Tab = MustChange ? "password" : Tab;
        General = new GeneralInput { DisplayName = Account.DisplayName, Email = Account.Email };
        return Page();
    }

    public async Task<IActionResult> OnPostGeneralAsync()
    {
        Tab = "general";
        Account = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        ModelState.ClearValidationState(nameof(Password));
        foreach (var key in ModelState.Keys.Where(k => k.StartsWith("Password.", StringComparison.Ordinal)).ToList())
        {
            ModelState.Remove(key);
        }

        if (Account is null || !ModelState.IsValid)
        {
            return Page();
        }

        await _users.UpdateOwnAsync(Account.Id, General.DisplayName, General.Email, HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostPasswordAsync()
    {
        Tab = "password";
        var id = User.GetUserId()!.Value;
        Account = await _users.FindAsync(id, HttpContext.RequestAborted);
        foreach (var key in ModelState.Keys.Where(k => k.StartsWith("General.", StringComparison.Ordinal)).ToList())
        {
            ModelState.Remove(key);
        }

        if (Account is null)
        {
            return NotFound();
        }

        if (Account.PasswordHash is not null && !await _users.VerifyPasswordAsync(id, Password.Current ?? string.Empty, HttpContext.RequestAborted))
        {
            ModelState.AddModelError("Password.Current", "The current password is not right.");
        }

        if (UserService.CheckPassword(Password.New, Account.Username) is { } weak)
        {
            ModelState.AddModelError("Password.New", weak);
        }
        else if (Password.New != Password.Confirm)
        {
            ModelState.AddModelError("Password.Confirm", "The passwords do not match.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        await _users.SetPasswordAsync(id, Password.New!, mustChange: false, HttpContext.RequestAborted);
        await _sessions.InvalidateAllAsync(id, User.GetSessionToken(), HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.PasswordChanged, Account.Username, "Own password; the other sessions ended", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
        await SignInFlow.RenewCookieAsync(HttpContext, (await _users.FindAsync(id, HttpContext.RequestAborted))!);
        TempData["StatusMessage"] = "Your password is changed.";
        return RedirectToPage(new { tab = "password" });
    }
}
