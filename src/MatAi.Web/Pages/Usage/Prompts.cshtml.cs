using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Usage;

/// <summary>The prompts and answers of the clients with prompt logging (off by default), kept for the days of the settings; one can be opened, all can be deleted.</summary>
public class PromptsModel : PageModel
{
    private readonly UsageService _usage;
    private readonly ClientService _clients;
    private readonly SystemConfigService _config;
    private readonly ActivityService _activity;

    public PromptsModel(UsageService usage, ClientService clients, SystemConfigService config, ActivityService activity)
    {
        _usage = usage;
        _clients = clients;
        _config = config;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "client")]
    public long? ClientId { get; set; }

    [BindProperty(SupportsGet = true, Name = "show")]
    public long? Show { get; set; }

    public IReadOnlyList<PromptLog> Items { get; private set; } = [];

    public PagerModel Pager { get; private set; } = default!;

    public PromptLog? Selected { get; private set; }

    public IReadOnlyDictionary<long, string> ClientNames { get; private set; } = new Dictionary<long, string>();

    public int Days { get; private set; }

    public int LoggingClients { get; private set; }

    public async Task OnGetAsync()
    {
        var clients = await _clients.ListAsync(HttpContext.RequestAborted);
        ClientNames = clients.ToDictionary(c => c.Id, c => c.DisplayName);
        LoggingClients = clients.Count(c => c.LogPrompts);
        Days = (await _config.GetAsync(HttpContext.RequestAborted)).PromptLogDays;
        var page = ListQuery.Page(Request);
        var (items, total) = await _usage.PromptsAsync(ClientId, (page - 1) * ListBuilder.PageSize, ListBuilder.PageSize, HttpContext.RequestAborted);
        Items = items;
        Pager = new PagerModel { Page = page, PageSize = ListBuilder.PageSize, Total = total, Url = p => "/Usage/Prompts?page=" + p + (ClientId is { } c ? "&client=" + c : string.Empty) };
        if (Show is { } id)
        {
            Selected = await _usage.PromptAsync(id, HttpContext.RequestAborted);
        }
    }

    public async Task<IActionResult> OnPostDeleteAllAsync()
    {
        var count = await _usage.DeleteAllPromptsAsync(HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.SettingsChanged, User.GetUsername(), $"Deleted all {count} logged prompts", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{count} logged prompts deleted.";
        return RedirectToPage();
    }

    public string NameOf(long? clientId) => clientId is { } id && ClientNames.TryGetValue(id, out var name) ? name : "(deleted client)";
}
