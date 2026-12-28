using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatAi.Core.Providers;

/// <summary>
/// Google's Gemini (the Generative Language API, <c>x-goog-api-key</c>), translated to and from OpenAI's chat completions: system messages become
/// <c>systemInstruction</c>, images and PDFs (data URLs) become <c>inlineData</c>, tools become function declarations and tool calls <c>functionCall</c> /
/// <c>functionResponse</c>. Embeddings through <c>batchEmbedContents</c>.
/// </summary>
public sealed class GeminiAdapter : IProviderAdapter
{
    private readonly IHttpClientFactory _http;

    public GeminiAdapter(IHttpClientFactory http)
    {
        _http = http;
    }

    public async Task<ProviderChatResult> ChatAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        using var message = Request(target, HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(target.Model)}:generateContent", ToGemini(request));
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Gemini", ct);
        var json = await ProviderHttp.ReadObjectAsync(response, "Gemini", ct);
        return FromGemini(json, target.Model);
    }

    public async Task<IProviderStream> StreamAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var message = Request(target, HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(target.Model)}:streamGenerateContent?alt=sse", ToGemini(request));
        try
        {
            var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Gemini", ct, stream: true);
            return new Stream(message, response, target.Model);
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    public async Task<ProviderEmbeddingResult> EmbedAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var inputs = request["input"] switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => [s],
            JsonArray a when a.All(x => x is JsonValue xv && xv.TryGetValue<string>(out _)) => a.Select(x => x!.GetValue<string>()).ToList(),
            _ => throw new ProviderException("Gemini embeds text only (a string or an array of strings).", 400),
        };

        var name = "models/" + target.Model;
        var body = new JsonObject
        {
            ["requests"] = new JsonArray(inputs.Select(text => (JsonNode)new JsonObject
            {
                ["model"] = name,
                ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) },
            }).ToArray()),
        };

        using var message = Request(target, HttpMethod.Post, $"v1beta/models/{Uri.EscapeDataString(target.Model)}:batchEmbedContents", body);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Gemini", ct);
        var json = await ProviderHttp.ReadObjectAsync(response, "Gemini", ct);
        var data = new JsonArray();
        var i = 0;
        foreach (var embedding in (json["embeddings"] as JsonArray ?? []).OfType<JsonObject>())
        {
            data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i++, ["embedding"] = embedding["values"]?.DeepClone() ?? new JsonArray() });
        }

        // Gemini does not count the tokens of embeddings: an estimate.
        var tokens = inputs.Sum(ProviderHttp.EstimateTokens);
        var result = new JsonObject
        {
            ["object"] = "list",
            ["data"] = data,
            ["model"] = target.Model,
            ["usage"] = new JsonObject { ["prompt_tokens"] = tokens, ["total_tokens"] = tokens },
        };
        return new ProviderEmbeddingResult(result, tokens);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderTarget target, CancellationToken ct)
    {
        using var message = Request(target, HttpMethod.Get, "v1beta/models", null);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Gemini", ct);
        var json = await ProviderHttp.ReadObjectAsync(response, "Gemini", ct);
        // Only the models MatAi can call: generateContent (chat) or embedContent (embeddings); aqa, imagen and veo answer other methods.
        return (json["models"] as JsonArray)?.OfType<JsonObject>()
            .Where(m => m["supportedGenerationMethods"] is not JsonArray methods
                        || methods.OfType<JsonValue>().Any(x => x.TryGetValue<string>(out var method) && method is "generateContent" or "embedContent"))
            .Select(m => (string?)m["name"])
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!.StartsWith("models/", StringComparison.Ordinal) ? n[7..] : n)
            .ToList() ?? [];
    }

    private static HttpRequestMessage Request(ProviderTarget target, HttpMethod method, string path, JsonObject? body)
    {
        // The key goes in a header, never in the address (an address may end up in a log).
        var message = new HttpRequestMessage(method, ProviderHttp.Join(target.BaseUrl, path));
        if (!string.IsNullOrEmpty(target.ApiKey))
        {
            message.Headers.Add("x-goog-api-key", target.ApiKey);
        }

        if (body is not null)
        {
            message.Content = ProviderHttp.Body(body);
        }

        return message;
    }

    /// <summary>OpenAI's request as a request of <c>generateContent</c>.</summary>
    internal static JsonObject ToGemini(JsonObject request)
    {
        var system = new List<string>();
        var contents = new JsonArray();
        // The name of a tool call by its id: a functionResponse names the function, an OpenAI tool message only the id.
        var callNames = new Dictionary<string, string>();

        void Add(string role, JsonArray parts)
        {
            if (parts.Count == 0)
            {
                return;
            }

            if (contents.Count > 0 && contents[^1] is JsonObject last && (string?)last["role"] == role && last["parts"] is JsonArray existing)
            {
                foreach (var part in parts.ToList())
                {
                    parts.Remove(part);
                    existing.Add(part);
                }

                return;
            }

            contents.Add(new JsonObject { ["role"] = role, ["parts"] = parts });
        }

        foreach (var item in (request["messages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            switch ((string?)item["role"] ?? "user")
            {
                case "system" or "developer":
                    var text = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        system.Add(text);
                    }

                    break;

                case "assistant":
                    var parts = new JsonArray();
                    var answer = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrEmpty(answer))
                    {
                        parts.Add(new JsonObject { ["text"] = answer });
                    }

                    foreach (var call in (item["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        var name = (string?)call["function"]?["name"] ?? "tool";
                        if ((string?)call["id"] is { } id)
                        {
                            callNames[id] = name;
                        }

                        parts.Add(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = name, ["args"] = Arguments((string?)call["function"]?["arguments"]) } });
                    }

                    Add("model", parts);
                    break;

                case "tool":
                    var result = ProviderHttp.TextOf(item["content"]);
                    var toolName = callNames.GetValueOrDefault((string?)item["tool_call_id"] ?? string.Empty, (string?)item["name"] ?? "tool");
                    Add("user", [new JsonObject
                    {
                        ["functionResponse"] = new JsonObject { ["name"] = toolName, ["response"] = ResultObject(result) },
                    }]);
                    break;

                default:
                    Add("user", UserParts(item["content"]));
                    break;
            }
        }

        var body = new JsonObject { ["contents"] = contents };
        if (system.Count > 0)
        {
            body["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = string.Join("\n\n", system) }) };
        }

        var config = new JsonObject();
        Copy(request, config, "temperature", "temperature");
        Copy(request, config, "top_p", "topP");
        Copy(request, config, "presence_penalty", "presencePenalty");
        Copy(request, config, "frequency_penalty", "frequencyPenalty");
        if (((int?)request["max_completion_tokens"] ?? (int?)request["max_tokens"]) is { } max)
        {
            config["maxOutputTokens"] = max;
        }

        if (ProviderHttp.StopList(request["stop"]) is { } stop)
        {
            config["stopSequences"] = stop;
        }

        if ((string?)request["response_format"]?["type"] is "json_object" or "json_schema")
        {
            config["responseMimeType"] = "application/json";
        }

        if (config.Count > 0)
        {
            body["generationConfig"] = config;
        }

        if (request["tools"] is JsonArray tools && tools.Count > 0)
        {
            var declarations = new JsonArray(tools.OfType<JsonObject>().Where(t => t["function"] is JsonObject).Select(t =>
            {
                var declaration = new JsonObject { ["name"] = t["function"]!["name"]?.DeepClone(), ["description"] = t["function"]!["description"]?.DeepClone() };
                if (t["function"]!["parameters"] is JsonObject parameters)
                {
                    declaration["parameters"] = CleanSchema((JsonObject)parameters.DeepClone());
                }

                return (JsonNode)declaration;
            }).ToArray());
            body["tools"] = new JsonArray(new JsonObject { ["functionDeclarations"] = declarations });

            var mode = request["tool_choice"] switch
            {
                JsonValue v when v.TryGetValue<string>(out var s) => s switch { "none" => "NONE", "required" => "ANY", _ => "AUTO" },
                JsonObject => "ANY",
                _ => null,
            };
            if (mode is not null)
            {
                var callingConfig = new JsonObject { ["mode"] = mode };
                if (request["tool_choice"] is JsonObject choice && choice["function"]?["name"] is { } only)
                {
                    callingConfig["allowedFunctionNames"] = new JsonArray(only.DeepClone());
                }

                body["toolConfig"] = new JsonObject { ["functionCallingConfig"] = callingConfig };
            }
        }

        return body;
    }

    /// <summary>An answer of <c>generateContent</c> as OpenAI's chat completion.</summary>
    internal static ProviderChatResult FromGemini(JsonObject json, string model)
    {
        var (text, calls, finish) = Read(json, 0);
        var message = new JsonObject { ["role"] = "assistant", ["content"] = calls.Count > 0 && text.Length == 0 ? null : text };
        if (calls.Count > 0)
        {
            message["tool_calls"] = calls;
        }

        var usage = UsageOf(json) ?? new ProviderUsage(0, 0);
        var response = new JsonObject
        {
            ["id"] = ProviderHttp.NewId("chatcmpl-"),
            ["object"] = "chat.completion",
            ["created"] = ProviderHttp.Now(),
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finish ?? "stop" }),
            ["usage"] = new JsonObject
            {
                ["prompt_tokens"] = usage.InputTokens,
                ["completion_tokens"] = usage.OutputTokens,
                ["total_tokens"] = usage.InputTokens + usage.OutputTokens,
            },
        };
        return new ProviderChatResult(response, usage);
    }

    /// <summary>The text, the tool calls (numbered from <paramref name="firstTool"/>) and the finish reason of the first candidate.</summary>
    private static (string Text, JsonArray Calls, string? Finish) Read(JsonObject json, int firstTool)
    {
        var candidate = (json["candidates"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var text = new StringBuilder();
        var calls = new JsonArray();
        foreach (var part in (candidate?["content"]?["parts"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (part["thought"] is JsonValue thought && thought.TryGetValue<bool>(out var isThought) && isThought)
            {
                continue;
            }

            if ((string?)part["text"] is { } piece)
            {
                text.Append(piece);
            }
            else if (part["functionCall"] is JsonObject call)
            {
                calls.Add(new JsonObject
                {
                    ["index"] = firstTool + calls.Count,
                    ["id"] = ProviderHttp.NewId("call_"),
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = (string?)call["name"], ["arguments"] = call["args"]?.ToJsonString() ?? "{}" },
                });
            }
        }

        var finish = (string?)candidate?["finishReason"] switch
        {
            null => null,
            "MAX_TOKENS" => "length",
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => "content_filter",
            _ => calls.Count > 0 ? "tool_calls" : "stop",
        };
        return (text.ToString(), calls, finish);
    }

    private static ProviderUsage? UsageOf(JsonObject json)
        => json["usageMetadata"] is JsonObject usage
            ? new ProviderUsage((int?)usage["promptTokenCount"] ?? 0, ((int?)usage["candidatesTokenCount"] ?? 0) + ((int?)usage["thoughtsTokenCount"] ?? 0))
            : null;

    private static JsonArray UserParts(JsonNode? content)
    {
        if (content is JsonArray parts)
        {
            var result = new JsonArray();
            foreach (var part in parts.OfType<JsonObject>())
            {
                switch ((string?)part["type"])
                {
                    case "text" when !string.IsNullOrWhiteSpace((string?)part["text"]):
                        result.Add(new JsonObject { ["text"] = (string?)part["text"] });
                        break;
                    case "image_url":
                        var url = ContentParts.ImageUrl(part);
                        var data = ProviderHttp.DataUrl(url) ?? throw new ProviderException("Gemini takes images as data URLs only.", 400);
                        result.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = data.MediaType, ["data"] = data.Data } });
                        break;
                    case "file":
                        result.Add(new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = PdfPart.MediaType, ["data"] = ContentParts.Pdf(part).Data } });
                        break;
                }
            }

            return result;
        }

        var text = ProviderHttp.TextOf(content);
        return string.IsNullOrEmpty(text) ? [] : [new JsonObject { ["text"] = text }];
    }

    /// <summary>Gemini's schema is a subset of JSON Schema: the keys it does not know are removed.</summary>
    private static JsonObject CleanSchema(JsonObject schema)
    {
        foreach (var key in new[] { "$schema", "additionalProperties", "$defs", "definitions", "$id", "examples", "default" })
        {
            schema.Remove(key);
        }

        foreach (var (_, value) in schema.ToList())
        {
            switch (value)
            {
                case JsonObject child:
                    CleanSchema(child);
                    break;
                case JsonArray array:
                    foreach (var item in array.OfType<JsonObject>())
                    {
                        CleanSchema(item);
                    }

                    break;
            }
        }

        return schema;
    }

    private static JsonNode Arguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(arguments) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static JsonObject ResultObject(string result)
    {
        try
        {
            if (JsonNode.Parse(result) is JsonObject parsed)
            {
                return parsed;
            }
        }
        catch (JsonException)
        {
            // Not JSON: the text itself.
        }

        return new JsonObject { ["content"] = result };
    }

    private static void Copy(JsonObject from, JsonObject to, string source, string target)
    {
        if (from[source] is { } value)
        {
            to[target] = value.DeepClone();
        }
    }

    /// <summary>The chunks of <c>streamGenerateContent?alt=sse</c> (each a whole answer of its own) as chunks of OpenAI's stream.</summary>
    private sealed class Stream : IProviderStream
    {
        private readonly HttpRequestMessage _request;
        private readonly HttpResponseMessage _response;
        private readonly string _model;
        private readonly string _id = ProviderHttp.NewId("chatcmpl-");
        private readonly long _created = ProviderHttp.Now();

        public Stream(HttpRequestMessage request, HttpResponseMessage response, string model)
        {
            _request = request;
            _response = response;
            _model = model;
        }

        public ProviderUsage? Usage { get; private set; }

        public async IAsyncEnumerable<JsonObject> ChunksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            var first = true;
            var tools = 0;
            await using var stream = await _response.Content.ReadAsStreamAsync(ct);
            await foreach (var data in ProviderHttp.ReadEventsAsync(stream, ct))
            {
                if (ProviderHttp.ParseObject(data) is not { } json)
                {
                    continue;
                }

                if (json["error"] is not null)
                {
                    throw new ProviderException("Gemini stopped with an error: " + ProviderHttp.ErrorMessage(data), 502);
                }

                if (UsageOf(json) is { } usage)
                {
                    Usage = usage;
                }

                var (text, calls, finish) = Read(json, tools);
                tools += calls.Count;
                var delta = new JsonObject();
                if (first)
                {
                    delta["role"] = "assistant";
                    first = false;
                }

                if (text.Length > 0)
                {
                    delta["content"] = text;
                }

                if (calls.Count > 0)
                {
                    delta["tool_calls"] = calls;
                }

                if (delta.Count > 0 || finish is not null)
                {
                    yield return new JsonObject
                    {
                        ["id"] = _id,
                        ["object"] = "chat.completion.chunk",
                        ["created"] = _created,
                        ["model"] = _model,
                        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
                    };
                }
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
