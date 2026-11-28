using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Policies;

/// <summary>
/// The routing policies in the order they are checked: what each one matches (an app, a tag, a virtual model) and where it sends the request (or that it refuses it).
/// The first that matches decides (<see cref="PolicyService.Decide"/>); the arrows move a policy up or down.
/// </summary>
public class IndexModel : PageModel
{
    private readonly PolicyService _policies;
    private readonly ClientService _clients;
    private readonly ActivityService _activity;

    public IndexModel(PolicyService policies, ClientService clients, ActivityService activity)
    {
        _policies = policies;
        _clients = clients;
        _activity = activity;
    }

    public ListView<RoutingPolicy> List { get; private set; } = default!;

    /// <summary>The names of the clients by their id, for the column "App".</summary>
    public IReadOnlyDictionary<string, string> ClientNames { get; private set; } = new Dictionary<string, string>();

    /// <summary>The first and the last policy of the whole list (no arrow beyond them).</summary>
    public (long First, long Last) Ends { get; private set; }

    public async Task OnGetAsync()
    {
        var all = await _policies.ListAsync(HttpContext.RequestAborted);
        ClientNames = (await _clients.ListAsync(HttpContext.RequestAborted)).ToDictionary(c => c.ApiId, c => c.DisplayName);
        Ends = all.Count == 0 ? (0, 0) : (all[0].Id, all[^1].Id);
        var action = ListQuery.Text(Request, "action");
        IEnumerable<RoutingPolicy> rows = action switch
        {
            "route" => all.Where(p => p.Action == PolicyAction.Route),
            "deny" => all.Where(p => p.Action == PolicyAction.Deny),
            "off" => all.Where(p => !p.Enabled),
            _ => all,
        };
        action = action is "route" or "deny" or "off" ? action : null;

        List = ListBuilder.Build(Request, rows, all.Count, "policies", "/Policies", "Routing policies", ("policy", "policies"),
            (p, q) => ListBuilder.Has(p.Name, q) || ListBuilder.Has(p.ClientApiId, q) || ListBuilder.Has(p.Tag, q) || ListBuilder.Has(p.RequestedModel, q) || ListBuilder.Has(p.TargetModel, q),
            [new FilterField("action", "Does", [new("route", "Sends elsewhere"), new("deny", "Refuses"), new("off", "Switched off")], action)]);
    }

    public async Task<IActionResult> OnPostMoveAsync(long id, bool up)
    {
        await _policies.MoveAsync(id, up, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.PolicyChanged, User.GetUsername(), $"Routing policy {id} moved {(up ? "up" : "down")}", ct: HttpContext.RequestAborted);
        return RedirectToPage();
    }
}
