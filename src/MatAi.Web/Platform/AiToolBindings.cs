using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatPlatform;

namespace MatAi.Web.Platform;

/// <summary>
/// The bindings of <c>ai.tools</c> (MatDesign docs/PLATFORM.md "ai.tools", docs/ARCHITECTURE.md "ai.tools"): the consumer has an MCP server and MatAi's agents use
/// its tools. A binding is a credential <em>MCP server</em> of the vault (<see cref="CredentialService.BindToolsAsync"/>): its name is the consumer id, its address the
/// consumer's endpoint (its internal address and the parameter <c>path</c>), its token a key MatAi makes. The consumer gets the key as <c>MAT_AI_TOOLS_KEY</c> and
/// accepts it as the bearer token of its MCP server. No agent gets anything until an administrator grants the credential. This class only translates.
/// </summary>
public sealed class AiToolBindings(CredentialService credentials, SystemConfigService config, ActivityService activity, IHttpContextAccessor http) : IMatBindingHandler
{
    public const string Capability = "ai.tools";

    /// <summary>The parameter of a consumer: where its MCP server answers.</summary>
    public const string PathParam = "path";

    public const string DefaultPath = "/mcp";

    string IMatBindingHandler.Capability => Capability;

    public async Task<IReadOnlyList<MatBindingInfo>> ListAsync(CancellationToken ct)
        => [.. (await credentials.ListBoundAsync(ct)).Select(c => new MatBindingInfo(Capability, c.BoundTo!, c.Name, c.ManagedBy ?? "manual", Utc(c.CreateDate), c.LastUsedUtc is { } used ? Utc(used) : null))];

    public async Task<MatBindResult> BindAsync(MatBindRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var endpoint = Endpoint(request.Consumer, request.Param(PathParam, DefaultPath));
        if (endpoint is null)
        {
            throw new MatBindingRefusedException("params", "MatAi needs the address of the consumer (its internal address) and a path that starts with / (the default is /mcp).");
        }

        var note = $"The tools of {request.Consumer.Name}, connected through {(request.ManagedBy == "manual" ? "the Connections area" : request.ManagedBy)} (ai.tools).";
        var (binding, error) = await credentials.BindToolsAsync(request.Consumer.Id, endpoint, request.ManagedBy, request.Renew, note, ct);
        if (binding is null)
        {
            throw new MatBindingRefusedException("consumer", error ?? "The credential cannot be made.", conflict: true);
        }

        var what = binding.Created ? "made" : binding.Key is null ? "changed" : "changed, new key";
        await activity.WriteAsync(ActivityKind.BindingChanged, Who(request.ManagedBy), $"MCP server {binding.Credential.Name} of a binding {what} ({endpoint})", ct: ct);
        return new MatBindResult(new Dictionary<string, string?>
        {
            [MatCapabilities.Url] = PublicUrl(request.Provider, (await config.GetAsync(ct)).PublicUrl),
            [MatCapabilities.InternalUrl] = request.Provider.InternalUrl ?? Environment.GetEnvironmentVariable(MatPlatformSettings.AppInternalUrlVariable),
            [MatCapabilities.Key] = binding.Key,
        });
    }

    public async Task<bool> UnbindAsync(string consumer, string? managedBy, CancellationToken ct)
    {
        var credential = await credentials.UnbindToolsAsync(consumer, managedBy, ct);
        if (credential is null)
        {
            return false;
        }

        await activity.WriteAsync(ActivityKind.BindingChanged, Who(managedBy), $"MCP server {credential.Name} of a binding removed", ct: ct);
        return true;
    }

    /// <summary>
    /// The MCP endpoint of a consumer: its internal address (the shared network), else its public one, with <paramref name="path"/>; null when there is no
    /// address or the path is not a plain path (it starts with <c>/</c>, no <c>..</c>, no query, no <c>//</c>).
    /// </summary>
    public static string? Endpoint(MatBindingParty consumer, string path)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var origin = new[] { consumer.InternalUrl, consumer.Url }.FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && string.IsNullOrEmpty(url.UserInfo));
        if (origin is null || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal)
            || path.IndexOfAny(['?', '#', '\\', ' ']) >= 0 || path.Length > 200)
        {
            return null;
        }

        return origin.TrimEnd('/') + path;
    }

    private string? PublicUrl(MatBindingParty provider, string? setting)
        => new[] { setting, provider.Url, Environment.GetEnvironmentVariable(MatPlatformSettings.PublicUrlVariable) }.FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out _))?.TrimEnd('/')
            ?? (http.HttpContext?.Request is { } request ? $"{request.Scheme}://{request.Host}{request.PathBase}" : null);

    /// <summary>A person in the Connections area is in the activity list by name; a broker by its <c>managedBy</c>.</summary>
    private string Who(string? managedBy)
        => http.HttpContext?.User.Identity is { IsAuthenticated: true, Name: { } name } ? name : "platform" + (string.IsNullOrEmpty(managedBy) ? "" : $" ({managedBy})");

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));
}
