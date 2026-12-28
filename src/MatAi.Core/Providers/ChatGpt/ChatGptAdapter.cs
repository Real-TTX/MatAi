using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatAi.Core.Providers.ChatGpt;

/// <summary>
/// A ChatGPT account as a provider: OpenAI's chat completions translated to the Responses API of the Codex backend and back. The system messages become
/// <c>instructions</c>, the rest the <c>input</c> items (text, pictures, PDFs, the tool calls and their results), the tools become function tools; the answer always
/// comes as an event stream (the backend insists on <c>stream: true</c> and <c>store: false</c>) and goes back as OpenAI's stream or, collected, as one chat
/// completion. The backend takes no sampling and no length parameters, so they are not passed on; it has no embeddings.
/// </summary>
public sealed class ChatGptAdapter : IProviderAdapter
{
    public const string Name = "ChatGPT";

    /// <summary>Said to the model in JSON mode when no message of the person says "json".</summary>
    internal const string JsonHint = "Answer with one JSON object.";

    private readonly IChatGptAccountSource _accounts;

    public ChatGptAdapter(IChatGptAccountSource accounts)
    {
        _accounts = accounts;
    }

    public async Task<ProviderChatResult> ChatAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        await using var stream = await StreamAsync(target, request, ct);
        return await CollectAsync(stream, target.Model, ct);
    }

    public async Task<IProviderStream> StreamAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
    {
        var account = _accounts.For(target.ProfileId, target.ProfileName);
        var body = ToResponses(target.Model, request);
        for (var attempt = 0; ; attempt++)
        {
            // A token the backend refuses although it looked valid (revoked, renewed by another client) gets exactly one forced renewal.
            var access = await account.GetAccessTokenAsync(force: attempt > 0, ct);
            if (access.Token is null)
            {
                throw new ProviderException(access.Error ?? "The ChatGPT account is not connected.", 401);
            }

            var message = new HttpRequestMessage(HttpMethod.Post, account.ResponsesUrl) { Content = ProviderHttp.Body(body) };
            ChatGptAccount.ApplyBackendHeaders(message, access.Token, access.AccountId);
            message.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
            HttpResponseMessage response;
            try
            {
                response = await account.Client().SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex)
            {
                message.Dispose();
                throw new ProviderException($"{Name} cannot be reached: {ex.Message}", null, ex);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                message.Dispose();
                throw new ProviderException($"{Name} did not answer in time.", 504, ex);
            }
            catch
            {
                message.Dispose();
                throw;
            }

            if (response.IsSuccessStatusCode)
            {
                return new Stream(message, response, target.Model);
            }

            var status = (int)response.StatusCode;
            var text = await SafeReadAsync(response, ct);
            response.Dispose();
            message.Dispose();
            if (status == 401 && attempt == 0)
            {
                continue;
            }

            throw Refusal(status, text, target.ProfileName);
        }
    }

    public Task<ProviderEmbeddingResult> EmbedAsync(ProviderTarget target, JsonObject request, CancellationToken ct)
        => throw new ProviderException("A ChatGPT account has no embeddings: route the embedding model to a profile with an API key.", 400);

    public async Task<IReadOnlyList<string>> ListModelsAsync(ProviderTarget target, CancellationToken ct)
    {
        var account = _accounts.For(target.ProfileId, target.ProfileName);
        var access = await account.GetAccessTokenAsync(false, ct);
        if (access.Token is null)
        {
            // Not connected, or the sign-in is dead: the account's fault.
            throw new ProviderException(access.Error ?? "The ChatGPT account is not connected.", 401);
        }

        var (models, error) = await account.ListModelsAsync(ct);
        if (error is not null)
        {
            // Signed in, but the list (which OpenAI does not document) failed. The status says which: not reached (null, as for every provider), the sign-in
            // refused (401), or the backend's own answer (a 404 of a changed list says nothing about the calls; 429 and 5xx: the backend is busy or failing).
            var status = account.ModelsStatus;
            throw new ProviderException(error, status switch { 0 => null, 401 or 403 => 401, _ => status });
        }

        return models.Select(m => m.Slug).ToList();
    }

    /// <summary>A refusal of the backend as a sentence for people: the sign-in, the usage limit of the plan, a request the backend does not take.</summary>
    internal static ProviderException Refusal(int status, string body, string profile)
    {
        var detail = ChatGptAccount.ErrorText(body);
        return status switch
        {
            401 or 403 => new ProviderException($"{Name} refused the account (HTTP {status}): {detail}. Connect it again under Profiles → {profile}.", status),
            429 => new ProviderException(LimitMessage(body), 429),
            400 or 404 or 413 or 422 => new ProviderException($"{Name} refused the request (HTTP {status}): {detail}", status is 404 ? 400 : status),
            _ => new ProviderException($"{Name} answered {status}: {detail}", status),
        };
    }

    /// <summary>The usage limit of a ChatGPT plan: when it resets, if the backend says (<c>resets_in_seconds</c> or <c>resets_at</c>).</summary>
    internal static string LimitMessage(string body)
    {
        long? seconds = null;
        string? plan = null;
        try
        {
            var error = JsonNode.Parse(body)?["error"] as JsonObject;
            if (error?["resets_in_seconds"] is JsonValue r && r.TryGetValue<long>(out var s))
            {
                seconds = s;
            }
            else if (error?["resets_at"] is JsonValue at && at.TryGetValue<long>(out var unix))
            {
                seconds = unix - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }

            plan = (string?)(error?["plan_type"] as JsonValue);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
        }

        var when = seconds is > 0 ? " It resets in " + Duration(TimeSpan.FromSeconds(seconds.Value)) + "." : string.Empty;
        var which = string.IsNullOrEmpty(plan) ? "the ChatGPT account" : $"the ChatGPT account ({plan})";
        return $"The usage limit of {which} is reached.{when} MatAi tries the next route of the model, if it has one.";
    }

    private static string Duration(TimeSpan t)
        => t.TotalHours >= 24 ? $"{(int)t.TotalDays} d {t.Hours} h" : t.TotalMinutes >= 60 ? $"{(int)t.TotalHours} h {t.Minutes} min" : $"{Math.Max(1, (int)Math.Ceiling(t.TotalMinutes))} min";

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await ChatGptAccount.ReadCappedAsync(response, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return string.Empty;
        }
    }

    // ---- the request --------------------------------------------------------------------------------------------------------

    /// <summary>OpenAI's chat completion request as a request of the Responses API.</summary>
    internal static JsonObject ToResponses(string model, JsonObject request)
    {
        var instructions = new List<string>();
        var input = new JsonArray();
        foreach (var item in (request["messages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            switch ((string?)item["role"] ?? "user")
            {
                case "system" or "developer":
                    var text = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        instructions.Add(text);
                    }

                    break;

                case "assistant":
                    var answer = ProviderHttp.TextOf(item["content"]);
                    if (!string.IsNullOrEmpty(answer))
                    {
                        input.Add(new JsonObject
                        {
                            ["type"] = "message",
                            ["role"] = "assistant",
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "output_text", ["text"] = answer }),
                        });
                    }

                    foreach (var call in (item["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
                    {
                        input.Add(new JsonObject
                        {
                            ["type"] = "function_call",
                            ["call_id"] = (string?)call["id"] ?? ProviderHttp.NewId("call_"),
                            ["name"] = (string?)call["function"]?["name"] ?? "tool",
                            ["arguments"] = (string?)call["function"]?["arguments"] is { Length: > 0 } args ? args : "{}",
                        });
                    }

                    break;

                case "tool":
                    input.Add(new JsonObject
                    {
                        ["type"] = "function_call_output",
                        ["call_id"] = (string?)item["tool_call_id"] ?? string.Empty,
                        ["output"] = ProviderHttp.TextOf(item["content"]),
                    });
                    break;

                default:
                    var parts = UserParts(item["content"]);
                    if (parts.Count > 0)
                    {
                        input.Add(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = parts });
                    }

                    break;
            }
        }

        if (input.Count == 0 && instructions.Count > 0)
        {
            // Only instructions: they are the task.
            input.Add(new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = string.Join("\n\n", instructions) }),
            });
            instructions.Clear();
        }

        var body = new JsonObject
        {
            ["model"] = model,
            ["instructions"] = instructions.Count > 0 ? string.Join("\n\n", instructions) : "You are a helpful assistant.",
            ["input"] = input,
            ["store"] = false,
            ["stream"] = true,
        };

        if (request["tools"] is JsonArray tools && tools.Count > 0)
        {
            body["tools"] = new JsonArray(tools.OfType<JsonObject>().Where(t => t["function"] is JsonObject).Select(t => (JsonNode)new JsonObject
            {
                ["type"] = "function",
                ["name"] = t["function"]!["name"]?.DeepClone(),
                ["description"] = t["function"]!["description"]?.DeepClone(),
                ["parameters"] = t["function"]!["parameters"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                ["strict"] = false,
            }).ToArray());
            body["tool_choice"] = ToolChoice(request["tool_choice"]);
            body["parallel_tool_calls"] = request["parallel_tool_calls"] is JsonValue parallel && parallel.TryGetValue<bool>(out var p) && p;
        }

        if (TextFormat(request["response_format"]) is { } format)
        {
            body["text"] = new JsonObject { ["format"] = format };
            if ((string?)format["type"] == "json_object" && !AsksForJson(input))
            {
                // The backend takes JSON mode only when a message of the input says "json"; the system messages, where apps say it, are instructions here.
                input.Insert(0, new JsonObject
                {
                    ["type"] = "message",
                    ["role"] = "developer",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = JsonHint }),
                });
            }
        }

        if ((string?)(request["reasoning_effort"] as JsonValue) is { Length: > 0 } effort)
        {
            body["reasoning"] = new JsonObject { ["effort"] = effort };
        }

        return body;
    }

    /// <summary>Whether a person's message in the input already says "json" (what the backend looks for in JSON mode).</summary>
    private static bool AsksForJson(JsonArray input)
        => input.OfType<JsonObject>()
            .Where(i => (string?)i["type"] == "message" && (string?)i["role"] == "user")
            .SelectMany(i => (i["content"] as JsonArray ?? []).OfType<JsonObject>())
            .Any(p => ((string?)p["text"])?.Contains("json", StringComparison.OrdinalIgnoreCase) == true);

    private static JsonArray UserParts(JsonNode? content)
    {
        var parts = new JsonArray();
        if (content is JsonArray list)
        {
            foreach (var part in list.OfType<JsonObject>())
            {
                switch ((string?)part["type"])
                {
                    case "text":
                        parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = (string?)part["text"] ?? string.Empty });
                        break;
                    case "image_url":
                        var url = ContentParts.ImageUrl(part);
                        if (!string.IsNullOrEmpty(url))
                        {
                            parts.Add(new JsonObject { ["type"] = "input_image", ["image_url"] = url });
                        }

                        break;
                    case "file":
                        var pdf = ContentParts.Pdf(part);
                        parts.Add(new JsonObject { ["type"] = "input_file", ["filename"] = pdf.Name, ["file_data"] = pdf.DataUrl });
                        break;
                }
            }

            return parts;
        }

        var text = ProviderHttp.TextOf(content);
        if (!string.IsNullOrEmpty(text))
        {
            parts.Add(new JsonObject { ["type"] = "input_text", ["text"] = text });
        }

        return parts;
    }

    private static JsonNode ToolChoice(JsonNode? choice) => choice switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && s is "none" or "required" => s,
        JsonObject o when o["function"]?["name"] is { } name => new JsonObject { ["type"] = "function", ["name"] = name.DeepClone() },
        _ => "auto",
    };

    private static JsonObject? TextFormat(JsonNode? format)
    {
        switch ((string?)format?["type"])
        {
            case "json_object":
                return new JsonObject { ["type"] = "json_object" };
            case "json_schema" when format is JsonObject f && f["json_schema"] is JsonObject schema:
                var result = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["name"] = schema["name"]?.DeepClone() ?? "answer",
                    ["schema"] = schema["schema"]?.DeepClone() ?? new JsonObject(),
                };
                if (schema["strict"] is { } strict)
                {
                    result["strict"] = strict.DeepClone();
                }

                return result;
            default:
                return null;
        }
    }

    // ---- the answer ---------------------------------------------------------------------------------------------------------

    /// <summary>The chunks of a stream collected into one chat completion: the text, the tool calls with their whole arguments, the reason it ended, the tokens.</summary>
    internal static async Task<ProviderChatResult> CollectAsync(IProviderStream stream, string model, CancellationToken ct)
    {
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, (string? Id, string? Name, StringBuilder Arguments)>();
        string? finish = null;
        await foreach (var chunk in stream.ChunksAsync(ct))
        {
            if (chunk["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice)
            {
                continue;
            }

            if (choice["delta"]?["content"] is JsonValue c && c.TryGetValue<string>(out var piece))
            {
                text.Append(piece);
            }

            foreach (var call in (choice["delta"]?["tool_calls"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var index = (int?)call["index"] ?? 0;
                if (!calls.TryGetValue(index, out var entry))
                {
                    entry = (null, null, new StringBuilder());
                }

                entry.Id = (string?)call["id"] ?? entry.Id;
                entry.Name = (string?)call["function"]?["name"] ?? entry.Name;
                entry.Arguments.Append((string?)call["function"]?["arguments"]);
                calls[index] = entry;
            }

            finish = (string?)(choice["finish_reason"] as JsonValue) ?? finish;
        }

        var message = new JsonObject { ["role"] = "assistant", ["content"] = calls.Count > 0 && text.Length == 0 ? null : text.ToString() };
        if (calls.Count > 0)
        {
            message["tool_calls"] = new JsonArray(calls.Values.Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id ?? ProviderHttp.NewId("call_"),
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name ?? "tool", ["arguments"] = c.Arguments.Length > 0 ? c.Arguments.ToString() : "{}" },
            }).ToArray());
        }

        var usage = stream.Usage ?? new ProviderUsage(0, ProviderHttp.EstimateTokens(text.ToString()));
        var response = new JsonObject
        {
            ["id"] = ProviderHttp.NewId("chatcmpl-"),
            ["object"] = "chat.completion",
            ["created"] = ProviderHttp.Now(),
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = finish ?? (calls.Count > 0 ? "tool_calls" : "stop") }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = usage.InputTokens, ["completion_tokens"] = usage.OutputTokens, ["total_tokens"] = usage.InputTokens + usage.OutputTokens },
        };
        return new ProviderChatResult(response, stream.Usage);
    }

    /// <summary>
    /// The events of the Responses stream as chunks of OpenAI's stream: text deltas, a tool call when its item starts and its arguments in pieces (or whole
    /// when it ends without pieces), the end with its reason and the tokens. An answer counts only once <c>response.completed</c> arrived: a stream that breaks
    /// off or fails before throws, so the gateway does not pass a half answer as a whole one.
    /// </summary>
    internal sealed class Stream : IProviderStream
    {
        private readonly HttpRequestMessage? _request;
        private readonly HttpResponseMessage _response;
        private readonly string _model;
        private readonly string _id = ProviderHttp.NewId("chatcmpl-");
        private readonly long _created = ProviderHttp.Now();

        public Stream(HttpRequestMessage? request, HttpResponseMessage response, string model)
        {
            _request = request;
            _response = response;
            _model = model;
        }

        public ProviderUsage? Usage { get; private set; }

        public async IAsyncEnumerable<JsonObject> ChunksAsync([EnumeratorCancellation] CancellationToken ct)
        {
            // The output index of a function call item -> its index in OpenAI's tool_calls, and whether its arguments came in pieces.
            var tools = new Dictionary<string, (int Index, bool Streamed)>();
            var started = false;
            await using var body = await _response.Content.ReadAsStreamAsync(ct);
            await foreach (var data in ProviderHttp.ReadEventsAsync(body, ct))
            {
                if (data == "[DONE]" || ProviderHttp.ParseObject(data) is not { } ev)
                {
                    continue;
                }

                var (chunks, finished) = Translate(ev, tools);
                if (chunks.Count > 0 && !started)
                {
                    // The first chunk goes out only with the first content: a failure before it still lets the gateway try the next route.
                    started = true;
                    yield return Chunk(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty });
                }

                foreach (var chunk in chunks)
                {
                    yield return chunk;
                }

                if (finished)
                {
                    yield break;
                }
            }

            throw new ProviderException($"{Name} broke off the answer.", 502);
        }

        /// <summary>One event as the chunks it makes, and whether the answer is complete; a failure throws.</summary>
        private (List<JsonObject> Chunks, bool Finished) Translate(JsonObject ev, Dictionary<string, (int Index, bool Streamed)> tools)
        {
            var output = new List<JsonObject>();
            var item = ev["item"] as JsonObject;
            switch ((string?)ev["type"])
            {
                case "response.output_text.delta":
                    if ((string?)(ev["delta"] as JsonValue) is { Length: > 0 } delta)
                    {
                        output.Add(Chunk(new JsonObject { ["content"] = delta }));
                    }

                    break;

                case "response.output_item.added" when item is not null && (string?)item["type"] == "function_call":
                    var index = tools.Count;
                    tools[KeyOf(ev, item)] = (index, false);
                    output.Add(CallStart(index, item));
                    break;

                case "response.function_call_arguments.delta":
                    var key = KeyOf(ev, null);
                    if (tools.TryGetValue(key, out var tool) && (string?)(ev["delta"] as JsonValue) is { Length: > 0 } args)
                    {
                        tools[key] = (tool.Index, true);
                        output.Add(CallArguments(tool.Index, args));
                    }

                    break;

                case "response.output_item.done" when item is not null && (string?)item["type"] == "function_call":
                    var doneKey = KeyOf(ev, item);
                    if (!tools.TryGetValue(doneKey, out var done))
                    {
                        // A call that only arrived whole.
                        done = (tools.Count, false);
                        tools[doneKey] = done;
                        output.Add(CallStart(done.Index, item));
                    }

                    if (!done.Streamed && (string?)(item["arguments"] as JsonValue) is { Length: > 0 } whole)
                    {
                        tools[doneKey] = (done.Index, true);
                        output.Add(CallArguments(done.Index, whole));
                    }

                    break;

                case "response.completed":
                case "response.incomplete":
                    if (ev["response"]?["usage"] is JsonObject usage)
                    {
                        Usage = new ProviderUsage((int?)usage["input_tokens"] ?? 0, (int?)usage["output_tokens"] ?? 0);
                    }

                    var reason = (string?)ev["type"] == "response.incomplete"
                        ? ((string?)ev["response"]?["incomplete_details"]?["reason"] == "content_filter" ? "content_filter" : "length")
                        : tools.Count > 0 ? "tool_calls" : "stop";
                    output.Add(Chunk(new JsonObject(), reason));
                    if (Usage is { } u)
                    {
                        output.Add(new JsonObject
                        {
                            ["id"] = _id,
                            ["object"] = "chat.completion.chunk",
                            ["created"] = _created,
                            ["model"] = _model,
                            ["choices"] = new JsonArray(),
                            ["usage"] = new JsonObject { ["prompt_tokens"] = u.InputTokens, ["completion_tokens"] = u.OutputTokens, ["total_tokens"] = u.InputTokens + u.OutputTokens },
                        });
                    }

                    return (output, true);

                case "response.failed":
                case "error":
                    throw Failure(ev);
            }

            return (output, false);
        }

        private JsonObject CallStart(int index, JsonObject item) => Chunk(new JsonObject
        {
            ["tool_calls"] = new JsonArray(new JsonObject
            {
                ["index"] = index,
                ["id"] = (string?)item["call_id"] ?? (string?)item["id"] ?? ProviderHttp.NewId("call_"),
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = (string?)item["name"] ?? "tool", ["arguments"] = string.Empty },
            }),
        });

        private JsonObject CallArguments(int index, string arguments) => Chunk(new JsonObject
        {
            ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = index, ["function"] = new JsonObject { ["arguments"] = arguments } }),
        });


        private static string KeyOf(JsonObject ev, JsonNode? item)
            => ev["output_index"] is JsonValue o && o.TryGetValue<int>(out var n) ? n.ToString(CultureInfo.InvariantCulture) : (string?)ev["item_id"] ?? (string?)item?["id"] ?? "0";

        private static ProviderException Failure(JsonObject ev)
        {
            var error = ev["response"]?["error"] as JsonObject ?? ev["error"] as JsonObject ?? ev;
            var code = (string?)(error["code"] as JsonValue) ?? (string?)(error["type"] as JsonValue);
            var message = (string?)(error["message"] as JsonValue) ?? code ?? "an error without a message";
            if (code is "usage_limit_reached" or "rate_limit_exceeded" or "insufficient_quota")
            {
                return new ProviderException(LimitMessage(new JsonObject { ["error"] = error.DeepClone() }.ToJsonString()), 429);
            }

            return new ProviderException($"{Name} did not deliver the answer: {ProviderHttp.Cut(message, 300)}" + (code is not null && code != message ? $" ({code})" : string.Empty), 502);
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
            _request?.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
