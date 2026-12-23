using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MatAi.Tests;

/// <summary>A request the fake saw: the path, the headers (lower case) and the body (JSON or a form as JSON).</summary>
public sealed record ChatGptRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, JsonObject? Body);

/// <summary>
/// OpenAI in a box for the ChatGPT account, as an <see cref="HttpMessageHandler"/> (nothing leaves the machine, never a real account): the device sign-in
/// (<c>/api/accounts/deviceauth/usercode</c>, <c>/token</c>: 403 until <see cref="Approve"/>), the token endpoint (authorization code and refresh; refresh tokens
/// rotate and a second use answers <c>refresh_token_reused</c>), and the Codex backend (<c>/models</c>, <c>/responses</c> as an event stream). The model decides
/// the answer: <c>gpt-tools</c> calls the first tool it is offered (then reports the tool's answer), <c>gpt-limited</c> is the plan's usage limit (429),
/// <c>gpt-failed</c> fails inside the stream, <c>gpt-broken</c> breaks off, everything else answers "chatgpt: question" in pieces.
/// </summary>
public sealed class FakeChatGpt : HttpMessageHandler
{
    public const string Issuer = "https://auth.fake-openai.test";
    public const string Backend = "https://chatgpt.fake-openai.test/backend-api/codex";

    private readonly Func<DateTimeOffset> _now;
    private readonly ConcurrentDictionary<string, (string UserCode, bool Approved)> _devices = new();
    private readonly ConcurrentDictionary<string, bool> _refresh = new();   // refresh token -> still usable
    private readonly ConcurrentDictionary<string, bool> _access = new();    // access token -> valid
    private int _counter;

