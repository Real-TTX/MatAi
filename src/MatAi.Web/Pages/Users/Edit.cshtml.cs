using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Users;

/// <summary>Create or change a person: name, address, role, state, a new password (they change it at the next sign-in), the second step off, delete.</summary>
public class EditModel : PageModel
{
    private readonly UserService _users;
    private readonly SessionService _sessions;
    private readonly ActivityService _activity;

    public EditModel(UserService users, SessionService sessions, ActivityService activity)
    {
        _users = users;
        _sessions = sessions;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public User? Current { get; private set; }

    public bool IsSelf => Current is not null && Current.Id == User.GetUserId();

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a user name.")]
        [StringLength(128)]
        [RegularExpression(@"^[A-Za-z0-9._@-]+$", ErrorMessage = "Only letters, digits and . _ @ - are allowed.")]
        public string Username { get; set; } = string.Empty;

        [StringLength(256)]
        public string? DisplayName { get; set; }

        [StringLength(256)]
        [EmailAddress(ErrorMessage = "Please enter a valid e-mail address.")]
        public string? Email { get; set; }

        public UserRole Role { get; set; } = UserRole.User;

        public bool IsActive { get; set; } = true;

        [DataType(DataType.Password)]
        public string? Password { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is null)
        {
            return Page();
        }

        Current = await _users.FindAsync(Id.Value, HttpContext.RequestAborted);
        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel { Username = Current.Username, DisplayName = Current.DisplayName, Email = Current.Email, Role = Current.Role, IsActive = Current.IsActive };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (Id is not null && (Current = await _users.FindAsync(Id.Value, HttpContext.RequestAborted)) is null)
        {
            return NotFound();
        }

        if (Id is null && UserService.CheckPassword(Input.Password, Input.Username) is { } weak)
        {
            ModelState.AddModelError("Input.Password", weak);
        }
        else if (Id is not null && !string.IsNullOrEmpty(Input.Password) && UserService.CheckPassword(Input.Password, Input.Username) is { } weakNew)
        {
            ModelState.AddModelError("Input.Password", weakNew);
        }

        if (Id is null && await _users.UsernameExistsAsync(Input.Username, HttpContext.RequestAborted))
        {
            ModelState.AddModelError("Input.Username", "This user name is taken.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        long id;
        if (Id is null)
        {
            var user = await _users.CreateAsync(Input.Username, Input.DisplayName ?? Input.Username, Input.Email, Input.Password, Input.Role, mustChangePassword: true, HttpContext.RequestAborted);
            id = user.Id;
        }
        else
        {
            if (await _users.UpdateAsync(Id.Value, new UserInput(Input.Username, Input.DisplayName ?? Input.Username, Input.Email, Input.Role, Input.IsActive), HttpContext.RequestAborted) is { } error)
            {
                ModelState.AddModelError(string.Empty, error);
                return Page();
            }

            id = Id.Value;
            if (!string.IsNullOrEmpty(Input.Password))
            {
                await _users.SetPasswordAsync(id, Input.Password, mustChange: true, HttpContext.RequestAborted);
                await _sessions.InvalidateAllAsync(id, IsSelf ? User.GetSessionToken() : null, HttpContext.RequestAborted);
            }

            if (!Input.IsActive)
            {
                await _sessions.InvalidateAllAsync(id, null, HttpContext.RequestAborted);
            }
        }

        await _activity.WriteAsync(ActivityKind.UserChanged, User.GetUsername(), $"{Input.Username} {(Id is null ? "created" : "changed")}" + (string.IsNullOrEmpty(Input.Password) || Id is null ? string.Empty : ", new password"), ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = Id is null ? "Added. The person chooses a new password at the first sign-in." : "Saved.";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostResetTwoFactorAsync()
    {
        if (Id is null || (Current = await _users.FindAsync(Id.Value, HttpContext.RequestAborted)) is null)
        {
            return NotFound();
        }

        await _users.DisableTwoFactorAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.TwoFactorChanged, User.GetUsername(), $"{Current.Username}: second step switched off by an administrator", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "The second step is off for " + Current.DisplayName + ".";
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is null || (Current = await _users.FindAsync(Id.Value, HttpContext.RequestAborted)) is null)
        {
            return NotFound();
        }

        if (IsSelf)
        {
            TempData["StatusMessage"] = "You cannot delete yourself.";
            TempData["IsError"] = true;
            return RedirectToPage(new { id = Id });
        }

        if (await _users.DeleteAsync(Current.Id, HttpContext.RequestAborted) is { } error)
        {
            TempData["StatusMessage"] = error;
            TempData["IsError"] = true;
            return RedirectToPage(new { id = Id });
        }

        await _activity.WriteAsync(ActivityKind.UserChanged, User.GetUsername(), $"{Current.Username} deleted with the conversations", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.DisplayName} deleted.";
        return RedirectToPage("/Users/Index");
    }
}
