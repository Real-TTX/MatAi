using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Automations;

/// <summary>
/// One run: its state, the report, every step (the agent's words and its tool calls), and the call it waits for with Approve and Deny (an administrator decides
/// for the automation's owner; the worker carries it out and goes on). A run that is queued or running looks again by itself.
/// </summary>
public class RunModel : PageModel
{
    private readonly AutomationService _automations;
    private readonly ToolRunService _runs;
    private readonly ActivityService _activity;
    private readonly ChatFileService _files;

    public RunModel(AutomationService automations, ToolRunService runs, ActivityService activity, ChatFileService files)
    {
        _files = files;
        _automations = automations;
        _runs = runs;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long Id { get; set; }

    public AutomationRun? Current { get; private set; }

    public Conversation? Conversation { get; private set; }

    public IReadOnlyDictionary<long, ToolRun> Runs { get; private set; } = new Dictionary<long, ToolRun>();

    /// <summary>The files of the run's conversation by the id of their message (<c>_Files</c> draws them).</summary>
    public IReadOnlyDictionary<long, IReadOnlyList<ChatFile>> Files { get; private set; } = new Dictionary<long, IReadOnlyList<ChatFile>>();

    public ToolRun? Waiting { get; private set; }

    /// <summary>The run's automation (gone when it was deleted).</summary>
    public Automation? Automation { get; private set; }

    /// <summary>Mail the report from this page: MatSMTP is connected, the automation has addresses, the run is not going.</summary>
    public bool CanMail => _automations.CanMail && Automation is { MailTo.Length: > 0 } && Current is { Status: not (AutomationRunStatus.Queued or AutomationRunStatus.Running) };

    public async Task<IActionResult> OnGetAsync()
    {
        Current = await _automations.RunAsync(Id, HttpContext.RequestAborted);
        if (Current is null)
        {
            return NotFound();
        }

        Automation = await _automations.FindAsync(Current.AutomationId, HttpContext.RequestAborted);
        if (Current.ConversationId is { } conversationId)
        {
            Conversation = await _automations.TranscriptAsync(Current, HttpContext.RequestAborted);
            Files = Conversation is null ? Files : await _files.ByMessageAsync(Conversation, HttpContext.RequestAborted);
            Runs = await _runs.OfConversationAsync(conversationId, HttpContext.RequestAborted);
            Waiting = Current.Status == AutomationRunStatus.Waiting ? await _runs.WaitingAsync(conversationId, HttpContext.RequestAborted) : null;
        }

        return Page();
    }

    public async Task<IActionResult> OnPostDecideAsync(long toolRunId, bool approve)
    {
        var error = await _automations.DecideAsync(Id, toolRunId, approve, User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (error is null)
        {
            var run = await _automations.RunAsync(Id, HttpContext.RequestAborted);
            await _activity.WriteAsync(ActivityKind.AutomationChanged, User.GetUsername(), $"Run {Id} of {run?.AutomationName}: a tool call {(approve ? "approved" : "denied")}", ct: HttpContext.RequestAborted);
        }

        TempData["StatusMessage"] = error ?? (approve ? "Approved: the call runs and the run goes on." : "Denied: the run goes on without it.");
        TempData["IsError"] = error is not null;
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostMailAsync()
    {
        var error = await _automations.MailAsync(Id, HttpContext.RequestAborted);
        var run = await _automations.RunAsync(Id, HttpContext.RequestAborted);
        TempData["StatusMessage"] = error ?? $"Mailed to {run?.MailedTo}.";
        TempData["IsError"] = error is not null;
        return RedirectToPage(new { id = Id });
    }

    /// <summary>Sends the report to the sender of the message that started the run (again).</summary>
    public async Task<IActionResult> OnPostReplyAsync()
    {
        var error = await _automations.ReplyAgainAsync(Id, HttpContext.RequestAborted);
        var run = await _automations.RunAsync(Id, HttpContext.RequestAborted);
        TempData["StatusMessage"] = error ?? $"Answered {run?.ReplyTo}.";
        TempData["IsError"] = error is not null;
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostStopAsync()
    {
        var stopped = await _automations.StopAsync(Id, User.GetUserId()!.Value, HttpContext.RequestAborted);
        TempData["StatusMessage"] = stopped ? "Stopped." : "This run cannot be stopped any more.";
        TempData["IsError"] = !stopped;
        return RedirectToPage(new { id = Id });
    }

    public async Task<IActionResult> OnPostAgainAsync()
    {
        var current = await _automations.RunAsync(Id, HttpContext.RequestAborted);
        if (current is null)
        {
            return NotFound();
        }

        var (run, error) = await _automations.StartAsync(current.AutomationId, AutomationStart.Manual, current.Input, User.GetUserId(), HttpContext.RequestAborted);
        if (run is null)
        {
            TempData["StatusMessage"] = error;
            TempData["IsError"] = true;
            return RedirectToPage(new { id = Id });
        }

        return RedirectToPage(new { id = run.Id });
    }
}
