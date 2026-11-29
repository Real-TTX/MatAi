using MatAi.Core.Agents;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Chat;

/// <summary>
/// The chat of a signed-in person: the conversations at the side, the open one in the middle, the composer at the bottom. Sending, streaming, stop and regenerate
/// are the script's (<c>/chat/api</c>); renaming and deleting are posts of this page. Only the virtual models the person's role may use are offered, and for a new
/// conversation the agents the role may talk to (<c>?agent=</c> chooses one); a conversation with an agent shows its tool calls and the one that waits.
/// </summary>
public class IndexModel : PageModel
{
    private readonly ConversationService _conversations;
    private readonly VirtualModelService _models;
    private readonly SystemConfigService _config;
    private readonly AgentService _agents;
    private readonly ToolRunService _runs;

    public IndexModel(ConversationService conversations, VirtualModelService models, SystemConfigService config, AgentService agents, ToolRunService runs)
    {
        _conversations = conversations;
        _models = models;
        _config = config;
        _agents = agents;
        _runs = runs;
    }

    [BindProperty(SupportsGet = true, Name = "agent")]
    public long? AgentChoice { get; set; }

    /// <summary>The agents the person may talk to (offered for a new conversation).</summary>
    public IReadOnlyList<Agent> Agents { get; private set; } = [];

    /// <summary>The agent of the open conversation; null for a plain chat or when it was deleted.</summary>
    public Agent? Agent { get; private set; }

    /// <summary>The conversation belongs to an agent (also one that is gone).</summary>
    public bool IsAgentConversation => Current?.AgentId is not null;

    /// <summary>The tool calls of the open conversation by their id.</summary>
    public IReadOnlyDictionary<long, ToolRun> Runs { get; private set; } = new Dictionary<long, ToolRun>();

    /// <summary>The tool call that waits for the person, if any.</summary>
    public ToolRun? Waiting { get; private set; }

    [BindProperty(SupportsGet = true, Name = "c")]
    public long? ConversationId { get; set; }

    public IReadOnlyList<Conversation> Conversations { get; private set; } = [];

    public Conversation? Current { get; private set; }

    public IReadOnlyList<VirtualModel> Models { get; private set; } = [];

    public string SelectedModel { get; private set; } = string.Empty;

    public bool Enabled { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var userId = User.GetUserId()!.Value;
        var config = await _config.GetAsync(HttpContext.RequestAborted);
        Enabled = config.ChatEnabled;
        Models = await _models.ChatModelsForAsync(User.GetRole(), HttpContext.RequestAborted);
        Conversations = await _conversations.ListAsync(userId, HttpContext.RequestAborted);
        if (ConversationId is { } id)
        {
            Current = await _conversations.GetAsync(userId, id, HttpContext.RequestAborted);
            if (Current is null)
            {
                return NotFound();
            }
        }

        Agents = await _agents.ForChatAsync(User.GetRole(), HttpContext.RequestAborted);
        if (Current?.AgentId is { } agentId)
        {
            Agent = await _agents.FindAsync(agentId, HttpContext.RequestAborted);
            Runs = await _runs.OfConversationAsync(Current.Id, HttpContext.RequestAborted);
            Waiting = await _runs.WaitingAsync(Current.Id, HttpContext.RequestAborted);
        }
        else if (Current is null && AgentChoice is { } chosen && Agents.All(a => a.Id != chosen))
        {
            AgentChoice = null;
        }

        var wanted = Current?.VirtualModel ?? config.DefaultChatModel;
        SelectedModel = Models.FirstOrDefault(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))?.Name ?? Models.FirstOrDefault()?.Name ?? string.Empty;
        return Page();
    }

    public async Task<IActionResult> OnPostRenameAsync(string? title)
    {
        if (ConversationId is { } id && !string.IsNullOrWhiteSpace(title))
        {
            await _conversations.RenameAsync(User.GetUserId()!.Value, id, title, HttpContext.RequestAborted);
        }

        return Redirect("/Chat?c=" + ConversationId);
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (ConversationId is { } id)
        {
            await _conversations.DeleteAsync(User.GetUserId()!.Value, id, HttpContext.RequestAborted);
            TempData["StatusMessage"] = "Conversation deleted.";
        }

        return Redirect("/Chat");
    }
}
