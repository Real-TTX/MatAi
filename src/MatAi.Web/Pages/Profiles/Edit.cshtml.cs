using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Profiles;

/// <summary>Create or change a profile; the key field is empty (a stored key is never sent back), a new value replaces it. Test asks the provider for its models.</summary>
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
            if (!await LoadAsync())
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
        if (Id is not null && !await LoadAsync())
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

        await _activity.WriteAsync(ActivityKind.ProfileChanged, User.GetUsername(), $"{profile.Name} {(Id is null ? "created" : "changed")}" + (string.IsNullOrWhiteSpace(Input.ApiKey) ? string.Empty : ", new key"), ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = Id is null ? "Profile added. Test it, then give a virtual model a route to it." : "Saved.";
        return RedirectToPage(new { id = profile.Id });
    }

    public async Task<IActionResult> OnPostTestAsync()
    {
        if (Id is null || !await LoadAsync())
        {
            return NotFound();
        }

        Test = await _profiles.TestAsync(Id.Value, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ProfileTested, User.GetUsername(), $"{Current!.Name}: {(Test.Ok ? "ok" : Test.Message)}", ct: HttpContext.RequestAborted);
        await LoadAsync();
        ModelState.Clear();
        Input = new InputModel { Name = Current!.Name, Kind = Current.Kind, BaseUrl = Current.BaseUrl, ApiVersion = Current.ApiVersion, Organization = Current.Organization, Enabled = Current.Enabled };
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is null || !await LoadAsync())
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
        TempData["StatusMessage"] = "Profile deleted; its key is gone.";
        return RedirectToPage("/Profiles/Index");
    }

    private async Task<bool> LoadAsync()
    {
        Current = await _profiles.FindAsync(Id!.Value, HttpContext.RequestAborted);
        if (Current is null)
        {
            return false;
        }

        HasKey = Current.ApiKeyProtected is not null;
        UsedBy = await _profiles.UsedByAsync(Current.Id, HttpContext.RequestAborted);
        return true;
    }
}
