using MatAi.Core.Activity;
using MatAi.Core.Assistants;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Assistants;

/// <summary>What visitors asked an assistant and what it answered, only when the assistant keeps transcripts, and only for its days.</summary>
public class TranscriptsModel : PageModel
{
    private readonly AssistantService _assistants;
    private readonly ActivityService _activity;

    public TranscriptsModel(AssistantService assistants, ActivityService activity)
    {
        _assistants = assistants;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long Id { get; set; }

    public Assistant? Assistant { get; private set; }

    public IReadOnlyList<AssistantTranscript> Items { get; private set; } = [];

    public PagerModel Pager { get; private set; } = default!;

    public async Task<IActionResult> OnGetAsync()
    {
        Assistant = await _assistants.FindAsync(Id, HttpContext.RequestAborted);
        if (Assistant is null)
        {
            return NotFound();
        }

        var page = ListQuery.Page(Request);
        var (items, total) = await _assistants.TranscriptsAsync(Id, (page - 1) * ListBuilder.PageSize, ListBuilder.PageSize, HttpContext.RequestAborted);
        Items = items;
        Pager = new PagerModel { Page = page, PageSize = ListBuilder.PageSize, Total = total, Url = p => $"/Assistants/Transcripts?id={Id}&page={p}" };
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        Assistant = await _assistants.FindAsync(Id, HttpContext.RequestAborted);
        if (Assistant is null)
        {
            return NotFound();
        }

        var count = await _assistants.DeleteTranscriptsAsync(Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.AssistantChanged, User.GetUsername(), $"{Assistant.Name}: {count} transcripts deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{count} transcripts deleted.";
        return RedirectToPage(new { id = Id });
    }
}
