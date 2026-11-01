using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Clients;

/// <summary>The clients: the apps with a key for the OpenAI-compatible API, what they may use, their budget and when they last called.</summary>
public class IndexModel : PageModel
{
    private readonly ClientService _clients;
    private readonly UsageService _usage;

    public IndexModel(ClientService clients, UsageService usage)
    {
        _clients = clients;
        _usage = usage;
    }

    public ListView<Client> List { get; private set; } = default!;

    public IReadOnlyDictionary<long, long> Tokens { get; private set; } = new Dictionary<long, long>();

    public async Task OnGetAsync()
    {
        var all = await _clients.ListAsync(HttpContext.RequestAborted);
        Tokens = await _usage.TokensThisMonthByClientAsync(HttpContext.RequestAborted);
        var who = ListQuery.Text(Request, "who");
        IEnumerable<Client> rows = who switch
        {
            "mattiverse" => all.Where(c => c.ManagedBy is not null),
            "manual" => all.Where(c => c.ManagedBy is null),
            "off" => all.Where(c => !c.Enabled),
            _ => all,
        };
        who = who is "mattiverse" or "manual" or "off" ? who : null;

        List = ListBuilder.Build(Request, rows, all.Count, "clients", "/Clients", "Clients", ("client", "clients"),
            (c, q) => ListBuilder.Has(c.DisplayName, q) || ListBuilder.Has(c.ApiId, q) || ListBuilder.Has(c.AllowedModels, q),
            [new FilterField("who", "Made by", [new("mattiverse", "Mattiverse (engine API)"), new("manual", "Here"), new("off", "Switched off")], who)]);
    }
}
