using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Chat;

/// <summary>
/// The chat of a signed-in person: the conversations at the side, the open one in the middle, the composer at the bottom. Sending, streaming, stop and regenerate
/// are the script's (<c>/chat/api</c>); renaming and deleting are posts of this page. Only the virtual models the person's role may use are offered.
/// </summary>
public class IndexModel : PageModel
{
    private readonly ConversationService _conversations;
    private readonly VirtualModelService _models;
    private readonly SystemConfigService _config;

    public IndexModel(ConversationService conversations, VirtualModelService models, SystemConfigService config)
    {
        _conversations = conversations;
        _models = models;
        _config = config;
    }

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
