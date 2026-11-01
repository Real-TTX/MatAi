using MatAi.Core.Assistants;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Assistants;

/// <summary>The public assistants: a chat for anonymous visitors on its own page and as a widget, each with its prompt, model, budget and limits.</summary>
public class IndexModel : PageModel
{
    private readonly AssistantService _assistants;
    private readonly UsageService _usage;
    private readonly SystemConfigService _config;

    public IndexModel(AssistantService assistants, UsageService usage, SystemConfigService config)
    {
        _assistants = assistants;
        _usage = usage;
        _config = config;
    }

    public ListView<Assistant> List { get; private set; } = default!;

    public IReadOnlyDictionary<long, long> Tokens { get; private set; } = new Dictionary<long, long>();

    public bool Enabled { get; private set; }

    public async Task OnGetAsync()
    {
        Enabled = (await _config.GetAsync(HttpContext.RequestAborted)).AssistantsEnabled;
        var all = await _assistants.ListAsync(HttpContext.RequestAborted);
        var tokens = new Dictionary<long, long>();
        foreach (var assistant in all)
        {
            tokens[assistant.Id] = await _usage.TokensThisMonthAsync(assistantId: assistant.Id, ct: HttpContext.RequestAborted);
        }

        Tokens = tokens;
        List = ListBuilder.Build(Request, all, all.Count, "assistants", "/Assistants", "Assistants", ("assistant", "assistants"),
            (a, q) => ListBuilder.Has(a.Name, q) || ListBuilder.Has(a.Slug, q) || ListBuilder.Has(a.VirtualModel, q));
    }
}
