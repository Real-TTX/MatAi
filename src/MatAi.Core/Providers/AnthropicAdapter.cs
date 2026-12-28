using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatAi.Core.Providers;

/// <summary>
/// Anthropic's Messages API, translated to and from OpenAI's chat completions: the system messages become <c>system</c>, images become image blocks, PDFs document blocks,
/// tools and tool calls become <c>tool_use</c> and <c>tool_result</c> blocks; the answer and its stream come back as OpenAI's. Anthropic has no embeddings.
/// </summary>
public sealed class AnthropicAdapter : IProviderAdapter
{
    /// <summary>Anthropic needs max_tokens; this is the value when neither the client nor the virtual model says.</summary>
    public const int DefaultMaxTokens = 4096;

    private readonly IHttpClientFactory _http;

    public AnthropicAdapter(IHttpClientFactory http)
    {
        _http = http;
    }

    public async Task<ProviderChatResult> ChatAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        using var message = Request(target, HttpMethod.Post, "v1/messages", ToAnthropic(target.Model, request, stream: false));
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Anthropic", ct);
        var json = await ProviderHttp.ReadObjectAsync(response, "Anthropic", ct);
        return FromAnthropic(json, target.Model);
    }

    public async Task<IProviderStream> StreamAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var message = Request(target, HttpMethod.Post, "v1/messages", ToAnthropic(target.Model, request, stream: true));
        try
        {
            var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Anthropic", ct, stream: true);
            return new Stream(message, response, target.Model);
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    public Task<ProviderEmbeddingResult> EmbedAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
        => throw new ProviderException("Anthropic has no embeddings.", 400);

    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderTarget target, CancellationToken ct)
    {
        using var message = Request(target, HttpMethod.Get, "v1/models", null);
        using var response = await ProviderHttp.SendAsync(_http.CreateClient(ProviderHttp.ClientName), message, "Anthropic", ct);
        var json = await ProviderHttp.ReadObjectAsync(response, "Anthropic", ct);
        return (json["data"] as JsonArray)?.OfType<JsonObject>().Select(m => (string?)m["id"]).Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).ToList() ?? [];
    }

    private static HttpRequestMessage Request(ProviderTarget target, HttpMethod method, string path, JsonObject? body)
    {
        var message = new HttpRequestMessage(method, ProviderHttp.Join(target.BaseUrl, path));
        if (!string.IsNullOrEmpty(target.ApiKey))
        {
            message.Headers.Add("x-api-key", target.ApiKey);
        }

        message.Headers.Add("anthropic-version", ProviderDefaults.AnthropicVersion);
        if (body is not null)
        {
            message.Content = ProviderHttp.Body(body);
        }

        return message;
    }

    /// <summary>OpenAI's request as a request of the Messages API.</summary>
    internal static JsonObject ToAnthropic(string model, JsonObject request, bool stream)
    {
        var system = new List<string>();
        var messages = new JsonArray();

        void Add(string role, JsonArray content)
        {
            if (content.Count == 0)
            {
                return;
            }

            // The Messages API wants the roles to take turns: a second message of the same role joins the one before.
            if (messages.Count > 0 && messages[^1] is JsonObject last && (string?)last["role"] == role && last["content"] is JsonArray existing)
            {
                foreach (var block in content.ToList())
                {
                    content.Remove(block);
                    existing.Add(block);
                }

                return;
            }

            messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
        }

        foreach (var item in (request["messages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var role = (string?)item["role"] ?? "user";
            switch (role)
            {
                case "system" or "developer":
                    var text = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        system.Add(text);
                    }

                    break;

                case "assistant":
                    var blocks = new JsonArray();
                    var answer = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrEmpty(answer))
                    {
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = answer });
                    }

                    foreach (var call in (item["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "tool_use",
                            ["id"] = (string?)call["id"] ?? ProviderHttp.NewId("toolu_"),
                            ["name"] = (string?)call["function"]?["name"] ?? "tool",
                            ["input"] = ParseArguments((string?)call["function"]?["arguments"]),
                        });
                    }

                    Add("assistant", blocks);
                    break;

                case "tool":
                    Add("user", [new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = (string?)item["tool_call_id"] ?? string.Empty,
                        ["content"] = ProviderHttp.TextOf(item["content"]),
                    }]);
                    break;

                default:
                    Add("user", UserBlocks(item["content"]));
                    break;
            }
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["max_tokens"] = (int?)request["max_completion_tokens"] ?? (int?)request["max_tokens"] ?? DefaultMaxTokens,
            ["messages"] = messages,
        };

        if (system.Count > 0)
        {
            body["system"] = string.Join("\n\n", system);
        }

        Copy(request, body, "temperature", "temperature");
        Copy(request, body, "top_p", "top_p");
        if (ProviderHttp.StopList(request["stop"]) is { } stop)
        {
            body["stop_sequences"] = stop;
        }

        if (request["tools"] is JsonArray tools && tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.OfType<JsonObject>().Where(t => t["function"] is JsonObject).Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t["function"]!["name"]?.DeepClone(),
                ["description"] = t["function"]!["description"]?.DeepClone(),
                ["input_schema"] = t["function"]!["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
            }).ToArray());

            if (ToolChoice(request["tool_choice"]) is { } choice)
            {
                body["tool_choice"] = choice;
            }
        }

        if (stream)
        {
            body["stream"] = true;
        }

        return body;
    }

    /// <summary>The answer of the Messages API as OpenAI's chat completion.</summary>
    internal static ProviderChatResult FromAnthropic(JsonObject json, string model)
    {
        var text = new StringBuilder();
        var calls = new JsonArray();
        foreach (var block in (json["content"] as JsonArray ?? []).OfType<JsonObject>())
        {
            switch ((string?)block["type"])
            {
                case "text":
                    text.Append((string?)block["text"]);
                    break;
                case "tool_use":
                    calls.Add(new JsonObject
                    {
                        ["id"] = (string?)block["id"],
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = (string?)block["name"],
                            ["arguments"] = block["input"]?.ToJsonString() ?? "{}",
                        },
                    });
                    break;
            }
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = calls.Count > 0 && text.Length == 0 ? null : text.ToString() };
        if (calls.Count > 0)
        {
            message["tool_calls"] = calls;
        }

        var input = (int?)json["usage"]?["input_tokens"] ?? 0;
        var output = (int?)json["usage"]?["output_tokens"] ?? 0;
        var response = new JsonObject
        {
            ["id"] = "chatcmpl-" + ((string?)json["id"] ?? ProviderHttp.NewId(string.Empty)),
            ["object"] = "chat.completion",
            ["created"] = ProviderHttp.Now(),
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = message,
                ["finish_reason"] = FinishReason((string?)json["stop_reason"]),
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = input, ["completion_tokens"] = output, ["total_tokens"] = input + output },
        };
        return new ProviderChatResult(response, new ProviderUsage(input, output));
    }

    internal static string FinishReason(string? stopReason) => stopReason switch
    {
        "max_tokens" => "length",
        "tool_use" => "tool_calls",
        "refusal" => "content_filter",
        _ => "stop",
    };

    private static JsonArray UserBlocks(JsonNode? content)
    {
        if (content is JsonArray parts)
        {
            var blocks = new JsonArray();
            foreach (var part in parts.OfType<JsonObject>())
            {
                switch ((string?)part["type"])
                {
                    // The Messages API refuses a blank text block (a picture sent without a word).
                    case "text" when !string.IsNullOrWhiteSpace((string?)part["text"]):
                        blocks.Add(new JsonObject { ["type"] = "text", ["text"] = (string?)part["text"] });
                        break;
                    case "image_url":
                        var url = ContentParts.ImageUrl(part);
                        blocks.Add(ProviderHttp.DataUrl(url) is { } data
                            ? new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = data.MediaType, ["data"] = data.Data } }
                            : new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "url", ["url"] = url } });
                        break;
                    case "file":
                        var pdf = ContentParts.Pdf(part);
                        blocks.Add(new JsonObject
                        {
                            ["type"] = "document",
                            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = PdfPart.MediaType, ["data"] = pdf.Data },
                            ["title"] = pdf.Name,
                        });
                        break;
                }
            }

            return blocks;
        }

        var text = ProviderHttp.TextOf(content);
        return string.IsNullOrEmpty(text) ? [] : [new JsonObject { ["type"] = "text", ["text"] = text }];
    }

    private static JsonObject? ToolChoice(JsonNode? choice) => choice switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s switch
        {
            "none" => new JsonObject { ["type"] = "none" },
            "required" => new JsonObject { ["type"] = "any" },
            _ => new JsonObject { ["type"] = "auto" },
        },
        JsonObject o when o["function"]?["name"] is { } name => new JsonObject { ["type"] = "tool", ["name"] = name.DeepClone() },
        _ => null,
    };

    private static JsonNode ParseArguments(string? arguments)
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

    private static void Copy(JsonObject from, JsonObject to, string source, string target)
    {
        if (from[source] is { } value)
        {
            to[target] = value.DeepClone();
        }
    }

    /// <summary>The events of the Messages stream as chunks of OpenAI's stream (text, tool calls with their arguments in pieces, the end, the tokens).</summary>
    private sealed class Stream : IProviderStream
    {
        private readonly HttpRequestMessage _request;
        private readonly HttpResponseMessage _response;
        private readonly string _model;
        private readonly string _id = ProviderHttp.NewId("chatcmpl-");
        private readonly long _created = ProviderHttp.Now();
        private int _input;
        private int _output;

        public Stream(HttpRequestMessage request, HttpResponseMessage response, string model)
        {
            _request = request;
            _response = response;
            _model = model;
        }

        public ProviderUsage? Usage { get; private set; }

        public async IAsyncEnumerable<JsonObject> ChunksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            // The index of a block of Anthropic -> the index of its tool call in OpenAI's delta.
            var tools = new Dictionary<int, int>();
            await using var stream = await _response.Content.ReadAsStreamAsync(ct);
            await foreach (var data in ProviderHttp.ReadEventsAsync(stream, ct))
            {
                if (ProviderHttp.ParseObject(data) is not { } ev)
                {
                    continue;
                }

                switch ((string?)ev["type"])
                {
                    case "message_start":
                        _input = (int?)ev["message"]?["usage"]?["input_tokens"] ?? 0;
                        yield return Chunk(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty });
                        break;

                    case "content_block_start":
                        if (ev["content_block"] is not JsonObject started || (string?)started["type"] != "tool_use")
                        {
                            break;
                        }

                        var index = tools.Count;
                        tools[(ev["index"]?.GetValue<int>() ?? 0)] = index;
                        yield return Chunk(new JsonObject
                        {
                            ["tool_calls"] = new JsonArray(new JsonObject
                            {
                                ["index"] = index,
                                ["id"] = (string?)ev["content_block"]!["id"],
                                ["type"] = "function",
                                ["function"] = new JsonObject { ["name"] = (string?)ev["content_block"]!["name"], ["arguments"] = string.Empty },
                            }),
                        });
                        break;

                    case "content_block_delta":
                        var delta = ev["delta"];
                        if ((string?)delta?["type"] == "text_delta")
                        {
                            yield return Chunk(new JsonObject { ["content"] = (string?)delta["text"] ?? string.Empty });
                        }
                        else if ((string?)delta?["type"] == "input_json_delta" && tools.TryGetValue((ev["index"]?.GetValue<int>() ?? 0), out var tool))
                        {
                            yield return Chunk(new JsonObject
                            {
                                ["tool_calls"] = new JsonArray(new JsonObject
                                {
                                    ["index"] = tool,
                                    ["function"] = new JsonObject { ["arguments"] = (string?)delta["partial_json"] ?? string.Empty },
                                }),
                            });
                        }

                        break;

                    case "message_delta":
                        _output = (int?)ev["usage"]?["output_tokens"] ?? _output;
                        Usage = new ProviderUsage(_input, _output);
                        if (ev["delta"]?["stop_reason"] is { } reason)
                        {
                            yield return Chunk(new JsonObject(), FinishReason((string?)reason));
                        }

                        break;

                    case "error":
                        throw new ProviderException("Anthropic stopped with an error: " + ProviderHttp.ErrorMessage(data), 502);

                    case "message_stop":
                        Usage = new ProviderUsage(_input, _output);
                        yield break;
                }
            }
        }

        private JsonObject Chunk(JsonObject delta, string? finish = null) => new()
        {
            ["id"] = _id,
            ["object"] = "chat.completion.chunk",
            ["created"] = _created,
            ["model"] = _model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
        };

        public ValueTask DisposeAsync()
        {
            _response.Dispose();
            _request.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
