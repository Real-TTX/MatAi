using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatPlatform;

namespace MatAi.Web.Platform;

/// <summary>
/// The bindings of <c>ai.openai</c> for MatPlatform (<c>/api/bindings</c> of a broker such as MatOS, and the Connections area): a binding is a <b>client</b> of the
/// gateway, made by <see cref="ClientService.BindClientAsync"/> (id = the consumer id, its name, <c>managedBy</c>), not a key in the store of MatPlatform, so the client
/// gets the models, limits, tags and instructions of the Clients page. This class only translates. The values: <c>url</c> = where the consumer's server reaches the
/// OpenAI-compatible API (the provider's internal address, with <c>/v1</c>), <c>key</c> = the client's key (only when it was made now), <c>model</c> = the virtual model
/// the consumer asks for by default (its parameter <c>model</c>, else <c>default</c>).
/// </summary>
public sealed class AiBindings(ClientService clients, SystemConfigService config, ActivityService activity, IHttpContextAccessor http) : IMatBindingHandler
{
    /// <summary>The parameter of a consumer: the virtual model it asks for by default (<c>MATAI_MODEL</c>).</summary>
    public const string ModelParam = "model";

    /// <summary>The virtual model of a consumer that names none.</summary>
    public const string DefaultModel = "default";

    public string Capability => MatCapabilities.AiOpenAi;

    public async Task<IReadOnlyList<MatBindingInfo>> ListAsync(CancellationToken ct)
        => [.. (await clients.ListBindingsAsync(ct)).Select(c => new MatBindingInfo(Capability, c.ApiId, c.DisplayName, c.ManagedBy!, Utc(c.CreateDate), c.LastUsedUtc is { } used ? Utc(used) : null))];

    public async Task<MatBindResult> BindAsync(MatBindRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = request.Param(ModelParam, DefaultModel);
        if (!ModelNames.IsValid(model))
        {
            throw new MatBindingRefusedException("params", "The parameter model must be the name of a virtual model (letters, digits and . _ : -).");
        }

        var (binding, error) = await clients.BindClientAsync(request.Consumer.Id, request.Consumer.Name, request.ManagedBy, request.Renew, ct);
        if (binding is null)
        {
            // A client of the same id made in MatAi itself, or managed by someone else: in the way, not taken over.
            throw new MatBindingRefusedException("consumer", error ?? "The client cannot be made.", conflict: true);
        }

        var what = binding.Created ? "made" : binding.Key is null ? "changed" : "changed, new key";
        await activity.WriteAsync(ActivityKind.BindingChanged, Who(request.ManagedBy), $"Client {binding.Client.ApiId} of a binding {what}", ct: ct);
        return new MatBindResult(new Dictionary<string, string?>
        {
            ["url"] = ApiUrl(request.Provider, (await config.GetAsync(ct)).PublicUrl, http.HttpContext?.Request),
            ["key"] = binding.Key,
            ["model"] = model,
        });
    }

    public async Task<bool> UnbindAsync(string consumer, string? managedBy, CancellationToken ct)
    {
        var client = await clients.UnbindClientAsync(consumer, managedBy, ct);
        if (client is null)
        {
            return false;
        }

        await activity.WriteAsync(ActivityKind.BindingChanged, Who(managedBy), $"Client {client.ApiId} of a binding removed", ct: ct);
        return true;
    }

    /// <summary>
    /// The address of the OpenAI-compatible API for the consumer's server: the provider's internal address on the shared network, else <c>MAT_INTERNAL_URL</c>, else its
    /// public address, the public address of the settings, the address of the request; always with <c>/v1</c> (what the OpenAI SDKs take as their base address).
    /// </summary>
    public static string ApiUrl(MatBindingParty provider, string? publicUrl, HttpRequest? request)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var origin = new[] { provider.InternalUrl, Environment.GetEnvironmentVariable(MatPlatformSettings.AppInternalUrlVariable), provider.Url, publicUrl }
            .FirstOrDefault(u => Uri.TryCreate(u, UriKind.Absolute, out _))
            ?? (request is null ? "http://matai:2310" : $"{request.Scheme}://{request.Host}{request.PathBase}");
        return origin.TrimEnd('/') + "/v1";
    }

    /// <summary>A person in the Connections area is in the activity list by name; a broker by its <c>managedBy</c>.</summary>
    private string Who(string? managedBy)
        => http.HttpContext?.User.Identity is { IsAuthenticated: true, Name: { } name } ? name : "platform" + (string.IsNullOrEmpty(managedBy) ? "" : $" ({managedBy})");

    private static DateTimeOffset Utc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));
}
