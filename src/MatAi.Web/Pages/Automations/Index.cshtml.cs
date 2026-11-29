using MatAi.Core.Activity;
using MatAi.Core.Automations;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Automations;

/// <summary>The automations: their agent, when they run, the next time and the last run; Run now starts one by hand.</summary>
public class IndexModel : PageModel
{
    private readonly AutomationService _automations;
    private readonly ActivityService _activity;

    public IndexModel(AutomationService automations, ActivityService activity)
    {
        _automations = automations;
        _activity = activity;
    }

    public ListView<Automation> List { get; private set; } = default!;

    public IReadOnlyDictionary<long, AutomationRun> LastRuns { get; private set; } = new Dictionary<long, AutomationRun>();

    public async Task OnGetAsync()
    {
        var all = await _automations.ListAsync(HttpContext.RequestAborted);
        LastRuns = await _automations.LastRunsAsync(HttpContext.RequestAborted);
        var state = ListQuery.Text(Request, "state");
        IEnumerable<Automation> rows = state switch
        {
            "on" => all.Where(a => a.Enabled),
            "off" => all.Where(a => !a.Enabled),
            "waiting" => all.Where(a => LastRuns.GetValueOrDefault(a.Id)?.Status == AutomationRunStatus.Waiting),
            _ => all,
        };
        state = state is "on" or "off" or "waiting" ? state : null;
        List = ListBuilder.Build(Request, rows, all.Count, "automations", "/Automations", "Automations", ("automation", "automations"),
            (a, q) => ListBuilder.Has(a.Name, q) || ListBuilder.Has(a.Agent?.Name, q) || ListBuilder.Has(a.Task, q),
            [new FilterField("state", "State", [new("on", "On"), new("off", "Switched off"), new("waiting", "Waits for approval")], state)]);
    }

    public async Task<IActionResult> OnPostRunAsync(long id)
    {
        var (run, error) = await _automations.StartAsync(id, AutomationStart.Manual, byUserId: User.GetUserId(), ct: HttpContext.RequestAborted);
        if (run is null)
        {
            TempData["StatusMessage"] = error;
            TempData["IsError"] = true;
            return RedirectToPage();
        }

        await _activity.WriteAsync(ActivityKind.AutomationChanged, User.GetUsername(), $"Automation {run.AutomationName} started by hand", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Started.";
        return RedirectToPage("/Automations/Run", new { id = run.Id });
    }
}
