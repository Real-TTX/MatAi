using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Models;

/// <summary>The virtual models: the names the apps send as <c>model</c>, where each one goes (the route and its fallbacks), and their use this month.</summary>
public class IndexModel : PageModel
{
    private readonly VirtualModelService _models;
    private readonly UsageService _usage;

    public IndexModel(VirtualModelService models, UsageService usage)
    {
        _models = models;
        _usage = usage;
    }

    public ListView<VirtualModel> List { get; private set; } = default!;

    public IReadOnlyDictionary<string, long> TokensThisMonth { get; private set; } = new Dictionary<string, long>();

    public async Task OnGetAsync()
    {
        var all = await _models.ListAsync(HttpContext.RequestAborted);
        var kind = ListQuery.Text(Request, "kind");
        IEnumerable<VirtualModel> rows = all;
        rows = kind switch
        {
            "chat" => rows.Where(m => m.Kind == ModelKind.Chat),
            "embedding" => rows.Where(m => m.Kind == ModelKind.Embedding),
            "unrouted" => rows.Where(m => m.Routes.Count == 0),
            _ => rows,
        };
        kind = kind is "chat" or "embedding" or "unrouted" ? kind : null;

        List = ListBuilder.Build(Request, rows, all.Count, "models", "/Models", "Virtual models", ("virtual model", "virtual models"),
            (m, q) => ListBuilder.Has(m.Name, q) || ListBuilder.Has(m.Description, q) || m.Routes.Any(r => ListBuilder.Has(r.Model, q) || ListBuilder.Has(r.Profile?.Name, q)),
            [new FilterField("kind", "Kind", [new("chat", "Chat"), new("embedding", "Embeddings"), new("unrouted", "Without a route")], kind)]);

        var start = _usage.MonthStart();
        TokensThisMonth = (await _usage.ReportAsync("model", start, start.AddMonths(1), ct: HttpContext.RequestAborted)).ToDictionary(r => r.Key, r => r.TotalTokens, StringComparer.OrdinalIgnoreCase);
    }
}
