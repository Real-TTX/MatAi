using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Users;

/// <summary>The people who sign in to MatAi: administrators manage the gateway, users chat.</summary>
public class IndexModel : PageModel
{
    private readonly UserService _users;

    public IndexModel(UserService users)
    {
        _users = users;
    }

    public ListView<User> List { get; private set; } = default!;

    public async Task OnGetAsync()
    {
        var all = await _users.ListAsync(HttpContext.RequestAborted);
        var role = ListQuery.Text(Request, "role");
        IEnumerable<User> rows = role switch
        {
            "admin" => all.Where(u => u.Role == UserRole.Admin),
            "user" => all.Where(u => u.Role == UserRole.User),
            "off" => all.Where(u => !u.IsActive),
            _ => all,
        };
        role = role is "admin" or "user" or "off" ? role : null;
        List = ListBuilder.Build(Request, rows, all.Count, "people", "/Users", "People", ("person", "people"),
            (u, q) => ListBuilder.Has(u.DisplayName, q) || ListBuilder.Has(u.Username, q) || ListBuilder.Has(u.Email, q),
            [new FilterField("role", "Role", [new("admin", "Administrators"), new("user", "Users"), new("off", "Disabled")], role)]);
    }
}
