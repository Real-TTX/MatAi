using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers;

namespace MatAi.Web.Api;

/// <summary>
/// The OpenAI-compatible API for the apps (<c>/v1</c>): <c>GET /v1/models</c> (the virtual models the client may use), <c>POST /v1/chat/completions</c> (with
/// <c>stream: true</c> as server-sent events, tools and images passed on), <c>POST /v1/embeddings</c>. The key of the client comes as
/// <c>Authorization: Bearer mai-…</c>. Errors are OpenAI's (<c>{"error": {...}}</c>), so every OpenAI SDK understands them.
/// </summary>
public static class OpenAiEndpoints
{
    /// <summary>The wrong keys one address may try per minute before it gets 429 instead of 401.</summary>
    public const int WrongKeysPerMinute = 30;

    private const string ClientItem = "matai:client";

    public static void MapOpenAiApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/v1").AllowAnonymous().DisableAntiforgery().AddEndpointFilter(RequireClientAsync);

        api.MapGet("/models", async (HttpContext http, GatewayService gateway, CancellationToken ct) =>
        {
            var models = await gateway.ModelsForAsync(GatewayCaller.ForClient(ClientOf(http)), ct);
            return Results.Json(new JsonObject
            {
                ["object"] = "list",
                ["data"] = new JsonArray(models.Select(m => (JsonNode)Model(m)).ToArray()),
            });
        });

        api.MapGet("/models/{id}", async (string id, HttpContext http, GatewayService gateway, CancellationToken ct) =>
        {
            var model = (await gateway.ModelsForAsync(GatewayCaller.ForClient(ClientOf(http)), ct)).FirstOrDefault(m => string.Equals(m.Name, id, StringComparison.OrdinalIgnoreCase));
            return model is null ? Error(GatewayError.ModelNotFound(id)) : Results.Json(Model(model));
        });

        api.MapPost("/chat/completions", async (HttpContext http, GatewayService gateway, CancellationToken ct) =>
        {
            if (await ReadAsync(http, ct) is not { } request)
            {
                return Error(GatewayError.Invalid("The body must be a JSON object (OpenAI's chat completion request)."));
            }

            var (call, error) = await gateway.PrepareChatAsync(CallerOf(http), request, ct: ct);
            if (call is null)
            {
                return Error(error!);
            }

            if (call.Policy is { } policy)
            {
                // Before a stream starts: which routing policy sent the request to which virtual model (escaped: a header is ASCII).
                http.Response.Headers["X-MatAi-Policy"] = Uri.EscapeDataString(policy) + "; model=" + call.Model.Name;
            }

            var stream = request["stream"] is JsonValue s && s.TryGetValue<bool>(out var wants) && wants;
            if (!stream)
            {
                var (response, outcome) = await gateway.CompleteAsync(call, ct);
                if (response is null)
                {
                    return Error(outcome.Error!);
                }

                if (outcome.Route is { } route)
                {
                    http.Response.Headers["X-MatAi-Route"] = route;
                }

                return Results.Text(response.ToJsonString(ProviderHttp.Output), "application/json");
            }

            var sse = new Sse(http.Response);
            var result = await gateway.StreamAsync(
                call,
                () =>
                {
                    return sse.StartAsync();
                },
                chunk => sse.WriteAsync(chunk),
                ct);

            if (!sse.Started)
            {
                return Error(result.Error ?? GatewayError.Upstream("No answer."));
            }

            if (result.Error is { } late)
            {
                await sse.WriteAsync(late.ToJson());
            }

            await sse.WriteRawAsync("[DONE]");
            return Results.Empty;
        });

        api.MapPost("/embeddings", async (HttpContext http, GatewayService gateway, CancellationToken ct) =>
        {
            if (await ReadAsync(http, ct) is not { } request)
            {
                return Error(GatewayError.Invalid("The body must be a JSON object (OpenAI's embeddings request)."));
            }

            var (response, error) = await gateway.EmbedAsync(CallerOf(http), request, ct);
            return response is null ? Error(error!) : Results.Text(response.ToJsonString(ProviderHttp.Output), "application/json");
        });
    }

    /// <summary>An error in OpenAI's shape with its status (and <c>Retry-After</c> for a rate limit).</summary>
    public static IResult Error(GatewayError error) => new ErrorResult(error);

    private static Client ClientOf(HttpContext http) => (Client)http.Items[ClientItem]!;

    /// <summary>The client of the key with the tags of the request (<c>X-MatAi-Tags</c>) for the routing policies.</summary>
    private static GatewayCaller CallerOf(HttpContext http)
        => GatewayCaller.ForClient(ClientOf(http)) with { Tags = PolicyService.ParseTags(http.Request.Headers[PolicyService.TagsHeader].ToString()) };

    private static JsonObject Model(VirtualModel model) => new()
    {
        ["id"] = model.Name,
        ["object"] = "model",
        ["created"] = new DateTimeOffset(DateTime.SpecifyKind(model.CreateDate, DateTimeKind.Utc)).ToUnixTimeSeconds(),
        ["owned_by"] = "matai",
    };

    private static async Task<JsonObject?> ReadAsync(HttpContext http, CancellationToken ct)
    {
        try
        {
            return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The key of the client (<c>Authorization: Bearer</c>); 401 without a valid one, 429 for an address that tried too many wrong keys.</summary>
    private static async ValueTask<object?> RequireClientAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var counter = http.RequestServices.GetRequiredService<RateCounter>();
        var wrongKeys = new RateLimit("wrong-key:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown"), WrongKeysPerMinute, TimeSpan.FromMinutes(1), "wrong keys");
        if (counter.IsFull(wrongKeys))
        {
            return Error(GatewayError.RateLimited("Too many requests with a wrong key from this address. Try again in a minute.", 60));
        }

        var header = http.Request.Headers.Authorization.ToString();
        var key = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
        var client = await http.RequestServices.GetRequiredService<ClientService>().FindByKeyAsync(key, http.RequestAborted);
        if (client is null)
        {
            counter.TryTake([wrongKeys], out _, out _);
            return Error(GatewayError.InvalidKey());
        }

        http.Items[ClientItem] = client;
        return await next(context);
    }

    private sealed class ErrorResult : IResult
    {
        private readonly GatewayError _error;

        public ErrorResult(GatewayError error)
        {
            _error = error;
        }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = _error.Status;
            if (_error.RetryAfterSeconds is { } retry)
            {
                httpContext.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            httpContext.Response.ContentType = "application/json";
            await httpContext.Response.WriteAsync(_error.ToJson().ToJsonString(ProviderHttp.Output));
        }
    }
}
