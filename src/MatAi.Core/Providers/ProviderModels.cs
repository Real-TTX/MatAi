using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;

namespace MatAi.Core.Providers;

/// <summary>Where a request goes: the profile (with its key in plain text, only in memory for the request) and the real model.</summary>
public sealed record ProviderTarget(long ProfileId, string ProfileName, ProviderKind Kind, string BaseUrl, string? ApiKey, string? ApiVersion, string? Organization, string Model)
{
    /// <summary>Never the key: a target may end up in a log line.</summary>
    public override string ToString() => $"{ProfileName} ({Kind}) {Model}";
}

/// <summary>The tokens of a request as the provider counted them.</summary>
public sealed record ProviderUsage(int InputTokens, int OutputTokens);

/// <summary>A finished answer, already in the shape of OpenAI's chat completion.</summary>
public sealed record ProviderChatResult(JsonObject Response, ProviderUsage? Usage);

/// <summary>Embeddings in the shape of OpenAI's answer.</summary>
public sealed record ProviderEmbeddingResult(JsonObject Response, int InputTokens);

/// <summary>
/// A provider failed: its status (null when it did not answer at all) and a short message for people (never a key). A client error (400, 413, 422) is the
/// request's fault: it does not mark the profile as failing.
/// </summary>
public sealed class ProviderException : Exception
{
    public ProviderException(string message, int? statusCode = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }

    public bool IsClientError => StatusCode is 400 or 413 or 422;
}

/// <summary>An answer that arrives in pieces, already as chunks of OpenAI's chat completion stream.</summary>
public interface IProviderStream : IAsyncDisposable
{
    IAsyncEnumerable<JsonObject> ChunksAsync(CancellationToken ct);

    /// <summary>The tokens, once the provider said them (usually with the last chunk).</summary>
    ProviderUsage? Usage { get; }
}

/// <summary>One protocol: OpenAI (and everything that speaks it), Anthropic's Messages or Gemini.</summary>
public interface IProviderAdapter
{
    /// <summary>A chat completion; <paramref name="request"/> is OpenAI's request body (the adapter sets the model of the target).</summary>
    Task<ProviderChatResult> ChatAsync(ProviderTarget target, JsonObject request, CancellationToken ct);

    /// <summary>Opens the stream; it throws before the first chunk when the provider refuses, so the gateway can still try the next one.</summary>
    Task<IProviderStream> StreamAsync(ProviderTarget target, JsonObject request, CancellationToken ct);

    Task<ProviderEmbeddingResult> EmbedAsync(ProviderTarget target, JsonObject request, CancellationToken ct);

    /// <summary>The models the provider offers (the connection test).</summary>
    Task<IReadOnlyList<string>> ListModelsAsync(ProviderTarget target, CancellationToken ct);
}

/// <summary>The public addresses of the providers, and which kinds need an address of their own.</summary>
public static class ProviderDefaults
{
    public const string AzureApiVersion = "2024-10-21";
    public const string AnthropicVersion = "2023-06-01";

    public static string? BaseUrl(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAi => "https://api.openai.com/v1",
        ProviderKind.Anthropic => "https://api.anthropic.com",
        ProviderKind.Gemini => "https://generativelanguage.googleapis.com",
        ProviderKind.Mistral => "https://api.mistral.ai/v1",
        ProviderKind.Ollama => "http://ollama:11434/v1",
        ProviderKind.ChatGpt => ChatGpt.ChatGptEndpoints.Default.BackendBase,
        _ => null,
    };

    public static bool NeedsBaseUrl(ProviderKind kind) => kind is ProviderKind.AzureOpenAi or ProviderKind.OpenAiCompatible;

    /// <summary>A local server (Ollama, LM Studio) often has no key; a ChatGPT account signs in instead.</summary>
    public static bool NeedsKey(ProviderKind kind) => kind is not (ProviderKind.OpenAiCompatible or ProviderKind.Ollama or ProviderKind.ChatGpt);

    /// <summary>A ChatGPT account has neither an address nor a key of its own: it is connected by signing in (<see cref="ChatGpt.ChatGptAccount"/>).</summary>
    public static bool IsAccount(ProviderKind kind) => kind == ProviderKind.ChatGpt;

    public static string Label(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAi => "OpenAI",
        ProviderKind.Anthropic => "Anthropic",
        ProviderKind.Gemini => "Google Gemini",
        ProviderKind.Mistral => "Mistral",
        ProviderKind.AzureOpenAi => "Azure OpenAI",
        ProviderKind.OpenAiCompatible => "OpenAI-compatible",
        ProviderKind.Ollama => "Ollama (local)",
        ProviderKind.ChatGpt => "ChatGPT account",
        _ => kind.ToString(),
    };

    public static string Placeholder(ProviderKind kind) => kind switch
    {
        ProviderKind.AzureOpenAi => "https://my-resource.openai.azure.com",
        ProviderKind.OpenAiCompatible => "http://ollama:11434/v1",
        _ => BaseUrl(kind) ?? string.Empty,
    };
}

