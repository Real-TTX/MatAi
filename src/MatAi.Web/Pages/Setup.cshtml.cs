using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages;

/// <summary>
/// First start: creates the first administrator and signs them in, then shows the profiles (the next step is to connect a provider). Reachable only while the
/// setup is not done (see <see cref="SetupGuardMiddleware"/>).
/// </summary>
[AllowAnonymous]
public class SetupModel : PageModel
{
    private readonly UserService _users;
    private readonly SetupState _state;
    private readonly SystemConfigService _config;
    private readonly ActivityService _activity;

    public SetupModel(UserService users, SetupState state, SystemConfigService config, ActivityService activity)
    {
        _users = users;
        _state = state;
        _config = config;
        _activity = activity;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public class InputModel
    {
        [Required(ErrorMessage = "Please choose a user name.")]
        [StringLength(128)]
        [RegularExpression(@"^[A-Za-z0-9._@-]+$", ErrorMessage = "Only letters, digits and . _ @ - are allowed.")]
        public string Username { get; set; } = "admin";

        [StringLength(256)]
        public string? DisplayName { get; set; } = "Administrator";

        [StringLength(256)]
        [EmailAddress(ErrorMessage = "Please enter a valid e-mail address.")]
        public string? Email { get; set; }

        [Required(ErrorMessage = "Please choose a password.")]
        [DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;

        [DataType(DataType.Password)]
        [Compare(nameof(Password), ErrorMessage = "The passwords do not match.")]
        public string ConfirmPassword { get; set; } = string.Empty;
    }

    public async Task<IActionResult> OnGetAsync()
        => await _state.IsDoneAsync(HttpContext.RequestServices, HttpContext.RequestAborted) ? RedirectToPage("/Index") : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        // Never a second administrator through this page once the setup is done.
        if (await _state.IsDoneAsync(HttpContext.RequestServices, HttpContext.RequestAborted))
        {
            return RedirectToPage("/Index");
        }

        if (UserService.CheckPassword(Input.Password, Input.Username) is { } weak)
        {
            ModelState.AddModelError("Input.Password", weak);
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var user = await _users.CreateAsync(Input.Username.Trim(), Input.DisplayName ?? Input.Username, Input.Email, Input.Password, UserRole.Admin, mustChangePassword: false, HttpContext.RequestAborted);
        await _config.SetSetupCompletedAsync(true, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.SetupCompleted, user.Username, "The first administrator", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
        await SignInFlow.SignInAsync(HttpContext, user);
        TempData["StatusMessage"] = "Welcome. Connect your first AI provider.";
        return RedirectToPage("/Profiles/Index");
    }
}
