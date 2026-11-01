using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Profiles;

/// <summary>The provider connections: a list with its state (answers, fails, not tested), a test per row, create and edit on their own page.</summary>
public class IndexModel : PageModel
{
    private readonly ProfileService _profiles;
    private readonly ActivityService _activity;

    public IndexModel(ProfileService profiles, ActivityService activity)
    {
        _profiles = profiles;
        _activity = activity;
    }

    public ListView<Profile> List { get; private set; } = default!;

    public async Task OnGetAsync()
    {
        var all = await _profiles.ListAsync(HttpContext.RequestAborted);
        var kind = ListQuery.Text(Request, "kind");
        var state = ListQuery.Text(Request, "state");
        IEnumerable<Profile> rows = all;
        if (Enum.TryParse<ProviderKind>(kind, out var k))
        {
            rows = rows.Where(p => p.Kind == k);
        }
        else
        {
            kind = null;
        }

        rows = state switch
        {
            "failing" => rows.Where(p => p.Enabled && p.IsFailing),
            "off" => rows.Where(p => !p.Enabled),
            _ => rows,
        };
        state = state is "failing" or "off" ? state : null;

        List = ListBuilder.Build(Request, rows, all.Count, "profiles", "/Profiles", "Profiles", ("profile", "profiles"),
            (p, q) => ListBuilder.Has(p.Name, q) || ListBuilder.Has(p.BaseUrl, q) || ListBuilder.Has(ProviderDefaults.Label(p.Kind), q),
            [
                new FilterField("kind", "Provider", Enum.GetValues<ProviderKind>().Select(v => new FilterOption(v.ToString(), ProviderDefaults.Label(v))).ToList(), kind),
                new FilterField("state", "State", [new("failing", "Failing"), new("off", "Switched off")], state),
            ]);
    }

    public async Task<IActionResult> OnPostTestAsync(long id)
    {
        var result = await _profiles.TestAsync(id, HttpContext.RequestAborted);
        var profile = await _profiles.FindAsync(id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ProfileTested, User.GetUsername(), $"{profile?.Name}: {(result.Ok ? "ok" : result.Message)}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = (profile?.Name ?? "Profile") + ": " + result.Message;
        TempData["IsError"] = !result.Ok;
        return RedirectToPage();
    }
}
