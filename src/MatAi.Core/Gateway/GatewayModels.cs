using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatAi.Core.Entities;

namespace MatAi.Core.Gateway;

/// <summary>The names of virtual models: what a client sends as <c>model</c>.</summary>
public static partial class ModelNames
{
    /// <summary>The virtual models a fresh MatAi has (without a route until an administrator gives them one).</summary>
    public static readonly IReadOnlyList<string> Standard = ["default", "fast", "smart", "vision", "embed"];

    public static bool IsValid(string? name) => name is not null && NameRegex().IsMatch(name);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$")]
    private static partial Regex NameRegex();
}

/// <summary>
/// Who calls the gateway: an app with its key (<see cref="Client"/>), a person in the chat (<see cref="UserId"/>) or a visitor of a public assistant
/// (<see cref="Assistant"/>). The limits of the client apply only to a client; the limits of the virtual model to everyone.
/// </summary>
public sealed record GatewayCaller(UsageSource Source, Client? Client = null, long? UserId = null, Assistant? Assistant = null, Agent? Agent = null)
{
    /// <summary>The tags of the request (the header <c>X-MatAi-Tags</c>); a routing policy matches them and the tags of the client.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The tags a routing policy sees: the request's and the client's.</summary>
    public IReadOnlyList<string> AllTags => Client is null ? Tags : [.. Tags.Concat(Client.TagList).Distinct(StringComparer.OrdinalIgnoreCase)];

    public static GatewayCaller ForClient(Client client) => new(UsageSource.Api, Client: client);

    public static GatewayCaller ForUser(long userId) => new(UsageSource.Chat, UserId: userId);

    public static GatewayCaller ForAssistant(Assistant assistant) => new(UsageSource.Assistant, Assistant: assistant);

    /// <summary>An agent thinking for a person in the chat: its usage is the agent's, its requests carry the tags <c>agent</c> and <c>agent:&lt;name&gt;</c> for the routing policies.</summary>
    public static GatewayCaller ForAgent(Agent agent, long userId) => new(UsageSource.Agent, UserId: userId, Agent: agent) { Tags = ["agent", "agent:" + agent.Name] };

    /// <summary>Whether the caller may use the virtual model at all (a client only the ones of its list, when it has a list).</summary>
    public bool MayUse(string model)
        => Client?.AllowedList is not { } allowed || allowed.Contains(model, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// An error in the shape of OpenAI's API (<c>{"error": {"message", "type", "param", "code"}}</c>), so the SDKs of the apps understand it: 404 <c>model_not_found</c>,
/// 429 <c>rate_limit_exceeded</c> or <c>insufficient_quota</c>, 400 <c>invalid_request_error</c>, 401 <c>invalid_api_key</c>, 502 when every provider failed.
/// </summary>
public sealed record GatewayError(int Status, string Message, string Type, string? Code, string? Param = null, int? RetryAfterSeconds = null)
{
    public JsonObject ToJson() => new()
    {
        ["error"] = new JsonObject
        {
            ["message"] = Message,
            ["type"] = Type,
            ["param"] = Param,
            ["code"] = Code,
        },
    };

    public static GatewayError ModelNotFound(string? model)
        => new(404, $"The model '{model}' does not exist or you do not have access to it.", "invalid_request_error", "model_not_found", "model");

    public static GatewayError RateLimited(string message, int retryAfterSeconds)
        => new(429, message, "requests", "rate_limit_exceeded", null, retryAfterSeconds);

    public static GatewayError PolicyDenied(string? model)
        => new(403, $"A policy of MatAi does not let this caller use the model '{model}'.", "invalid_request_error", "model_not_allowed", "model");

    public static GatewayError QuotaExceeded(string message)
        => new(429, message, "insufficient_quota", "insufficient_quota");

    public static GatewayError Invalid(string message, string? param = null)
        => new(400, message, "invalid_request_error", null, param);

    public static GatewayError InvalidKey()
        => new(401, "Incorrect API key provided. Send the key of your MatAi client as 'Authorization: Bearer <key>'.", "invalid_request_error", "invalid_api_key");

    public static GatewayError NotConfigured(string model)
        => new(503, $"The model '{model}' has no provider yet. An administrator of MatAi gives it one under Virtual models.", "server_error", "model_not_configured", "model");

    /// <summary>The model has routes, but every profile of them is switched off.</summary>
    public static GatewayError ProfilesOff(string model)
        => new(503, $"Every profile the model '{model}' routes to is switched off. An administrator of MatAi switches one on under Profiles.", "server_error", "model_not_configured", "model");

    public static GatewayError Upstream(string message)
        => new(502, message, "server_error", "upstream_error");
}

/// <summary>A route as the gateway tries it: the profile and the real model.</summary>
public sealed record RouteTarget(Profile Profile, string Model);

/// <summary>A chat request ready to go: the virtual model, its routes in order and the body with the instructions and the limits applied.</summary>
public sealed class PreparedCall
{
    public required GatewayCaller Caller { get; init; }

    public required VirtualModel Model { get; init; }

    public required IReadOnlyList<RouteTarget> Routes { get; init; }

    public required JsonObject Body { get; init; }

    /// <summary>The client asked for the tokens in the last chunk of a stream (<c>stream_options.include_usage</c>).</summary>
    public bool IncludeUsage { get; init; }

    /// <summary>The routing policy that sent the request to <see cref="Model"/>, or null (the request asked for it).</summary>
    public string? Policy { get; init; }
}

/// <summary>How a request through the gateway ended: the answer's text (for the chat and the transcripts), the tokens, or the error.</summary>
public sealed record GatewayOutcome(GatewayError? Error, string Text, int InputTokens, int OutputTokens, bool Cancelled = false)
{
    /// <summary>The profile and the real model that answered (<c>OpenAI/gpt-4o-mini</c>).</summary>
    public string? Route { get; init; }

    public static GatewayOutcome Failed(GatewayError error) => new(error, string.Empty, 0, 0);
}
