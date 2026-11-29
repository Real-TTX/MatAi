using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Agents;

/// <summary>One call of the tool log in full: the input, the arguments, who decided, the output.</summary>
public class RunModel : PageModel
{
    private readonly ToolRunService _runs;
    private readonly UserService _users;

    public RunModel(ToolRunService runs, UserService users)
    {
        _runs = runs;
        _users = users;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long Id { get; set; }

    public ToolRun? Current { get; private set; }

    public string? DecidedBy { get; private set; }

    /// <summary>The conversation is the reader's own (a conversation is its person's only).</summary>
    public bool OwnConversation { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Current = await _runs.FindAsync(Id, HttpContext.RequestAborted);
        if (Current is null)
        {
            return NotFound();
        }

        if (Current.DecidedByUserId is { } by)
        {
            DecidedBy = (await _users.FindAsync(by, HttpContext.RequestAborted))?.Username;
        }

        OwnConversation = Current.UserId == User.GetUserId();
        return Page();
    }
}
