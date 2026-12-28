using MatAi.Core.Agents;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Chat;

/// <summary>
/// AI Chat: the chat of a signed-in person, like ChatGPT, and MatAi's start page (<c>/</c> and <c>/Chat</c>), in MatAi's shell (MatUi; its own icon on the home screen of MatOS). The past
/// conversations at the side (grouped by day in the browser's time, pinned ones first, a search, rename, pin and delete), the open one in the middle, the composer
/// at the bottom. Sending, streaming, stop, regenerate, edit and the changes of the list are the script's (<c>/chat/api</c>). Only the virtual models the person's
/// role may use are offered, and for a new conversation the agents the role may talk to (<c>?agent=</c> chooses one); a conversation with an agent shows its tool
/// calls and the one that waits.
/// </summary>
public class IndexModel : PageModel
{
    /// <summary>What an empty chat offers to ask (a click sends it).</summary>
    public static readonly IReadOnlyList<(string Icon, string Title, string Prompt)> Starters =
    [
        ("edit", "Write an e-mail", "Help me write a short, friendly e-mail that "),
        ("sparkles", "Explain something", "Explain in simple words how "),
        ("code", "Write code", "Write a function that "),
        ("list-checks", "Make a plan", "Make a step-by-step plan for "),
    ];

    private readonly ConversationService _conversations;
    private readonly VirtualModelService _models;
    private readonly SystemConfigService _config;
    private readonly AgentService _agents;
    private readonly ToolRunService _runs;
    private readonly ChatFileService _files;
    private readonly AgentRunner _runner;

    public IndexModel(ConversationService conversations, VirtualModelService models, SystemConfigService config, AgentService agents, ToolRunService runs, ChatFileService files, AgentRunner runner)
    {
        _files = files;
        _runner = runner;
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

    /// <summary>The agents of the page (offered, or the open conversation's) whose model sees pictures: the composer says so before a picture is sent.</summary>
    public IReadOnlySet<long> SeeingAgents { get; private set; } = new HashSet<long>();

    /// <summary>The conversation belongs to an agent (also one that is gone).</summary>
    public bool IsAgentConversation => Current?.AgentId is not null;

    /// <summary>The tool calls of the open conversation by their id.</summary>
    public IReadOnlyDictionary<long, ToolRun> Runs { get; private set; } = new Dictionary<long, ToolRun>();

    /// <summary>The files of the open conversation by the id of their message: a question's, and those a tool brought, made or showed (<c>_Files</c> draws them).</summary>
    public IReadOnlyDictionary<long, IReadOnlyList<ChatFile>> Files { get; private set; } = new Dictionary<long, IReadOnlyList<ChatFile>>();

    /// <summary>The tool call that waits for the person, if any.</summary>
    public ToolRun? Waiting { get; private set; }

    [BindProperty(SupportsGet = true, Name = "c")]
    public long? ConversationId { get; set; }

    /// <summary>The person's conversations, pinned ones first (the oldest pin on top), then the newest first.</summary>
    public IReadOnlyList<Conversation> Conversations { get; private set; } = [];

    public Conversation? Current { get; private set; }

    public IReadOnlyList<VirtualModel> Models { get; private set; } = [];

    public string SelectedModel { get; private set; } = string.Empty;

    public bool Enabled { get; private set; }

    /// <summary>The id of the last question of the open conversation (it can be changed and asked again).</summary>
    public long? LastQuestionId { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        var userId = User.GetUserId()!.Value;
        var config = await _config.GetAsync(HttpContext.RequestAborted);
        Enabled = config.ChatEnabled;
        if (!Enabled && User.IsAdmin() && HttpContext.Request.Path == "/")
        {
            // The start page of an administrator while the chat is off: the overview of the gateway.
            return Redirect("/Overview");
        }

        Models = await _models.ChatModelsForAsync(User.GetRole(), HttpContext.RequestAborted);
        var all = await _conversations.ListAsync(userId, HttpContext.RequestAborted);
        Conversations = [.. all.Where(c => c.PinnedUtc is not null).OrderBy(c => c.PinnedUtc), .. all.Where(c => c.PinnedUtc is null)];
        if (ConversationId is { } id)
        {
            Current = await _conversations.GetAsync(userId, id, HttpContext.RequestAborted);
            if (Current is null)
            {
                return NotFound();
            }

            Files = await _files.ByMessageAsync(Current, HttpContext.RequestAborted);
            LastQuestionId = Current.Messages.LastOrDefault(m => m.Role == "user")?.Id;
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

        // No model for a plain chat, but agents: a new chat starts with the first agent (the picker then offers no plain chat that could not answer).
        if (Current is null && AgentChoice is null && Models.Count == 0 && Agents.Count > 0)
        {
            AgentChoice = Agents[0].Id;
        }

        var seeing = new HashSet<long>();
        foreach (var agent in Agent is null ? Agents : [Agent])
        {
            if (await _runner.SeesAsync(agent, HttpContext.RequestAborted))
            {
                seeing.Add(agent.Id);
            }
        }

        SeeingAgents = seeing;

        var wanted = Current?.VirtualModel ?? config.DefaultChatModel;
        SelectedModel = Models.FirstOrDefault(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))?.Name ?? Models.FirstOrDefault()?.Name ?? string.Empty;
        return Page();
    }
}
