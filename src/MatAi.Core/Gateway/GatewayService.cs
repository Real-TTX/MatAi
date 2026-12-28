using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Providers;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Gateway;

/// <summary>
/// The gateway: a request for a virtual model becomes a request to a real provider. It checks that the caller may use the model, applies the limits (client,
/// model, pair; the tightest wins), puts the base instructions (and an assistant's prompt) in front of the messages, applies the model's parameters and its
/// cap of output tokens, then tries the routes in order until one answers (a failing or rate-limited provider passes the request to the next). Every request
/// is recorded with its tokens, its time and its cost estimate; the content only for a client with prompt logging.
/// </summary>
public sealed class GatewayService
{
    /// <summary>The parameters a virtual model can set: the name in OpenAI's request and how to read the model's value.</summary>
    private static readonly (string Key, Func<VirtualModel, double?> Value)[] Parameters =
    [
        ("temperature", m => m.Temperature),
        ("top_p", m => m.TopP),
        ("presence_penalty", m => m.PresencePenalty),
        ("frequency_penalty", m => m.FrequencyPenalty),
    ];

    private readonly VirtualModelService _models;
    private readonly ProfileService _profiles;
    private readonly ProviderRegistry _providers;
    private readonly LimitService _limits;
    private readonly UsageService _usage;
    private readonly ClientService _clients;
    private readonly SystemConfigService _config;
    private readonly PolicyService _policies;
    private readonly ILogger<GatewayService> _logger;

    public GatewayService(VirtualModelService models, ProfileService profiles, ProviderRegistry providers, LimitService limits, UsageService usage, ClientService clients, SystemConfigService config, PolicyService policies, ILogger<GatewayService> logger)
    {
        _policies = policies;
        _models = models;
        _profiles = profiles;
        _providers = providers;
        _limits = limits;
        _usage = usage;
        _clients = clients;
        _config = config;
        _logger = logger;
    }

    /// <summary>The virtual models the caller may use: enabled, with at least one route, and on the client's list.</summary>
    public async Task<IReadOnlyList<VirtualModel>> ModelsForAsync(GatewayCaller caller, CancellationToken ct = default)
        => (await _models.ListAsync(ct)).Where(m => m.Enabled && m.Routes.Count > 0 && caller.MayUse(m.Name)).ToList();

    // ------------------------------------------------------------------ the request

    /// <summary>The messages with the model's base instructions and an assistant's prompt in front (<see cref="BuildMessages(IEnumerable{string?}, JsonArray)"/>).</summary>
    public static JsonArray BuildMessages(string? baseInstructions, string? assistantPrompt, JsonArray messages)
        => BuildMessages([baseInstructions, assistantPrompt], messages);

    /// <summary>
    /// The messages as the provider gets them: the instructions in their order, each a system message of its own (the global ones of the settings, the virtual
    /// model's, the app's, an assistant's prompt; empty ones are left out), then the caller's own messages (its system message stays where it was, after them).
    /// </summary>
    public static JsonArray BuildMessages(IEnumerable<string?> instructions, JsonArray messages)
    {
        var result = new JsonArray();
        foreach (var instruction in instructions)
        {
            if (!string.IsNullOrWhiteSpace(instruction))
            {
                result.Add(new JsonObject { ["role"] = "system", ["content"] = instruction });
            }
        }

        foreach (var message in messages)
        {
            result.Add(message?.DeepClone());
        }

        return result;
    }

    /// <summary>
    /// The model's parameters: a value of the model is a default the client may change, or with <see cref="VirtualModel.ParametersLocked"/> always applies. The cap
    /// of the output tokens lowers a larger <c>max_tokens</c> / <c>max_completion_tokens</c> and sets one when the client sent none.
    /// </summary>
    public static void ApplyParameters(JsonObject body, VirtualModel model, int? maxOutputTokens)
    {
        foreach (var (key, value) in Parameters)
        {
            if (value(model) is { } v && (model.ParametersLocked || body[key] is null))
            {
                body[key] = v;
            }
        }

        if (maxOutputTokens is not { } cap)
        {
            return;
        }

        var any = false;
        foreach (var key in new[] { "max_tokens", "max_completion_tokens" })
        {
            if (body[key] is JsonValue value && value.TryGetValue<int>(out var asked))
            {
                any = true;
                if (asked > cap || asked <= 0)
                {
                    body[key] = cap;
                }
            }
        }

        if (!any)
        {
            body["max_tokens"] = cap;
        }
    }

