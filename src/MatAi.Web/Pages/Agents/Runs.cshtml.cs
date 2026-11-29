using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Agents;

/// <summary>The tool log: every call of the agents, the newest first, narrowed by agent, credential and state.</summary>
public class RunsModel : PageModel
{
    private readonly ToolRunService _runs;
    private readonly AgentService _agents;
    private readonly CredentialService _credentials;

    public RunsModel(ToolRunService runs, AgentService agents, CredentialService credentials)
    {
        _runs = runs;
        _agents = agents;
        _credentials = credentials;
    }

    public ListView<ToolRun> List { get; private set; } = default!;

    /// <summary>The colour of a state (the words say it too).</summary>
    public static string Tone(ToolRun run) => MatAi.Web.Support.RunView.Tone(run);

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        var agents = await _agents.ListAsync(ct);
        var credentials = await _credentials.ListAsync(ct);
        var agentText = ListQuery.Text(Request, "agent");
        var credentialText = ListQuery.Text(Request, "credential");
        var stateText = ListQuery.Text(Request, "state");
        long? agentId = long.TryParse(agentText, out var a) ? a : null;
        long? credentialId = long.TryParse(credentialText, out var c) ? c : null;
        ToolRunStatus? state = Enum.TryParse<ToolRunStatus>(stateText, true, out var s) && Enum.IsDefined(s) ? s : null;
        var rows = await _runs.ListAsync(agentId, credentialId, state, ct: ct);
        var total = (await _runs.ListAsync(ct: ct)).Count;
        List = ListBuilder.Build(Request, rows, total, "runs", "/Agents/Runs", "Tool calls", ("call", "calls"),
            (r, q) => ListBuilder.Has(r.Input, q) || ListBuilder.Has(r.AgentName, q) || ListBuilder.Has(r.CredentialName, q) || ListBuilder.Has(r.Target, q) || ListBuilder.Has(r.Username, q) || ListBuilder.Has(r.Output, q),
            [
                new FilterField("agent", "Agent", agents.Select(x => new FilterOption(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name)).ToList(), agentId?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new FilterField("credential", "Credential", credentials.Select(x => new FilterOption(x.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Name)).ToList(), credentialId?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                new FilterField("state", "State",
                [
                    new("done", "Ran"), new("waiting", "Waits for approval"), new("denied", "Denied"), new("refused", "Refused"),
                    new("failed", "Failed"), new("timedout", "Timed out"), new("dropped", "Not run"),
                ], state is null ? null : AgentRunner.StatusName(state.Value)),
            ]);
    }
}
