using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MatAi.Tests;

/// <summary>A request the fake provider received.</summary>
public sealed record RecordedRequest(string Tag, string Mode, string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, JsonObject? Body);

/// <summary>
/// A local HTTP server that plays the AI providers, so no test ever talks to a real one: it answers like OpenAI (and every compatible server, Azure, Mistral),
/// Anthropic's Messages API and Gemini, with and without streaming. The first two segments of the path say who it plays:
/// <c>/{tag}/{mode}/...</c>, where the tag keeps the requests of one test apart and the mode is
/// <c>openai</c>, <c>anthropic</c>, <c>gemini</c> (they answer), <c>down</c> (500), <c>limited</c> (429), <c>bad</c> (400) or <c>broken</c> (a stream that stops with an error).
/// <c>agent</c> plays a model that calls the tools it is offered (<see cref="AgentMessage"/>) and <c>api</c> an API an agent's token reaches (it answers what it got).
/// </summary>
public sealed class FakeProvider : IAsyncDisposable
{
    private static readonly Lazy<Task<FakeProvider>> Shared = new(StartAsync);

    private readonly WebApplication _app;

    private FakeProvider(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>The one server of the test run.</summary>
    public static Task<FakeProvider> InstanceAsync() => Shared.Value;

    /// <summary>The base address of a profile: <c>http://127.0.0.1:port/{tag}/{mode}</c> plus the provider's own path.</summary>
    public string Url(string tag, string mode, string suffix = "") => $"{BaseUrl}/{tag}/{mode}{suffix}";

    public IReadOnlyList<RecordedRequest> Of(string tag) => Requests.Where(r => r.Tag == tag).ToList();

    private static async Task<FakeProvider> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeProvider? self = null;
        app.Map("/{tag}/{mode}/{**rest}", async (HttpContext http, string tag, string mode, string? rest) =>
        {
            JsonObject? body = null;
            if (http.Request.ContentLength is > 0 || http.Request.Headers.ContentType.ToString().Contains("json", StringComparison.Ordinal))
            {
                using var reader = new StreamReader(http.Request.Body);
                var text = await reader.ReadToEndAsync();
                body = text.Length == 0 ? null : JsonNode.Parse(text) as JsonObject;
            }

            var headers = http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
            self!.Requests.Enqueue(new RecordedRequest(tag, mode, http.Request.Method, "/" + rest, http.Request.QueryString.Value ?? string.Empty, headers, body));
            await self.AnswerAsync(http, mode, "/" + rest, body);
        });

        await app.StartAsync();
        var address = app.Urls.First(u => u.StartsWith("http://", StringComparison.Ordinal));
        self = new FakeProvider(app, address.TrimEnd('/'));
        return self;
    }