    /// <summary>Checks a chat request and makes it ready; the error in OpenAI's shape otherwise (and nothing is used up).</summary>
    public async Task<(PreparedCall? Call, GatewayError? Error)> PrepareChatAsync(GatewayCaller caller, JsonObject request, IReadOnlyList<RateLimit>? extraLimits = null, CancellationToken ct = default)
    {
        var (model, policy, error) = await ResolveAsync(caller, request, ModelKind.Chat, ct);
        if (model is null)
        {
            return (null, error);
        }

        if (request["messages"] is not JsonArray messages || messages.Count == 0 || messages.Any(m => m is not JsonObject))
        {
            return (null, GatewayError.Invalid("'messages' must be a non-empty array of messages.", "messages"));
        }

        if (await _limits.CheckAsync(caller, model, extraLimits, ct) is { } limited)
        {
            await RecordLimitedAsync(caller, model, limited);
            return (null, limited);
        }

        var body = (JsonObject)request.DeepClone();
        var includeUsage = body["stream_options"]?["include_usage"] is JsonValue include && include.TryGetValue<bool>(out var wants) && wants;
        body.Remove("stream_options");
        body.Remove("stream");
        var global = (await _config.GetAsync(ct)).BaseInstructions;
        body["messages"] = BuildMessages([global, model.BaseInstructions, caller.Client?.Instructions, caller.Assistant?.SystemPrompt, caller.Agent?.Instructions], messages);
        ApplyParameters(body, model, LimitService.MaxOutputTokens(model, LimitService.PairOf(caller.Client, model.Name)));

        var call = new PreparedCall
        {
            Caller = caller,
            Model = model,
            Routes = model.Routes.Where(r => r.Profile is { Enabled: true }).Select(r => new RouteTarget(r.Profile!, r.Model)).ToList(),
            Body = body,
            IncludeUsage = includeUsage,
            Policy = policy,
        };
        return (call, null);
    }

    /// <summary>The answer in one piece (OpenAI's chat completion, its <c>model</c> the virtual model), or the error.</summary>
    public async Task<(JsonObject? Response, GatewayOutcome Outcome)> CompleteAsync(PreparedCall call, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var timeout = await TimeoutAsync(ct);
        var attempts = 0;
        ProviderException? last = null;
        foreach (var route in call.Routes)
        {
            attempts++;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var target = _profiles.Target(route.Profile, route.Model);
                var result = await _providers.For(route.Profile.Kind).ChatAsync(target, call.Body, cts.Token);
                var response = result.Response;
                response["model"] = call.Model.Name;
                var text = ProviderHttp.MessageText(response);
                var usage = result.Usage ?? new ProviderUsage(Estimate(call.Body), ProviderHttp.EstimateTokens(text));
                await SucceededAsync(call, route, usage, timer, attempts, stream: false, text);
                return (response, new GatewayOutcome(null, text, usage.InputTokens, usage.OutputTokens) { Route = Describe(route) });
            }
            catch (ProviderException ex)
            {
                last = ex;
                await FailedRouteAsync(route, ex);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new ProviderException($"{route.Profile.Name} did not answer within {timeout.TotalSeconds:0} s.", 504);
                await FailedRouteAsync(route, last);
            }
        }