    public FakeChatGpt(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public ConcurrentQueue<ChatGptRequest> Requests { get; } = new();

    /// <summary>How long an access token lives.</summary>
    public TimeSpan AccessLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The answer of the next calls to the user code endpoint (null: a code).</summary>
    public HttpStatusCode? UserCodeStatus { get; set; }

    /// <summary>The answer of the token endpoint to a refresh (null: new tokens).</summary>
    public HttpStatusCode? RefreshStatus { get; set; }

    public string RefreshError { get; set; } = "invalid_grant";

    /// <summary>The backend refuses every access token once (a revoked token that still looks valid).</summary>
    public bool RejectNextAccess { get; set; }

    /// <summary>The backend's <c>/models</c> answers this instead of the list (OpenAI changed or dropped the call it does not document).</summary>
    public HttpStatusCode? ModelsStatus { get; set; }

    public string Email { get; set; } = "person@example.test";

    public string Plan { get; set; } = "plus";

    public IReadOnlyList<ChatGptRequest> To(string pathEnd) => Requests.Where(r => r.Path.EndsWith(pathEnd, StringComparison.Ordinal)).ToList();

    /// <summary>The person typed <paramref name="userCode"/> at OpenAI and confirmed it.</summary>
    public void Approve(string userCode)
    {
        foreach (var (id, device) in _devices)
        {
            if (device.UserCode == userCode)
            {
                _devices[id] = (device.UserCode, true);
            }
        }
    }

    /// <summary>Every token is revoked (the person signed out everywhere): refreshes and calls are refused.</summary>
    public void RevokeAll()
    {
        foreach (var key in _refresh.Keys)
        {
            _refresh[key] = false;
        }

        foreach (var key in _access.Keys)
        {
            _access[key] = false;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var raw = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        JsonObject? body = null;
        if (raw.Length > 0)
        {
            body = request.Content!.Headers.ContentType?.MediaType == "application/x-www-form-urlencoded"
                ? new JsonObject(raw.Split('&').Select(p => p.Split('=', 2)).Select(p => KeyValuePair.Create(Uri.UnescapeDataString(p[0]), (JsonNode?)Uri.UnescapeDataString(p.Length > 1 ? p[1].Replace('+', ' ') : string.Empty))))
                : JsonNode.Parse(raw) as JsonObject;
        }

        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .GroupBy(h => h.Key.ToLowerInvariant()).ToDictionary(g => g.Key, g => string.Join(",", g.SelectMany(h => h.Value)));
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        Requests.Enqueue(new ChatGptRequest(request.Method.Method, url, headers, body));

        if (!headers.TryGetValue("user-agent", out var agent) || !agent.StartsWith("MatAi/", StringComparison.Ordinal))
        {
            return Text(530, "a default user agent"); // what OpenAI's edge does
        }

        return url switch
        {
            Issuer + "/api/accounts/deviceauth/usercode" => UserCode(body),
            Issuer + "/api/accounts/deviceauth/token" => DeviceToken(body),
            Issuer + "/oauth/token" => Token(body),
            Backend + "/models" => Models(headers),
            Backend + "/responses" => Responses(headers, body),
            _ => Text(404, "not here"),
        };
    }

    private HttpResponseMessage UserCode(JsonObject? body)
    {
        if (UserCodeStatus is { } status)
        {
            return Json((int)status, new JsonObject { ["error"] = "slow down" });
        }

        if ((string?)body?["client_id"] != "app_EMoamEEZ73f0CkXaXp7hrann")
        {
            return Json(400, new JsonObject { ["error"] = "unknown client" });
        }

        var n = Interlocked.Increment(ref _counter);
        var id = "deviceauth_" + n;
        var code = $"ABCD-{n:D4}";
        _devices[id] = (code, false);
        return Json(200, new JsonObject { ["device_auth_id"] = id, ["user_code"] = code, ["interval"] = "1" });
    }

    private HttpResponseMessage DeviceToken(JsonObject? body)
    {
        var id = (string?)body?["device_auth_id"] ?? string.Empty;
        if (!_devices.TryGetValue(id, out var device) || device.UserCode != (string?)body?["user_code"])
        {
            return Json(404, new JsonObject { ["error"] = "unknown device" });
        }

        return device.Approved
            ? Json(200, new JsonObject { ["authorization_code"] = "code-" + id, ["code_verifier"] = "verifier-" + id, ["code_challenge"] = "x" })
            : Json(403, new JsonObject { ["error"] = "authorization_pending" });
    }

    private HttpResponseMessage Token(JsonObject? form)
    {
        switch ((string?)form?["grant_type"])
        {
            case "authorization_code" when ((string?)form!["code"])?.StartsWith("code-", StringComparison.Ordinal) == true
                                          && (string?)form["code_verifier"] == "verifier-" + ((string?)form["code"])![5..]
                                          && (string?)form["redirect_uri"] == Issuer + "/deviceauth/callback":
                return Json(200, Issue());

            case "refresh_token":
                var token = (string?)form!["refresh_token"] ?? string.Empty;
                if (RefreshStatus is { } status)
                {
                    return Json((int)status, new JsonObject { ["error"] = RefreshError, ["error_description"] = "refused by the fake" });
                }

                if (!_refresh.TryGetValue(token, out var usable))
                {
                    return Json(400, new JsonObject { ["error"] = "invalid_grant" });
                }

                if (!usable)
                {
                    return Json(400, new JsonObject { ["error"] = new JsonObject { ["code"] = "refresh_token_reused", ["message"] = "already used" } });
                }

                _refresh[token] = false; // rotates: used once
                return Json(200, Issue());

            default:
                return Json(400, new JsonObject { ["error"] = "invalid_request" });
        }
    }

    private JsonObject Issue()
    {
        var n = Interlocked.Increment(ref _counter);
        var exp = _now().Add(AccessLifetime).ToUnixTimeSeconds();
        var auth = new JsonObject { ["chatgpt_account_id"] = "acct-123", ["chatgpt_plan_type"] = Plan };
        var access = Jwt(new JsonObject { ["exp"] = exp, ["https://api.openai.com/auth"] = auth.DeepClone(), ["n"] = n });
        var id = Jwt(new JsonObject { ["email"] = Email, ["https://api.openai.com/auth"] = auth.DeepClone() });
        var refresh = "rt-secret-" + n;
        _access[access] = true;
        _refresh[refresh] = true;
        return new JsonObject { ["access_token"] = access, ["refresh_token"] = refresh, ["id_token"] = id, ["expires_in"] = (long)AccessLifetime.TotalSeconds };
    }

    private static string Jwt(JsonObject claims)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return B64("{\"alg\":\"none\"}") + "." + B64(claims.ToJsonString()) + ".sig";
    }

    private bool Authorized(IReadOnlyDictionary<string, string> headers)
    {
        var token = headers.TryGetValue("authorization", out var a) && a.StartsWith("Bearer ", StringComparison.Ordinal) ? a[7..] : string.Empty;
        if (RejectNextAccess)
        {
            RejectNextAccess = false;
            _access[token] = false;
            return false;
        }

        return _access.TryGetValue(token, out var valid) && valid && headers.GetValueOrDefault("chatgpt-account-id") == "acct-123";
    }

    private HttpResponseMessage Models(IReadOnlyDictionary<string, string> headers)
        => !Authorized(headers)
            ? Json(401, new JsonObject { ["detail"] = "Unauthorized" })
            : ModelsStatus is { } status
            ? Json((int)status, new JsonObject { ["detail"] = "client_version not supported" })
            : Json(200, new JsonObject
            {
                ["models"] = new JsonArray(
                    new JsonObject { ["slug"] = "gpt-text", ["display_name"] = "GPT Text", ["visibility"] = "list" },
                    new JsonObject { ["slug"] = "gpt-tools", ["display_name"] = "GPT Tools", ["visibility"] = "list" },
                    new JsonObject { ["slug"] = "gpt-hidden", ["display_name"] = "Hidden", ["visibility"] = "hide" }),
            });

    private HttpResponseMessage Responses(IReadOnlyDictionary<string, string> headers, JsonObject? body)
    {
        if (!Authorized(headers))
        {
            return Json(401, new JsonObject { ["detail"] = "Your authentication token is not valid." });
        }

        if (body?["stream"]?.GetValue<bool>() != true || body["store"]?.GetValue<bool>() != false || body["instructions"] is null)
        {
            return Json(400, new JsonObject { ["detail"] = "Stream must be true, store false, instructions given" });
        }

        // JSON mode: the word must be in a message of the input, the instructions do not count.
        if ((string?)body["text"]?["format"]?["type"] == "json_object"
            && !(body["input"] as JsonArray ?? []).OfType<JsonObject>().Any(i => (string?)i["type"] == "message" && i["content"]?.ToJsonString().Contains("json", StringComparison.OrdinalIgnoreCase) == true))
        {
            return Json(400, new JsonObject { ["error"] = new JsonObject { ["type"] = "invalid_request_error", ["message"] = "Response input messages must contain the word 'json' in some form to use 'text.format' of type 'json_object'." } });
        }

        var model = (string?)body["model"];
        if (model == "gpt-limited")
        {
            return Json(429, new JsonObject { ["error"] = new JsonObject { ["type"] = "usage_limit_reached", ["message"] = "The usage limit has been reached", ["plan_type"] = Plan, ["resets_in_seconds"] = 5400 } });
        }

        var events = new List<JsonObject> { new() { ["type"] = "response.created", ["response"] = new JsonObject { ["id"] = "resp_1" } } };
        var input = body["input"] as JsonArray ?? [];
        var last = input.OfType<JsonObject>().LastOrDefault();
        var tools = body["tools"] as JsonArray ?? [];

        if (model == "gpt-failed")
        {
            events.Add(new JsonObject { ["type"] = "response.failed", ["response"] = new JsonObject { ["error"] = new JsonObject { ["code"] = "server_error", ["message"] = "The model broke." } } });
            return Sse(events);
        }

        if (model == "gpt-tools" && tools.Count > 0 && (string?)last?["type"] != "function_call_output")
        {
            // "run: <command>" calls ssh_exec on the first server it may use (an agent); anything else the first tool with {"q":"x"}.
            var said = (string?)input.OfType<JsonObject>().LastOrDefault(i => (string?)i["role"] == "user")?["content"]?[0]?["text"] ?? string.Empty;
            var ssh = tools.OfType<JsonObject>().FirstOrDefault(t => (string?)t["name"] == "ssh_exec");
            var (name, arguments) = said.StartsWith("run: ", StringComparison.Ordinal) && ssh is not null
                ? ("ssh_exec", new JsonObject { ["server"] = (string?)ssh["parameters"]?["properties"]?["server"]?["enum"]?[0], ["command"] = said[5..].Trim() }.ToJsonString())
                : ((string?)tools[0]!["name"] ?? "tool", "{\"q\":\"x\"}");
            var cut = arguments.Length / 2;
            events.Add(new JsonObject { ["type"] = "response.output_item.added", ["output_index"] = 0, ["item"] = new JsonObject { ["type"] = "function_call", ["id"] = "fc_1", ["call_id"] = "call_fake1", ["name"] = name, ["arguments"] = string.Empty } });
            events.Add(new JsonObject { ["type"] = "response.function_call_arguments.delta", ["output_index"] = 0, ["item_id"] = "fc_1", ["delta"] = arguments[..cut] });
            events.Add(new JsonObject { ["type"] = "response.function_call_arguments.delta", ["output_index"] = 0, ["item_id"] = "fc_1", ["delta"] = arguments[cut..] });
            events.Add(new JsonObject { ["type"] = "response.output_item.done", ["output_index"] = 0, ["item"] = new JsonObject { ["type"] = "function_call", ["id"] = "fc_1", ["call_id"] = "call_fake1", ["name"] = name, ["arguments"] = arguments } });
            events.Add(Completed(9, 4));
            return Sse(events);
        }

        string answer;
        if ((string?)last?["type"] == "function_call_output")
        {
            var lines = ((string?)last["output"] ?? string.Empty).Trim().Split('\n');
            answer = "The tool answered: " + lines[^1];
        }
        else
        {
            var question = input.OfType<JsonObject>().LastOrDefault(i => (string?)i["role"] == "user")?["content"]?[0]?["text"];
            answer = "chatgpt: " + (string?)question;
        }

        foreach (var piece in new[] { answer[..Math.Min(5, answer.Length)], answer[Math.Min(5, answer.Length)..] })
        {
            events.Add(new JsonObject { ["type"] = "response.output_text.delta", ["delta"] = piece });
        }

        if (model == "gpt-broken")
        {
            return Sse(events);
        }

        events.Add(Completed(12, 6));
        return Sse(events);
    }

    private static JsonObject Completed(int input, int output) => new()
    {
        ["type"] = "response.completed",
        ["response"] = new JsonObject { ["id"] = "resp_1", ["status"] = "completed", ["usage"] = new JsonObject { ["input_tokens"] = input, ["output_tokens"] = output } },
    };

    private static HttpResponseMessage Sse(IEnumerable<JsonObject> events)
    {
        var text = new StringBuilder();
        foreach (var e in events)
        {
            text.Append("event: ").Append((string?)e["type"]).Append('\n').Append("data: ").Append(e.ToJsonString()).Append("\n\n");
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    private static HttpResponseMessage Json(int status, JsonObject body)
        => new((HttpStatusCode)status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(int status, string text) => new((HttpStatusCode)status) { Content = new StringContent(text) };

    public static string Serialize(object value) => JsonSerializer.Serialize(value);
}
