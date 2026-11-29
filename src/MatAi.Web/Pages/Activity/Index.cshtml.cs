using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Activity;

/// <summary>The activity list: sign-ins and what administrators changed, newest first, 90 days.</summary>
public class IndexModel : PageModel
{
    private readonly ActivityService _activity;

    public IndexModel(ActivityService activity)
    {
        _activity = activity;
    }

    public IReadOnlyList<ActivityEntry> Items { get; private set; } = [];

    public ToolbarModel Toolbar { get; private set; } = default!;

    public PagerModel Pager { get; private set; } = default!;

    public bool Filtered => Toolbar.SearchActive || Toolbar.ActiveFilters > 0;

    public static string Label(ActivityKind kind) => kind switch
    {
        ActivityKind.SignIn => "Sign-in",
        ActivityKind.SignInFailed => "Failed sign-in",
        ActivityKind.SignOut => "Sign-out",
        ActivityKind.SetupCompleted => "Setup",
        ActivityKind.SettingsChanged => "Settings",
        ActivityKind.UserChanged => "Person",
        ActivityKind.ProfileChanged => "Profile",
        ActivityKind.ProfileTested => "Profile test",
        ActivityKind.ModelChanged => "Virtual model",
        ActivityKind.ClientChanged => "Client",
        ActivityKind.ClientKeyIssued => "Client key",
        ActivityKind.AssistantChanged => "Assistant",
        ActivityKind.PricesChanged => "Prices",
        ActivityKind.TwoFactorChanged => "Second step",
        ActivityKind.PasswordChanged => "Password",
        ActivityKind.LinkedWithIdentity => "MatIdentity link",
        ActivityKind.PolicyChanged => "Routing policy",
        ActivityKind.BindingChanged => "Binding",
        ActivityKind.CredentialChanged => "Credential",
        ActivityKind.AgentChanged => "Agent",
        ActivityKind.AutomationChanged => "Automation",
        _ => kind.ToString(),
    };

    public async Task OnGetAsync()
    {
        var q = ListQuery.Text(Request, "q");
        var kindText = ListQuery.Text(Request, "kind");
        ActivityKind? kind = Enum.TryParse<ActivityKind>(kindText, out var k) ? k : null;
        var page = ListQuery.Page(Request);
        var (items, total) = await _activity.PageAsync(kind, q, (page - 1) * 25, 25, HttpContext.RequestAborted);
        Items = items;
        Toolbar = new ToolbarModel
        {
            Id = "activity",
            Action = "/Activity",
            Label = "Activity",
            Search = q,
            SearchPlaceholder = "Search the activity",
            SearchField = true,
            Filters = [new FilterField("kind", "What", Enum.GetValues<ActivityKind>().Select(v => new FilterOption(v.ToString(), Label(v))).ToList(), kind?.ToString())],
            Total = total,
            Matching = total,
            Noun = total == 1 ? "entry" : "entries",
        };
        Pager = new PagerModel { Page = page, PageSize = 25, Total = total, Url = Toolbar.UrlWithPage };
    }
}