        return (null, await AllFailedAsync(call, last, timer, attempts, stream: false));
    }

    /// <summary>
    /// The answer as a stream: <paramref name="onStart"/> once the first chunk is there (until then a failing provider passes the request to the next one),
    /// then <paramref name="onChunk"/> for every chunk of OpenAI's stream (its <c>model</c> the virtual model). After the start an error ends the stream: the
    /// outcome says so and the caller writes it as the last event.
    /// </summary>
    public async Task<GatewayOutcome> StreamAsync(PreparedCall call, Func<Task> onStart, Func<JsonObject, Task> onChunk, CancellationToken ct = default)
    {
        var timer = Stopwatch.StartNew();
        var timeout = await TimeoutAsync(ct);
        var attempts = 0;
        ProviderException? last = null;
        foreach (var route in call.Routes)
        {
            attempts++;
            var text = new StringBuilder();
            var started = false;
            var usageSent = false;
            IProviderStream? stream = null;
            try
            {
                var target = _profiles.Target(route.Profile, route.Model);
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(timeout);
                    try
                    {
                        stream = await _providers.For(route.Profile.Kind).StreamAsync(target, call.Body, cts.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new ProviderException($"{route.Profile.Name} did not answer within {timeout.TotalSeconds:0} s.", 504);
                    }
                }

                await foreach (var chunk in stream.ChunksAsync(ct))
                {
                    if (!started)
                    {
                        started = true;
                        await onStart();
                    }

                    if (chunk["choices"] is JsonArray { Count: 0 } && chunk["usage"] is JsonObject)
                    {
                        // The provider's usage chunk: for a client that asked for it.
                        if (!call.IncludeUsage)
                        {
                            continue;
                        }

                        usageSent = true;
                    }
                    else if (chunk["usage"] is JsonObject && !call.IncludeUsage)
                    {
                        chunk.Remove("usage");
                    }

                    chunk["model"] = call.Model.Name;
                    if (ProviderHttp.DeltaText(chunk) is { } s)
                    {
                        text.Append(s);
                    }

                    await onChunk(chunk);
                }

                if (!started)
                {
                    started = true;
                    await onStart();
                }

                var usage = stream.Usage ?? new ProviderUsage(Estimate(call.Body), ProviderHttp.EstimateTokens(text.ToString()));
                if (call.IncludeUsage && !usageSent)
                {
                    await onChunk(UsageChunk(call.Model.Name, usage));
                }

                await SucceededAsync(call, route, usage, timer, attempts, stream: true, text.ToString());
                return new GatewayOutcome(null, text.ToString(), usage.InputTokens, usage.OutputTokens) { Route = Describe(route) };
            }
            catch (Exception raw) when (raw is ProviderException or IOException or HttpRequestException)
            {
                var ex = raw as ProviderException ?? new ProviderException($"{route.Profile.Name} broke off: {raw.Message}", 502, raw);
                if (!started)
                {
                    last = ex;
                    await FailedRouteAsync(route, ex);
                    continue;
                }

                // Part of the answer is out: no other provider can continue it.
                await FailedRouteAsync(route, ex);
                var usage = stream?.Usage ?? new ProviderUsage(Estimate(call.Body), ProviderHttp.EstimateTokens(text.ToString()));
                await RecordAsync(call, route, usage, timer, attempts, UsageStatus.Failed, stream: true, ex.Message);
                return new GatewayOutcome(GatewayError.Upstream(ex.Message), text.ToString(), usage.InputTokens, usage.OutputTokens) { Route = Describe(route) };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller went away or pressed Stop: what was produced counts.
                var usage = stream?.Usage ?? new ProviderUsage(Estimate(call.Body), ProviderHttp.EstimateTokens(text.ToString()));
                await RecordAsync(call, route, usage, timer, attempts, UsageStatus.Cancelled, stream: true, "Stopped by the caller.");
                return new GatewayOutcome(null, text.ToString(), usage.InputTokens, usage.OutputTokens, Cancelled: true) { Route = Describe(route) };
            }
            finally
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }
            }
        }

        return await AllFailedAsync(call, last, timer, attempts, stream: true);
    }

    // ------------------------------------------------------------------ embeddings

    /// <summary>Embeddings for a virtual model of the kind embedding, with the same access, limits and fallbacks as a chat.</summary>
    public async Task<(JsonObject? Response, GatewayError? Error)> EmbedAsync(GatewayCaller caller, JsonObject request, CancellationToken ct = default)
    {
        var (model, policy, error) = await ResolveAsync(caller, request, ModelKind.Embedding, ct);
        if (model is null)
        {
            return (null, error);
        }

        if (request["input"] is null)
        {
            return (null, GatewayError.Invalid("'input' is required.", "input"));
        }

        if (await _limits.CheckAsync(caller, model, null, ct) is { } limited)
        {
            await RecordLimitedAsync(caller, model, limited);
            return (null, limited);
        }

        var call = new PreparedCall
        {
            Caller = caller,
            Model = model,
            Routes = model.Routes.Where(r => r.Profile is { Enabled: true }).Select(r => new RouteTarget(r.Profile!, r.Model)).ToList(),
            Body = request,
            Policy = policy,
        };

        var timer = Stopwatch.StartNew();
        var timeout = await TimeoutAsync(ct);
        var attempts = 0;
        ProviderException? last = null;
        foreach (var route in call.Routes)
        {
            attempts++;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                var result = await _providers.For(route.Profile.Kind).EmbedAsync(_profiles.Target(route.Profile, route.Model), request, cts.Token);
                result.Response["model"] = model.Name;
                await SucceededAsync(call, route, new ProviderUsage(result.InputTokens, 0), timer, attempts, stream: false, null);
                return (result.Response, null);
            }
            catch (ProviderException ex)
            {
                last = ex;
                await FailedRouteAsync(route, ex);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new ProviderException($"{route.Profile.Name} did not answer within {timeout.TotalSeconds:0} s.", 504);
                await FailedRouteAsync(route, last);
            }
        }

        return (null, (await AllFailedAsync(call, last, timer, attempts, stream: false)).Error);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// The virtual model of a request: the one it asks for (on the client's list), then the routing policies (the first that matches sends it to another virtual
    /// model or refuses it). The client's list is checked for the name the request asks for; a policy is the administrator's own decision.
    /// </summary>
    private async Task<(VirtualModel? Model, string? Policy, GatewayError? Error)> ResolveAsync(GatewayCaller caller, JsonObject request, ModelKind kind, CancellationToken ct)
    {
        var name = request["model"] is JsonValue value && value.TryGetValue<string>(out var s) ? s.Trim() : null;
        if (string.IsNullOrEmpty(name))
        {
            return (null, null, GatewayError.Invalid("You must provide a model parameter (the name of a virtual model, see GET /v1/models).", "model"));
        }

        if (!ModelNames.IsValid(name) || !caller.MayUse(name))
        {
            return (null, null, GatewayError.ModelNotFound(name));
        }

        var decision = PolicyService.Decide(await _policies.ListAsync(ct), caller.Client?.ApiId, caller.AllTags, name);
        if (decision is { Denied: true })
        {
            return (null, decision.Policy.Name, GatewayError.PolicyDenied(name));
        }

        var model = await _models.FindByNameAsync(decision?.TargetModel ?? name, ct);
        if (model is null || !model.Enabled)
        {
            return (null, null, decision is null ? GatewayError.ModelNotFound(name) : GatewayError.NotConfigured(decision.TargetModel ?? name));
        }

        var policy = decision?.Policy.Name;
        if (model.Kind != kind)
        {
            return (null, null, GatewayError.Invalid(kind == ModelKind.Chat
                ? $"The model '{model.Name}' is for embeddings; use POST /v1/embeddings."
                : $"The model '{model.Name}' is a chat model; use POST /v1/chat/completions.", "model"));
        }

        if (!model.Routes.Any(r => r.Profile is { Enabled: true }))
        {
            return (null, null, model.Routes.Count == 0 ? GatewayError.NotConfigured(model.Name) : GatewayError.ProfilesOff(model.Name));
        }

        if (caller.Client is { } client)
        {
            await _clients.TouchAsync(client.Id, CancellationToken.None);
        }

        return (model, policy, null);
    }

    private async Task<TimeSpan> TimeoutAsync(CancellationToken ct)
        => TimeSpan.FromSeconds(Math.Clamp((await _config.GetAsync(ct)).RequestTimeoutSeconds, SystemConfigService.MinTimeoutSeconds, SystemConfigService.MaxTimeoutSeconds));

    private async Task SucceededAsync(PreparedCall call, RouteTarget route, ProviderUsage usage, Stopwatch timer, int attempts, bool stream, string? text)
    {
        await _profiles.MarkAsync(route.Profile.Id, null, CancellationToken.None);
        await RecordAsync(call, route, usage, timer, attempts, UsageStatus.Ok, stream, null);
        if (call.Caller.Client is { LogPrompts: true } client && text is not null)
        {
            await _usage.WritePromptAsync(client.Id, call.Model.Name, ContentParts.WithoutData(call.Body["messages"])?.ToJsonString() ?? "[]", text);
        }
    }

    private async Task FailedRouteAsync(RouteTarget route, ProviderException ex)
    {
        _logger.LogWarning("Provider {Profile} ({Model}) failed: {Message}", route.Profile.Name, route.Model, ex.Message);
        if (!ex.IsClientError)
        {
            await _profiles.MarkAsync(route.Profile.Id, ex.Message, CancellationToken.None);
        }
    }

    private async Task<GatewayOutcome> AllFailedAsync(PreparedCall call, ProviderException? last, Stopwatch timer, int attempts, bool stream)
    {
        var message = last is null
            ? $"The model '{call.Model.Name}' has no enabled provider."
            : attempts > 1 ? $"Every provider of '{call.Model.Name}' failed ({attempts} tried). The last said: {last.Message}" : last.Message;
        await _usage.RecordAsync(Record(call.Caller, call.Model.Name, null, UsageStatus.Failed, timer, attempts, stream, message));
        var error = last is { IsClientError: true } ? GatewayError.Invalid(message) : GatewayError.Upstream(message);
        return GatewayOutcome.Failed(error);
    }

    private async Task RecordAsync(PreparedCall call, RouteTarget route, ProviderUsage usage, Stopwatch timer, int attempts, UsageStatus status, bool stream, string? error)
    {
        var record = Record(call.Caller, call.Model.Name, route, status, timer, attempts, stream, error);
        record.InputTokens = usage.InputTokens;
        record.OutputTokens = usage.OutputTokens;
        // A ChatGPT account is paid by its plan, not per token: the price list of the API does not apply.
        record.CostMicros = ProviderDefaults.IsAccount(route.Profile.Kind) ? 0 : await _usage.CostAsync(route.Model, usage.InputTokens, usage.OutputTokens);
        await _usage.RecordAsync(record);
    }

    private Task RecordLimitedAsync(GatewayCaller caller, VirtualModel model, GatewayError error)
        => _usage.RecordAsync(Record(caller, model.Name, null, UsageStatus.Limited, null, 0, false, error.Message));

    private static UsageRecord Record(GatewayCaller caller, string model, RouteTarget? route, UsageStatus status, Stopwatch? timer, int attempts, bool stream, string? error) => new()
    {
        Source = caller.Source,
        ClientId = caller.Client?.Id,
        UserId = caller.UserId,
        AssistantId = caller.Assistant?.Id,
        AgentId = caller.Agent?.Id,
        VirtualModel = model,
        ProfileId = route?.Profile.Id,
        ProviderModel = route?.Model,
        LatencyMs = (int)Math.Min(int.MaxValue, timer?.ElapsedMilliseconds ?? 0),
        Status = status,
        Attempts = attempts,
        Stream = stream,
        Error = error,
    };

    private static JsonObject UsageChunk(string model, ProviderUsage usage) => new()
    {
        ["id"] = ProviderHttp.NewId("chatcmpl-"),
        ["object"] = "chat.completion.chunk",
        ["created"] = ProviderHttp.Now(),
        ["model"] = model,
        ["choices"] = new JsonArray(),
        ["usage"] = new JsonObject { ["prompt_tokens"] = usage.InputTokens, ["completion_tokens"] = usage.OutputTokens, ["total_tokens"] = usage.InputTokens + usage.OutputTokens },
    };

    /// <summary>The input tokens of a request for a provider that did not count them: the characters of its messages.</summary>
    private static int Estimate(JsonObject body)
        => (body["messages"] as JsonArray ?? []).OfType<JsonObject>().Sum(m => ProviderHttp.EstimateTokens(ProviderHttp.TextOf(m["content"])) + 4);

    private static string Describe(RouteTarget route) => $"{route.Profile.Name}/{route.Model}";
}