/// <summary>Helpers the adapters share: JSON, errors, the lines of a server-sent event stream, a rough token count.</summary>
public static class ProviderHttp
{
    public const string ClientName = "providers";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>How MatAi writes JSON to its callers: letters and quotes as they are (<c>'</c>, <c>ü</c>), like OpenAI does. Never used inside HTML.</summary>
    public static readonly JsonSerializerOptions Output = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The text piece of a chunk of OpenAI's stream (<c>choices[0].delta.content</c>); null for a chunk without one (the usage chunk has no choices).</summary>
    public static string? DeltaText(JsonObject chunk)
        => chunk["choices"] is JsonArray { Count: > 0 } choices && choices[0]?["delta"]?["content"] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>The text of the answer of a chat completion (<c>choices[0].message.content</c>), empty when there is none.</summary>
    public static string MessageText(JsonObject response)
        => response["choices"] is JsonArray { Count: > 0 } choices ? TextOf(choices[0]?["message"]?["content"]) : string.Empty;

    public static StringContent Body(JsonNode node) => new(node.ToJsonString(), Encoding.UTF8, "application/json");

    /// <summary>Sends a request; a refusal becomes a <see cref="ProviderException"/> with the provider's own message (its <c>error.message</c>).</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request, string provider, CancellationToken ct, bool stream = false)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"{provider} cannot be reached: {ex.Message}", null, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException($"{provider} did not answer in time.", (int)HttpStatusCode.GatewayTimeout, ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var text = await SafeReadAsync(response, ct);
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new ProviderException($"{provider} answered {status}: {ErrorMessage(text)}", status);
        }

        return response;
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            return text.Length > 4000 ? text[..4000] : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return string.Empty;
        }
    }

    public static async Task<JsonObject> ReadObjectAsync(HttpResponseMessage response, string provider, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? throw new ProviderException($"{provider} answered something that is not a JSON object.", 502);
        }
        catch (JsonException ex)
        {
            throw new ProviderException($"{provider} answered something that is not JSON.", 502, ex);
        }
    }

    /// <summary>The message of an error answer (<c>{"error": {"message": ...}}</c> or <c>{"error": "..."}</c>), short.</summary>
    public static string ErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "no details";
        }

        try
        {
            var node = JsonNode.Parse(body);
            var error = node?["error"];
            var message = error switch
            {
                JsonObject o => o["message"]?.GetValue<string>(),
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                _ => node?["message"]?.GetValue<string>(),
            };
            return Cut(message ?? body, 300);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return Cut(body, 300);
        }
    }

    /// <summary>The data of each event of a <c>text/event-stream</c> (several data lines joined), without comments and without the event names.</summary>
    public static async IAsyncEnumerable<string> ReadEventsAsync(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    yield return data.ToString();
                    data.Clear();
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line.AsSpan(5).TrimStart(' '));
            }
        }

        if (data.Length > 0)
        {
            yield return data.ToString();
        }
    }

    public static JsonObject? ParseObject(string data)
    {
        try
        {
            return JsonNode.Parse(data) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A rough count of tokens (four characters each) for a provider that does not say.</summary>
    public static int EstimateTokens(string? text) => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;

    /// <summary>The text of an OpenAI message content: a string, or the text parts of an array.</summary>
    public static string TextOf(JsonNode? content) => content switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonArray parts => string.Join("\n", parts.OfType<JsonObject>().Where(p => (string?)p["type"] == "text").Select(p => (string?)p["text"] ?? string.Empty)),
        _ => string.Empty,
    };

    /// <summary>A data URL (<c>data:image/png;base64,....</c>) as its type and its Base64 data; null for anything else.</summary>
    public static (string MediaType, string Data)? DataUrl(string? url)
    {
        if (url is null || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var comma = url.IndexOf(',');
        var semicolon = url.IndexOf(";base64", StringComparison.OrdinalIgnoreCase);
        if (comma < 0 || semicolon < 0 || semicolon > comma)
        {
            return null;
        }

        return (url[5..semicolon], url[(comma + 1)..]);
    }

    /// <summary>The string or the strings of <c>stop</c>.</summary>
    public static JsonArray? StopList(JsonNode? stop) => stop switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => [s],
        JsonArray a => new JsonArray(a.Select(x => (JsonNode?)JsonValue.Create(x?.GetValue<string>())).ToArray()),
        _ => null,
    };

    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public static string NewId(string prefix) => prefix + Guid.NewGuid().ToString("N")[..24];

    public static string Cut(string value, int max) => value.Length <= max ? value : value[..max] + "…";

    /// <summary>An address made of the base and a path, with exactly one slash between them.</summary>
    public static string Join(string baseUrl, string path) => baseUrl.TrimEnd('/') + "/" + path.TrimStart('/');
}
