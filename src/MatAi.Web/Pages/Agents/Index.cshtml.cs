using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Agents;

/// <summary>The agents: their model, the credentials they may use and what runs without asking.</summary>
public class IndexModel : PageModel
{
    private readonly AgentService _agents;

    public IndexModel(AgentService agents)
    {
        _agents = agents;
    }

    public ListView<Agent> List { get; private set; } = default!;

    public async Task OnGetAsync()
    {
        var all = await _agents.ListAsync(HttpContext.RequestAborted);
        var state = ListQuery.Text(Request, "state");
        IEnumerable<Agent> rows = state switch
        {
            "on" => all.Where(a => a.Enabled),
            "off" => all.Where(a => !a.Enabled),
            _ => all,
        };
        state = state is "on" or "off" ? state : null;
        List = ListBuilder.Build(Request, rows, all.Count, "agents", "/Agents", "Agents", ("agent", "agents"),
            (a, q) => ListBuilder.Has(a.Name, q) || ListBuilder.Has(a.Description, q) || ListBuilder.Has(a.VirtualModel, q) || a.Credentials.Any(g => ListBuilder.Has(g.Credential?.Name, q)),
            [new FilterField("state", "State", [new("on", "On"), new("off", "Switched off")], state)]);
    }
}
