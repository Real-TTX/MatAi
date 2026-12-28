using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;

namespace MatAi.Core.Providers;

/// <summary>
/// The OpenAI protocol: OpenAI itself, Mistral, Azure OpenAI (deployments, <c>api-key</c>, <c>api-version</c>) and every OpenAI-compatible server (Ollama, LM Studio,
/// vLLM). The request goes through nearly as it came (tools, images, response formats), with the real model; the answer comes back as it is.
/// Only OpenAI and Azure take a PDF (the <c>file</c> part): the others read in its place that there was one.
/// </summary>
public sealed class OpenAiAdapter : IProviderAdapter
{
    private readonly IHttpClientFactory _http;

    public OpenAiAdapter(IHttpClientFactory http)
    {
        _http = http;
    }

    public async Task<ProviderChatResult> ChatAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var body = Prepare(target, request, stream: false);
        using var message = Request(target, HttpMethod.Post, ChatPath(target), body);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, Name(target), ct);
        var json = await ProviderHttp.ReadObjectAsync(response, Name(target), ct);
        return new ProviderChatResult(json, UsageOf(json));
    }

    public async Task<IProviderStream> StreamAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var body = Prepare(target, request, stream: true);
        var message = Request(target, HttpMethod.Post, ChatPath(target), body);
        try
        {
            var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, Name(target), ct, stream: true);
            return new Stream(message, response);
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    public async Task<ProviderEmbeddingResult> EmbedAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var body = (JsonObject)request.DeepClone();
        body["model"] = target.Model;
        var path = target.Kind == ProviderKind.AzureOpenAi
            ? $"openai/deployments/{Uri.EscapeDataString(target.Model)}/embeddings?api-version={Version(target)}"
            : "embeddings";
        using var message = Request(target, HttpMethod.Post, path, body);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, Name(target), ct);
        var json = await ProviderHttp.ReadObjectAsync(response, Name(target), ct);
        var tokens = (int?)json["usage"]?["prompt_tokens"] ?? 0;
        return new ProviderEmbeddingResult(json, tokens);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderTarget target, CancellationToken ct)
    {
        var path = target.Kind == ProviderKind.AzureOpenAi ? $"openai/models?api-version={Version(target)}" : "models";
        using var message = Request(target, HttpMethod.Get, path, null);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, Name(target), ct);
        var json = await ProviderHttp.ReadObjectAsync(response, Name(target), ct);
        return (json["data"] as JsonArray)?.OfType<JsonObject>().Select(m => (string?)m["id"]).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList() ?? [];
    }

    /// <summary>The body for the provider: the real model, the stream flag, and for OpenAI and Azure <c>max_completion_tokens</c> (the newer models refuse <c>max_tokens</c>).</summary>
    internal static JsonObject Prepare(ProviderTarget target, JsonObject request, bool stream)
    {
        var body = (JsonObject)request.DeepClone();
        body["model"] = target.Model;
        body.Remove("stream_options");
        if (stream)
        {
            body["stream"] = true;
            // The tokens of a stream come with its last chunk only when asked for (Mistral sends them anyway and does not know the option).
            if (target.Kind != ProviderKind.Mistral)
            {
                body["stream_options"] = new JsonObject { ["include_usage"] = true };
            }
        }
        else
        {
            body.Remove("stream");
        }

        if (target.Kind is ProviderKind.OpenAi or ProviderKind.AzureOpenAi && body["max_tokens"] is { } max && body["max_completion_tokens"] is null)
        {
            body.Remove("max_tokens");
            body["max_completion_tokens"] = max;
        }

        PrepareFiles(target.Kind, body);
        if (target.Kind == ProviderKind.Mistral)
        {
            AnswerTools(body);
        }

        return body;
    }

    /// <summary>Mistral refuses a person's message right after the results of tools (their pictures, a new question): a word of the model goes between them.</summary>
    private static void AnswerTools(JsonObject body)
    {
        var messages = body["messages"] as JsonArray ?? [];
        for (var i = messages.Count - 1; i > 0; i--)
        {
            if (RoleOf(messages[i]) == "user" && RoleOf(messages[i - 1]) == "tool")
            {
                messages.Insert(i, new JsonObject { ["role"] = "assistant", ["content"] = "I have the results." });
            }
        }

        static string? RoleOf(JsonNode? message) => (message as JsonObject)?["role"] is JsonValue role && role.TryGetValue<string>(out var name) ? name : null;
    }

    /// <summary>The PDFs of the messages: checked for OpenAI and Azure (they go through as they came), a sentence for a server that does not know the part.</summary>
    private static void PrepareFiles(ProviderKind kind, JsonObject body)
    {
        var takesPdf = kind is ProviderKind.OpenAi or ProviderKind.AzureOpenAi;
        foreach (var content in (body["messages"] as JsonArray ?? []).OfType<JsonObject>().Select(m => m["content"]).OfType<JsonArray>())
        {
            for (var i = 0; i < content.Count; i++)
            {
                if (content[i] is not JsonObject part || part["type"] is not JsonValue type || !type.TryGetValue<string>(out var name) || name != "file")
                {
                    continue;
                }

                // A file_id is OpenAI's own business: there it goes through, elsewhere it means nothing.
                if (!ContentParts.IsFileId(part))
                {
                    ContentParts.Pdf(part);
                }

                if (!takesPdf)
                {
                    content[i] = ContentParts.Unreadable(part);
                }
            }
        }
    }

    internal static ProviderUsage? UsageOf(JsonObject json)
        => json["usage"] is JsonObject usage
            ? new ProviderUsage((int?)usage["prompt_tokens"] ?? 0, (int?)usage["completion_tokens"] ?? 0)
            : null;

    private static string ChatPath(ProviderTarget target)
        => target.Kind == ProviderKind.AzureOpenAi
            ? $"openai/deployments/{Uri.EscapeDataString(target.Model)}/chat/completions?api-version={Version(target)}"
            : "chat/completions";

    private static string Version(ProviderTarget target) => Uri.EscapeDataString(string.IsNullOrWhiteSpace(target.ApiVersion) ? ProviderDefaults.AzureApiVersion : target.ApiVersion);

    private static string Name(ProviderTarget target) => ProviderDefaults.Label(target.Kind);

    private static HttpRequestMessage Request(ProviderTarget target, HttpMethod method, string path, JsonObject? body)
    {
        var message = new HttpRequestMessage(method, ProviderHttp.Join(target.BaseUrl, path));
        if (!string.IsNullOrEmpty(target.ApiKey))
        {
            if (target.Kind == ProviderKind.AzureOpenAi)
            {
                message.Headers.Add("api-key", target.ApiKey);
            }
            else
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.ApiKey);
            }
        }

        if (target.Kind == ProviderKind.OpenAi && !string.IsNullOrWhiteSpace(target.Organization))
        {
            message.Headers.Add("OpenAI-Organization", target.Organization);
        }

        if (body is not null)
        {
            message.Content = ProviderHttp.Body(body);
        }

        return message;
    }

    /// <summary>The chunks of OpenAI's stream as they come; the tokens from the chunk that has <c>usage</c>.</summary>
    private sealed class Stream : IProviderStream
    {
        private readonly HttpRequestMessage _request;
        private readonly HttpResponseMessage _response;

        public Stream(HttpRequestMessage request, HttpResponseMessage response)
        {
            _request = request;
            _response = response;
        }

        public ProviderUsage? Usage { get; private set; }

        public async IAsyncEnumerable<JsonObject> ChunksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await using var stream = await _response.Content.ReadAsStreamAsync(ct);
            await foreach (var data in ProviderHttp.ReadEventsAsync(stream, ct))
            {
                if (data == "[DONE]")
                {
                    yield break;
                }

                if (ProviderHttp.ParseObject(data) is not { } chunk)
                {
                    continue;
                }

                if (chunk["error"] is not null)
                {
                    throw new ProviderException("The provider stopped with an error: " + ProviderHttp.ErrorMessage(data), 502);
                }

                if (UsageOf(chunk) is { } usage)
                {
                    Usage = usage;
                }

                yield return chunk;
            }
        }

        public ValueTask DisposeAsync()
        {
            _response.Dispose();
            _request.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
