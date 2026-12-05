using System.Globalization;
using MatAi.Core.Automations;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Automations;

/// <summary>The runs of the automations, the newest first, narrowed by automation and state.</summary>
public class RunsModel : PageModel
{
    private readonly AutomationService _automations;

    public RunsModel(AutomationService automations)
    {
        _automations = automations;
    }

    public ListView<AutomationRun> List { get; private set; } = default!;

    public Automation? Automation { get; private set; }

    public static string StartLabel(AutomationStart start) => start switch
    {
        AutomationStart.Schedule => "Schedule",
        AutomationStart.Webhook => "Webhook",
        AutomationStart.Mail => "A mail",
        AutomationStart.WhatsApp => "A WhatsApp message",
        _ => "By hand",
    };

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var all = await _automations.ListAsync(ct);
        long? automationId = long.TryParse(ListQuery.Text(Request, "automation"), out var a) ? a : null;
        Automation = automationId is { } id ? all.FirstOrDefault(x => x.Id == id) : null;
        var stateText = ListQuery.Text(Request, "state");
        AutomationRunStatus? state = Enum.TryParse<AutomationRunStatus>(stateText, true, out var s) && Enum.IsDefined(s) ? s : null;
        var runs = await _automations.RunsAsync(automationId, ct: ct);
        var total = runs.Count;
        IEnumerable<AutomationRun> rows = state is { } st ? runs.Where(r => r.Status == st) : runs;
        List = ListBuilder.Build(Request, rows, total, "runs", "/Automations/Runs", "Runs", ("run", "runs"),
            (r, q) => ListBuilder.Has(r.AutomationName, q) || ListBuilder.Has(r.Result, q) || ListBuilder.Has(r.Error, q) || ListBuilder.Has(r.Input, q),
            [
                new FilterField("automation", "Automation", all.Select(x => new FilterOption(x.Id.ToString(CultureInfo.InvariantCulture), x.Name)).ToList(), automationId?.ToString(CultureInfo.InvariantCulture)),
                new FilterField("state", "State",
                    Enum.GetValues<AutomationRunStatus>().Select(v => new FilterOption(v.ToString().ToLowerInvariant(), AutomationService.StatusLabel(v))).ToList(),
                    state?.ToString().ToLowerInvariant()),
            ]);
    }
}
