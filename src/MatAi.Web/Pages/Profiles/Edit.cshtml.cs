using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers;
using MatAi.Core.Providers.ChatGpt;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Profiles;

/// <summary>
/// Create or change a profile; the key field is empty (a stored key is never sent back), a new value replaces it. Test asks the provider for its models.
/// A ChatGPT account has no key: its card connects it (the device code of OpenAI, <c>?handler=Connect</c>, then <c>?handler=Account</c> until the person
/// confirmed), shows its state and disconnects it. No token ever reaches the page.
/// </summary>
public class EditModel : PageModel
{
    private readonly ProfileService _profiles;
    private readonly ActivityService _activity;

    public EditModel(ProfileService profiles, ActivityService activity)
    {
        _profiles = profiles;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public bool HasKey { get; private set; }

    public Profile? Current { get; private set; }

    public IReadOnlyList<string> UsedBy { get; private set; } = [];

    public ProfileTest? Test { get; private set; }

    /// <summary>A saved profile of the kind ChatGPT account.</summary>
    public bool IsAccount => Current is not null && ProviderDefaults.IsAccount(Current.Kind);

    /// <summary>The state of the ChatGPT account (null for every other kind).</summary>
    public ChatGptStatus? Account { get; private set; }

    public IReadOnlyList<ChatGptModel> AccountModels { get; private set; } = [];

    public string? AccountModelsError { get; private set; }

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(100)]
        public string Name { get; set; } = string.Empty;

        public ProviderKind Kind { get; set; } = ProviderKind.OpenAi;

        [StringLength(500)]
        public string? BaseUrl { get; set; }

        [StringLength(2000)]
        [DataType(DataType.Password)]
        public string? ApiKey { get; set; }

        public bool ClearKey { get; set; }

        [StringLength(40)]
        public string? ApiVersion { get; set; }

        [StringLength(100)]
        public string? Organization { get; set; }

