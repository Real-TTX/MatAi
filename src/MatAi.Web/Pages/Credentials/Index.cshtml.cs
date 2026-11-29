using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Web.Controls;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Credentials;

/// <summary>The vault: every credential with its kind, where it reaches, how many agents may use it and when it was last used.</summary>
public class IndexModel : PageModel
{
    private readonly CredentialService _credentials;

    public IndexModel(CredentialService credentials)
    {
        _credentials = credentials;
    }

    public ListView<Credential> List { get; private set; } = default!;

    /// <summary>How many agents may use each credential.</summary>
    public IReadOnlyDictionary<long, int> Grants { get; private set; } = new Dictionary<long, int>();

    public async Task OnGetAsync()
    {
        var all = await _credentials.ListAsync(HttpContext.RequestAborted);
        Grants = await _credentials.GrantCountsAsync(HttpContext.RequestAborted);
        var kind = ListQuery.Text(Request, "kind");
        CredentialKind? chosen = kind switch
        {
            "ssh-key" => CredentialKind.SshKey,
            "ssh-password" => CredentialKind.SshPassword,
            "api-token" => CredentialKind.ApiToken,
            "mcp" => CredentialKind.McpServer,
            _ => null,
        };
        var rows = chosen is { } k ? all.Where(c => c.Kind == k) : all;
        List = ListBuilder.Build(Request, rows, all.Count, "credentials", "/Credentials", "Credentials", ("credential", "credentials"),
            (c, q) => ListBuilder.Has(c.Name, q) || ListBuilder.Has(CredentialService.TargetOf(c), q) || ListBuilder.Has(c.Note, q),
            [new FilterField("kind", "Kind", [new("ssh-key", "SSH key"), new("ssh-password", "SSH password"), new("api-token", "API token"), new("mcp", "MCP server")], chosen is null ? null : kind)]);
    }
}
