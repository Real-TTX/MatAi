using MatAi.Core.Assistants;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages;

/// <summary>
/// The start: for an administrator the overview of the gateway (the figures, what still has to be set up, failing profiles, the latest requests); a person who
/// only chats goes straight to the chat.
/// </summary>
public class IndexModel : PageModel
{
    private readonly UsageService _usage;
    private readonly ProfileService _profiles;
    private readonly VirtualModelService _models;
    private readonly ClientService _clients;
    private readonly AssistantService _assistants;
    private readonly ConversationService _conversations;
    private readonly SystemConfigService _config;

    public IndexModel(UsageService usage, ProfileService profiles, VirtualModelService models, ClientService clients, AssistantService assistants, ConversationService conversations, SystemConfigService config)
    {
        _usage = usage;
        _profiles = profiles;
        _models = models;
        _clients = clients;
        _assistants = assistants;
        _conversations = conversations;
        _config = config;
    }

    public UsageSummary Summary { get; private set; } = new(0, 0, 0, 0);

    public IReadOnlyList<Profile> Profiles { get; private set; } = [];

    public IReadOnlyList<VirtualModel> Models { get; private set; } = [];

    public int Clients { get; private set; }

    public int PublicAssistants { get; private set; }

    public int Conversations { get; private set; }

    public IReadOnlyList<UsageRecord> Recent { get; private set; } = [];

    public IReadOnlyDictionary<long, string> ClientNames { get; private set; } = new Dictionary<long, string>();

    public bool ChatEnabled { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        ChatEnabled = (await _config.GetAsync(ct)).ChatEnabled;
        if (!User.IsAdmin())
        {
            return ChatEnabled ? Redirect("/Chat") : Page();
        }

        Summary = await _usage.SummaryAsync(ct);
        Profiles = await _profiles.ListAsync(ct);
        Models = await _models.ListAsync(ct);
        var clients = await _clients.ListAsync(ct);
        Clients = clients.Count;
        ClientNames = clients.ToDictionary(c => c.Id, c => c.DisplayName);
        PublicAssistants = await _assistants.CountPublicAsync(ct);
        Conversations = await _conversations.CountAsync(ct);
        Recent = await _usage.RecentAsync(8, ct: ct);
        return Page();
    }

    public string Caller(UsageRecord record) => record.Source switch
    {
        UsageSource.Api => record.ClientId is { } id && ClientNames.TryGetValue(id, out var name) ? name : "(deleted client)",
        UsageSource.Chat => "Chat",
        UsageSource.Agent => "Agent",
        _ => "Assistant",
    };
}