        public bool Enabled { get; set; } = true;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id is not null)
        {
            if (!await LoadAsync(withAccount: true))
            {
                return NotFound();
            }

            Input = new InputModel
            {
                Name = Current!.Name,
                Kind = Current.Kind,
                BaseUrl = Current.BaseUrl,
                ApiVersion = Current.ApiVersion,
                Organization = Current.Organization,
                Enabled = Current.Enabled,
            };
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (Id is not null && !await LoadAsync(withAccount: true))
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var (profile, errors) = await _profiles.SaveAsync(Id, new ProfileInput(Input.Name, Input.Kind, Input.BaseUrl, Input.ApiKey, Input.ApiVersion, Input.Organization, Input.Enabled, Input.ClearKey), HttpContext.RequestAborted);
        if (profile is null)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
            }

            return Page();
        }

        var newKey = !ProviderDefaults.IsAccount(profile.Kind) && !string.IsNullOrWhiteSpace(Input.ApiKey);
        await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{profile.Name} {(Id is null ? "created" : "changed")}" + (newKey ? ", new key" : string.Empty), ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = Id is not null ? "Saved."
            : ProviderDefaults.IsAccount(profile.Kind) ? "Profile added. Now connect the ChatGPT account."
            : "Profile added. Test it, then give a virtual model a route to it.";
        return RedirectToPage(new { id = profile.Id });
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false))
        {
            return NotFound();
        }

        Test = await _profiles.TestAsync(Id.Value, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ProfileTested, User.GetUsername(), $"{Current!.Name}: {(Test.Ok ? "ok" : Test.Message)}", ct: HttpContext.RequestAborted);
        await LoadAsync(withAccount: true);
        ModelState.Clear();
        Input = new InputModel { Name = Current!.Name, Kind = Current.Kind, BaseUrl = Current.BaseUrl, ApiVersion = Current.ApiVersion, Organization = Current.Organization, Enabled = Current.Enabled };
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false))
        {
            return NotFound();
        }

        if (await _profiles.DeleteAsync(Id.Value, HttpContext.RequestAborted) is { } error)
        {
            TempData["StatusMessage"] = error;
            TempData["IsError"] = true;
            return RedirectToPage(new { id = Id });
        }

        await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{Current!.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = IsAccount ? "Profile deleted; the sign-in of its ChatGPT account is gone." : "Profile deleted; its key is gone.";
        return RedirectToPage("/Profiles/Index");
    }

    /// <summary>Starts the sign-in of the ChatGPT account: OpenAI's code for the person (JSON for the card's script).</summary>
    public async Task<IActionResult> OnPostConnectAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false) || !IsAccount)
        {
            return NotFound();
        }

        var account = _profiles.Account(Current!);
        var (_, error) = await account.StartLoginAsync(HttpContext.RequestAborted);
        if (error is not null)
        {
            return new JsonResult(new { ok = false, error });
        }

        await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{Current!.Name}: the sign-in of the ChatGPT account started", ct: HttpContext.RequestAborted);
        return new JsonResult(new { ok = true, status = StatusJson(await account.GetStatusAsync(poll: false, HttpContext.RequestAborted)) });
    }

    /// <summary>The state of the account for the card's script; while a sign-in is under way it asks OpenAI (at most once per interval) whether it was confirmed.</summary>
    public async Task<IActionResult> OnGetAccountAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false) || !IsAccount)
        {
            return NotFound();
        }

        var account = _profiles.Account(Current!);
        var before = await account.GetStatusAsync(poll: false, HttpContext.RequestAborted);
        var after = await account.GetStatusAsync(poll: true, HttpContext.RequestAborted);
        if (before.Pending is not null && after.Connected && after.ConnectedAt != before.ConnectedAt)
        {
            await _profiles.MarkAsync(Current!.Id, null, HttpContext.RequestAborted);
            await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{Current.Name}: ChatGPT account connected" + (after.Plan is null ? string.Empty : $" ({after.Plan})"), ct: HttpContext.RequestAborted);
        }

        return new JsonResult(StatusJson(after));
    }

    public async Task<IActionResult> OnPostCancelAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false) || !IsAccount)
        {
            return NotFound();
        }

        _profiles.Account(Current!).CancelLogin();
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostDisconnectAsync()
    {
        if (Id is null || !await LoadAsync(withAccount: false) || !IsAccount)
        {
            return NotFound();
        }

        await _profiles.Account(Current!).DisconnectAsync(HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{Current!.Name}: ChatGPT account disconnected", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Disconnected: MatAi forgot the sign-in of the ChatGPT account. Its routes fail until it is connected again.";
        return RedirectToPage(new { id = Id });
    }

    /// <summary>The one shape of an account's state for the script. Never a token.</summary>
    public static object StatusJson(ChatGptStatus s) => new
    {
        connected = s.Connected,
        email = s.Email,
        plan = s.Plan,
        accessExpiresAt = s.AccessExpiresAt,
        connectedAt = s.ConnectedAt,
        lastRefresh = s.LastRefresh,
        error = s.Error,
        loginError = s.LoginError,
        pending = s.Pending is { } p ? new { userCode = p.UserCode, verificationUrl = p.VerificationUrl, expiresAt = p.ExpiresAt, intervalSeconds = p.IntervalSeconds } : null,
    };

    private async Task<bool> LoadAsync(bool withAccount)
    {
        Current = await _profiles.FindAsync(Id!.Value, HttpContext.RequestAborted);
        if (Current is null)
        {
            return false;
        }

        HasKey = Current.ApiKeyProtected is not null;
        UsedBy = await _profiles.UsedByAsync(Current.Id, HttpContext.RequestAborted);
        if (withAccount && IsAccount)
        {
            var account = _profiles.Account(Current);
            Account = await account.GetStatusAsync(poll: false, HttpContext.RequestAborted);
            if (Account.Connected)
            {
                (AccountModels, AccountModelsError) = await account.ListModelsAsync(HttpContext.RequestAborted);
            }
        }

        return true;
    }
}