    private async Task AnswerAsync(HttpContext http, string mode, string path, JsonObject? body)
    {
        switch (mode)
        {
            case "down":
                await Json(http, 500, new JsonObject { ["error"] = new JsonObject { ["message"] = "The fake provider is down." } });
                return;
            case "limited":
                await Json(http, 429, new JsonObject { ["error"] = new JsonObject { ["message"] = "Rate limit of the fake provider." } });
                return;
            case "bad":
                await Json(http, 400, new JsonObject { ["error"] = new JsonObject { ["message"] = "The fake provider does not like this request." } });
                return;
            case "anthropic":
                await AnthropicAsync(http, path, body);
                return;
            case "gemini":
                await GeminiAsync(http, path, body);
                return;
            case "api":
                await Json(http, 200, new JsonObject { ["ok"] = true, ["method"] = http.Request.Method, ["path"] = path });
                return;
            case "agent":
                await Json(http, 200, new JsonObject
                {
                    ["id"] = "chatcmpl-agent", ["object"] = "chat.completion", ["created"] = 1, ["model"] = (string?)body?["model"],
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = AgentMessage(body), ["finish_reason"] = "stop" }),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = 20, ["completion_tokens"] = 5, ["total_tokens"] = 25 },
                });
                return;
            default:
                await OpenAiAsync(http, mode, path, body);
                return;
        }
    }

    /// <summary>The text of the last user message (string content, or the text parts).</summary>
    private static string LastUser(JsonObject? body)
    {
        var last = (body?["messages"] as JsonArray)?.OfType<JsonObject>().LastOrDefault(m => (string?)m["role"] == "user");
        return last?["content"] switch
        {
            JsonValue v => v.GetValue<string>(),
            JsonArray parts => string.Join(" ", parts.OfType<JsonObject>().Where(p => (string?)p["type"] == "text").Select(p => (string?)p["text"])),
            _ => string.Empty,
        };
    }

    // ------------------------------------------------------------------ an agent

    /// <summary>
    /// What the fake agent model says: after a tool result <c>done: </c> and the result's first line; for the person's last message a tool call when it asks for
    /// one, else <c>echo: </c>. <c>run: cmd</c> calls <c>ssh_exec</c> on the first server it is offered (<c>run@web-9: cmd</c> names one), <c>read: path</c>
    /// <c>ssh_read_file</c>, <c>http: METHOD /path</c> <c>http_request</c>, <c>mcp: tool</c> the offered function that ends with <c>__tool</c>, <c>tool: name {json}</c>
    /// any offered function with those arguments, <c>loop</c> calls
    /// <c>ssh_exec</c> again after every result. Two calls at once: <c>run: a && run: b</c> is not one, <c>both: a | b</c> is.
    /// </summary>
    private static JsonObject AgentMessage(JsonObject? body)
    {
        var messages = (body?["messages"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var tools = (body?["tools"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var last = messages.LastOrDefault();
        var question = LastUser(body).Trim();
        if ((string?)last?["role"] == "tool")
        {
            if (question == "loop")
            {
                return Calls(Call(tools, "ssh_exec", null, new JsonObject { ["command"] = "uptime" }));
            }

            var result = ((string?)last["content"] ?? string.Empty).Split('\n')[0];
            return new JsonObject { ["role"] = "assistant", ["content"] = "done: " + result };
        }

        JsonObject? Ask(string text)
        {
            if (text == "loop")
            {
                return Call(tools, "ssh_exec", null, new JsonObject { ["command"] = "uptime" });
            }

            var colon = text.IndexOf(':');
            if (colon < 0)
            {
                return null;
            }

            var verb = text[..colon];
            var rest = text[(colon + 1)..].Trim();
            string? server = null;
            var at = verb.IndexOf('@');
            if (at >= 0)
            {
                server = verb[(at + 1)..];
                verb = verb[..at];
            }

            return verb switch
            {
                "run" => Call(tools, "ssh_exec", server, new JsonObject { ["command"] = rest }),
                "read" => Call(tools, "ssh_read_file", server, new JsonObject { ["path"] = rest }),
                "http" => Call(tools, "http_request", server, new JsonObject { ["method"] = rest.Split(' ', 2)[0], ["path"] = rest.Split(' ', 2).ElementAtOrDefault(1) ?? "/" }),
                "tool" => AnyTool(tools, rest),
                "mcp" => tools.Select(t => (string?)t["function"]?["name"]).FirstOrDefault(n => n?.EndsWith("__" + rest, StringComparison.Ordinal) == true) is { } fn
                    ? new JsonObject { ["id"] = "call_" + fn, ["type"] = "function", ["function"] = new JsonObject { ["name"] = fn, ["arguments"] = "{\"name\":\"web\"}" } }
                    : null,
                _ => null,
            };
        }

        if (question.StartsWith("both:", StringComparison.Ordinal))
        {
            var parts = question[5..].Split('|', StringSplitOptions.TrimEntries);
            var calls = parts.Select((p, i) => Call(tools, "ssh_exec", null, new JsonObject { ["command"] = p }, "call_" + i)).OfType<JsonObject>().ToArray();
            return Calls(calls);
        }

        return Ask(question) is { } one ? Calls(one) : new JsonObject { ["role"] = "assistant", ["content"] = "echo: " + question };
    }

    /// <summary><c>tool: name {json}</c>: a call of any offered function with these arguments (a connector's tool picks its only connection by itself).</summary>
    private static JsonObject? AnyTool(List<JsonObject> tools, string rest)
    {
        var space = rest.IndexOf(' ');
        var name = space < 0 ? rest : rest[..space];
        var json = space < 0 ? "{}" : rest[(space + 1)..].Trim();
        return tools.Any(t => (string?)t["function"]?["name"] == name)
            ? new JsonObject { ["id"] = "call_" + Guid.NewGuid().ToString("N")[..8], ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = json } }
            : null;
    }

    private static JsonObject Calls(params JsonObject?[] calls) => new()
    {
        ["role"] = "assistant",
        ["content"] = null,
        ["tool_calls"] = new JsonArray(calls.OfType<JsonObject>().Select(c => (JsonNode)c).ToArray()),
    };

    /// <summary>A call of <paramref name="function"/>, its first argument the server (or API) named, or the first the tool offers.</summary>
    private static JsonObject? Call(List<JsonObject> tools, string function, string? server, JsonObject args, string? id = null)
    {
        var tool = tools.FirstOrDefault(t => (string?)t["function"]?["name"] == function);
        if (tool is null)
        {
            return null;
        }

        var key = function == "http_request" ? "api" : "server";
        var first = (string?)(tool["function"]?["parameters"]?["properties"]?[key]?["enum"] as JsonArray)?.FirstOrDefault();
        var arguments = new JsonObject { [key] = server ?? first };
        foreach (var (name, value) in args)
        {
            arguments[name] = value?.DeepClone();
        }

        return new JsonObject { ["id"] = id ?? "call_" + Guid.NewGuid().ToString("N")[..8], ["type"] = "function", ["function"] = new JsonObject { ["name"] = function, ["arguments"] = arguments.ToJsonString() } };
    }

    // ------------------------------------------------------------------ OpenAI

    private static async Task OpenAiAsync(HttpContext http, string mode, string path, JsonObject? body)
    {
        if (path.EndsWith("/models", StringComparison.Ordinal) || path == "/openai/models")
        {
            await Json(http, 200, new JsonObject { ["object"] = "list", ["data"] = new JsonArray(new JsonObject { ["id"] = "gpt-test" }, new JsonObject { ["id"] = "gpt-test-mini" }) });
            return;
        }

        if (path.EndsWith("/embeddings", StringComparison.Ordinal))
        {
            var count = body?["input"] is JsonArray inputs ? inputs.Count : 1;
            var data = new JsonArray(Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = new JsonArray(0.1, 0.2, 0.3) }).ToArray());
            await Json(http, 200, new JsonObject { ["object"] = "list", ["data"] = data, ["model"] = (string?)body?["model"], ["usage"] = new JsonObject { ["prompt_tokens"] = 5, ["total_tokens"] = 5 } });
            return;
        }

        var model = (string?)body?["model"] ?? "deployment";
        var reply = "echo: " + LastUser(body);
        var wantsTool = body?["tools"] is JsonArray { Count: > 0 } && (body["messages"] as JsonArray)?.OfType<JsonObject>().LastOrDefault()?["role"]?.GetValue<string>() == "user";
        if (body?["stream"] is JsonValue s && s.GetValue<bool>())
        {
            http.Response.ContentType = "text/event-stream";
            async Task Send(JsonNode chunk)
            {
                await http.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n");
                await http.Response.Body.FlushAsync();
            }

            JsonObject Chunk(JsonObject delta, string? finish) => new()
            {
                ["id"] = "chatcmpl-fake",
                ["object"] = "chat.completion.chunk",
                ["created"] = 1,
                ["model"] = model,
                ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
            };

            await Send(Chunk(new JsonObject { ["role"] = "assistant", ["content"] = string.Empty }, null));
            await Send(Chunk(new JsonObject { ["content"] = reply[..(reply.Length / 2)] }, null));
            if (mode == "broken")
            {
                await Send(new JsonObject { ["error"] = new JsonObject { ["message"] = "The stream broke." } });
                return;
            }

            await Send(Chunk(new JsonObject { ["content"] = reply[(reply.Length / 2)..] }, null));
            await Send(Chunk(new JsonObject(), "stop"));
            if (body["stream_options"]?["include_usage"]?.GetValue<bool>() == true)
            {
                await Send(new JsonObject
                {
                    ["id"] = "chatcmpl-fake", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = model, ["choices"] = new JsonArray(),
                    ["usage"] = new JsonObject { ["prompt_tokens"] = 11, ["completion_tokens"] = 7, ["total_tokens"] = 18 },
                });
            }

            await http.Response.WriteAsync("data: [DONE]\n\n");
            return;
        }

        var message = wantsTool
            ? new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call_1", ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = "get_weather", ["arguments"] = "{\"city\":\"Berlin\"}" },
                }),
            }
            : new JsonObject { ["role"] = "assistant", ["content"] = reply };
        await Json(http, 200, new JsonObject
        {
            ["id"] = "chatcmpl-fake",
            ["object"] = "chat.completion",
            ["created"] = 1,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = wantsTool ? "tool_calls" : "stop" }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 11, ["completion_tokens"] = 7, ["total_tokens"] = 18 },
        });
    }

    // ------------------------------------------------------------------ Anthropic

    private static async Task AnthropicAsync(HttpContext http, string path, JsonObject? body)
    {
        if (path == "/v1/models")
        {
            await Json(http, 200, new JsonObject { ["data"] = new JsonArray(new JsonObject { ["id"] = "claude-test" }) });
            return;
        }

        if (string.IsNullOrEmpty(http.Request.Headers["x-api-key"]) || http.Request.Headers["anthropic-version"] != "2023-06-01")
        {
            await Json(http, 401, new JsonObject { ["error"] = new JsonObject { ["message"] = "missing x-api-key or anthropic-version" } });
            return;
        }

        var reply = "claude: " + LastUser(body);
        if (body?["stream"] is JsonValue s && s.GetValue<bool>())
        {
            http.Response.ContentType = "text/event-stream";
            async Task Send(string type, JsonObject data)
            {
                data["type"] = type;
                await http.Response.WriteAsync($"event: {type}\ndata: {data.ToJsonString()}\n\n");
                await http.Response.Body.FlushAsync();
            }

            await Send("message_start", new JsonObject { ["message"] = new JsonObject { ["id"] = "msg_1", ["usage"] = new JsonObject { ["input_tokens"] = 13, ["output_tokens"] = 1 } } });
            await Send("content_block_start", new JsonObject { ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = string.Empty } });
            await Send("content_block_delta", new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = reply[..(reply.Length / 2)] } });
            await Send("content_block_delta", new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = reply[(reply.Length / 2)..] } });
            await Send("content_block_stop", new JsonObject { ["index"] = 0 });
            await Send("message_delta", new JsonObject { ["delta"] = new JsonObject { ["stop_reason"] = "end_turn" }, ["usage"] = new JsonObject { ["output_tokens"] = 5 } });
            await Send("message_stop", new JsonObject());
            return;
        }

        var content = body?["tools"] is JsonArray { Count: > 0 }
            ? new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = "toolu_1", ["name"] = "get_weather", ["input"] = new JsonObject { ["city"] = "Berlin" } })
            : new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reply });
        await Json(http, 200, new JsonObject
        {
            ["id"] = "msg_1",
            ["type"] = "message",
            ["role"] = "assistant",
            ["content"] = content,
            ["stop_reason"] = body?["tools"] is JsonArray { Count: > 0 } ? "tool_use" : "end_turn",
            ["usage"] = new JsonObject { ["input_tokens"] = 13, ["output_tokens"] = 5 },
        });
    }

    // ------------------------------------------------------------------ Gemini

    private static async Task GeminiAsync(HttpContext http, string path, JsonObject? body)
    {
        if (path == "/v1beta/models")
        {
            // aqa answers generateAnswer only: MatAi cannot call it, so the list leaves it out.
            await Json(http, 200, new JsonObject
            {
                ["models"] = new JsonArray(
                    new JsonObject { ["name"] = "models/gemini-test", ["supportedGenerationMethods"] = new JsonArray("generateContent", "countTokens") },
                    new JsonObject { ["name"] = "models/aqa", ["supportedGenerationMethods"] = new JsonArray("generateAnswer") }),
            });
            return;
        }

        if (string.IsNullOrEmpty(http.Request.Headers["x-goog-api-key"]) || http.Request.Query.ContainsKey("key"))
        {
            await Json(http, 403, new JsonObject { ["error"] = new JsonObject { ["message"] = "the key belongs in x-goog-api-key" } });
            return;
        }

        if (path.EndsWith(":batchEmbedContents", StringComparison.Ordinal))
        {
            var count = (body?["requests"] as JsonArray)?.Count ?? 0;
            await Json(http, 200, new JsonObject { ["embeddings"] = new JsonArray(Enumerable.Range(0, count).Select(_ => (JsonNode)new JsonObject { ["values"] = new JsonArray(0.5, 0.25) }).ToArray()) });
            return;
        }

        var last = (body?["contents"] as JsonArray)?.OfType<JsonObject>().LastOrDefault(c => (string?)c["role"] == "user");
        var question = string.Join(" ", (last?["parts"] as JsonArray ?? []).OfType<JsonObject>().Select(p => (string?)p["text"]).Where(t => t is not null));
        var reply = "gemini: " + question;
        JsonObject Answer(string text, string? finish) => new()
        {
            ["candidates"] = new JsonArray(new JsonObject
            {
                ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["text"] = text }) },
                ["finishReason"] = finish,
            }),
            ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 9, ["candidatesTokenCount"] = 4 },
        };

        if (path.EndsWith(":streamGenerateContent", StringComparison.Ordinal))
        {
            http.Response.ContentType = "text/event-stream";
            await http.Response.WriteAsync("data: " + Answer(reply[..(reply.Length / 2)], null).ToJsonString() + "\r\n\r\n");
            await http.Response.WriteAsync("data: " + Answer(reply[(reply.Length / 2)..], "STOP").ToJsonString() + "\r\n\r\n");
            return;
        }

        if (body?["tools"] is JsonArray { Count: > 0 })
        {
            await Json(http, 200, new JsonObject
            {
                ["candidates"] = new JsonArray(new JsonObject
                {
                    ["content"] = new JsonObject { ["role"] = "model", ["parts"] = new JsonArray(new JsonObject { ["functionCall"] = new JsonObject { ["name"] = "get_weather", ["args"] = new JsonObject { ["city"] = "Berlin" } } }) },
                    ["finishReason"] = "STOP",
                }),
                ["usageMetadata"] = new JsonObject { ["promptTokenCount"] = 9, ["candidatesTokenCount"] = 4 },
            });
            return;
        }

        await Json(http, 200, Answer(reply, "STOP"));
    }

    private static async Task Json(HttpContext http, int status, JsonNode body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(body.ToJsonString(), Encoding.UTF8);
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
