using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Providers;
using MatAi.Core.Providers.ChatGpt;

namespace MatAi.Tests;

/// <summary>
/// The translation between OpenAI's chat completions and the Responses API of the Codex backend (pure), the stream back as OpenAI's chunks (text, tool calls
/// in pieces or whole, the end, the tokens, failures), and the clear messages for the usage limit and a refused account.
/// </summary>
public sealed class ChatGptAdapterTests
{
    private static async Task<List<JsonObject>> ChunksAsync(string sse)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
        await using var stream = new ChatGptAdapter.Stream(null, response, "gpt-x");
        var list = new List<JsonObject>();
        await foreach (var chunk in stream.ChunksAsync(CancellationToken.None))
        {
            list.Add(chunk);
        }

        return list;
    }

    private static string Sse(params string[] events) => string.Concat(events.Select(e => "data: " + e + "\n\n"));

    [Fact]
    public void A_chat_request_becomes_instructions_and_input_items_without_sampling_or_length_parameters()
    {
        var request = JsonNode.Parse("""
        {
          "model": "smart", "temperature": 0.2, "max_tokens": 100, "top_p": 0.9, "stream": false,
          "messages": [
            { "role": "system", "content": "Be brief." },
            { "role": "developer", "content": "Answer in English." },
            { "role": "user", "content": [ { "type": "text", "text": "What is this?" }, { "type": "image_url", "image_url": { "url": "data:image/png;base64,AAAA" } } ] },
            { "role": "assistant", "content": null, "tool_calls": [ { "id": "call_1", "type": "function", "function": { "name": "ssh_exec", "arguments": "{\"command\":\"uptime\"}" } } ] },
            { "role": "tool", "tool_call_id": "call_1", "content": "up 3 days" },
            { "role": "assistant", "content": "It is up." },
            { "role": "user", "content": "Thanks" }
          ],
          "tools": [ { "type": "function", "function": { "name": "ssh_exec", "description": "Run", "parameters": { "type": "object", "properties": { "command": { "type": "string" } } } } } ],
          "tool_choice": { "type": "function", "function": { "name": "ssh_exec" } },
          "response_format": { "type": "json_schema", "json_schema": { "name": "out", "schema": { "type": "object" }, "strict": true } },
          "reasoning_effort": "low"
        }
        """)!.AsObject();

        var body = ChatGptAdapter.ToResponses("gpt-5", request);

        Assert.Equal(("gpt-5", "Be brief.\n\nAnswer in English.", false, true), ((string?)body["model"], (string?)body["instructions"], (bool)body["store"]!, (bool)body["stream"]!));
        Assert.Null(body["temperature"]);
        Assert.Null(body["max_tokens"]);
        Assert.Null(body["max_output_tokens"]);
        Assert.Null(body["top_p"]);
        Assert.Null(body["messages"]);

        var input = body["input"]!.AsArray().Select(i => i!.AsObject()).ToList();
        Assert.Equal(["message", "function_call", "function_call_output", "message", "message"], input.Select(i => (string?)i["type"]));
        Assert.Equal(["input_text", "input_image"], input[0]["content"]!.AsArray().Select(c => (string?)c!["type"]));
        Assert.Equal("data:image/png;base64,AAAA", (string?)input[0]["content"]![1]!["image_url"]);
        Assert.Equal(("call_1", "ssh_exec", "{\"command\":\"uptime\"}"), ((string?)input[1]["call_id"], (string?)input[1]["name"], (string?)input[1]["arguments"]));
        Assert.Equal(("call_1", "up 3 days"), ((string?)input[2]["call_id"], (string?)input[2]["output"]));
        Assert.Equal(("assistant", "output_text", "It is up."), ((string?)input[3]["role"], (string?)input[3]["content"]![0]!["type"], (string?)input[3]["content"]![0]!["text"]));

        var tool = body["tools"]![0]!.AsObject();
        Assert.Equal(("function", "ssh_exec", "object", false), ((string?)tool["type"], (string?)tool["name"], (string?)tool["parameters"]!["type"], (bool)tool["strict"]!));
        Assert.Equal(("function", "ssh_exec"), ((string?)body["tool_choice"]!["type"], (string?)body["tool_choice"]!["name"]));
        Assert.Equal(("json_schema", "out", true), ((string?)body["text"]!["format"]!["type"], (string?)body["text"]!["format"]!["name"], (bool)body["text"]!["format"]!["strict"]!));
        Assert.Equal("low", (string?)body["reasoning"]!["effort"]);
    }

    [Fact]
    public void Pictures_and_pdfs_of_tool_results_follow_every_output_as_a_message_of_the_person()
    {
        var input = ChatGptAdapter.ToResponses("m", AdapterTests.PicturesOfTools())["input"]!.AsArray();

        Assert.Equal(["message", "function_call", "function_call", "function_call_output", "function_call_output", "message"], input.Select(i => (string?)i!["type"]));
        Assert.Equal("user", (string?)input[5]!["role"]);
        var parts = input[5]!["content"]!.AsArray();
        Assert.Equal(["input_text", "input_image", "input_file"], parts.Select(p => (string?)p!["type"]));
        Assert.Equal(("scan.pdf", "data:application/pdf;base64,JVBERg=="), ((string?)parts[2]!["filename"], (string?)parts[2]!["file_data"]));
    }

    [Fact]
    public void Without_a_system_message_the_instructions_are_neutral_and_only_instructions_become_the_task()
    {
        var plain = ChatGptAdapter.ToResponses("m", JsonNode.Parse("""{"messages":[{"role":"user","content":"hi"}]}""")!.AsObject());
        Assert.Equal("You are a helpful assistant.", (string?)plain["instructions"]);
        Assert.Null(plain["tools"]);

        var task = ChatGptAdapter.ToResponses("m", JsonNode.Parse("""{"messages":[{"role":"system","content":"Summarise the week."}]}""")!.AsObject());
        Assert.Equal("Summarise the week.", (string?)task["input"]![0]!["content"]![0]!["text"]);
        Assert.Equal("You are a helpful assistant.", (string?)task["instructions"]);
    }

    [Theory]
    [InlineData("""[{"role":"system","content":"Reply as JSON."},{"role":"user","content":"Three words about fruit"}]""", true)]
    [InlineData("""[{"role":"user","content":"Three words"},{"role":"assistant","content":"{} is JSON"},{"role":"user","content":"More"}]""", true)]
    [InlineData("""[{"role":"system","content":"Be brief."},{"role":"user","content":[{"type":"text","text":"Three words as Json"}]}]""", false)]
    [InlineData("""[{"role":"system","content":"Give me JSON with three words."}]""", false)]
    public void Json_mode_says_json_in_the_input_because_the_backend_does_not_look_into_the_instructions(string messages, bool hinted)
    {
        var request = new JsonObject { ["messages"] = JsonNode.Parse(messages), ["response_format"] = new JsonObject { ["type"] = "json_object" } };

        var body = ChatGptAdapter.ToResponses("m", request);

        Assert.Equal("json_object", (string?)body["text"]!["format"]!["type"]);
        var hints = body["input"]!.AsArray().Where(i => (string?)i!["role"] == "developer").ToList();
        Assert.Equal(hinted ? 1 : 0, hints.Count);
        if (hinted)
        {
            Assert.Same(hints[0], body["input"]![0]);
            Assert.Equal(ChatGptAdapter.JsonHint, (string?)hints[0]!["content"]![0]!["text"]);
        }
    }

    [Theory]
    [InlineData("""{"type":"text"}""")]
    [InlineData("""{"type":"json_schema","json_schema":{"name":"out","schema":{"type":"object"}}}""")]
    public void Other_formats_leave_the_input_as_it_is(string format)
    {
        var request = JsonNode.Parse("""{"messages":[{"role":"system","content":"Be brief."},{"role":"user","content":"hi"}]}""")!.AsObject();
        request["response_format"] = JsonNode.Parse(format);

        Assert.Equal("user", (string?)Assert.Single(ChatGptAdapter.ToResponses("m", request)["input"]!.AsArray())!["role"]);
    }

    [Fact]
    public async Task Text_deltas_become_chunks_and_the_end_carries_the_reason_and_the_tokens()
    {
        var chunks = await ChunksAsync(Sse(
            """{"type":"response.created","response":{"id":"r"}}""",
            """{"type":"response.output_text.delta","delta":"Hel"}""",
            """{"type":"response.output_text.delta","delta":"lo"}""",
            """{"type":"response.completed","response":{"usage":{"input_tokens":7,"output_tokens":2}}}"""));

        Assert.Equal("assistant", (string?)chunks[0]["choices"]![0]!["delta"]!["role"]);
        Assert.Equal("Hello", string.Concat(chunks.Select(ProviderHttp.DeltaText)));
        Assert.Equal("stop", (string?)chunks[^2]["choices"]![0]!["finish_reason"]);
        Assert.Equal((7, 2), ((int)chunks[^1]["usage"]!["prompt_tokens"]!, (int)chunks[^1]["usage"]!["completion_tokens"]!));
        Assert.Empty(chunks[^1]["choices"]!.AsArray());
        Assert.All(chunks, c => Assert.Equal("chat.completion.chunk", (string?)c["object"]));
    }

    [Fact]
    public async Task A_tool_call_comes_with_its_arguments_in_pieces_or_whole_and_is_collected_into_one_answer()
    {
        var streamed = Sse(
            """{"type":"response.output_item.added","output_index":0,"item":{"type":"function_call","id":"fc","call_id":"call_9","name":"ssh_exec","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"fc","delta":"{\"command\":"}""",
            """{"type":"response.function_call_arguments.delta","output_index":0,"item_id":"fc","delta":"\"df\"}"}""",
            """{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"fc","call_id":"call_9","name":"ssh_exec","arguments":"{\"command\":\"df\"}"}}""",
            """{"type":"response.output_item.done","output_index":1,"item":{"type":"function_call","id":"fc2","call_id":"call_10","name":"http_request","arguments":"{\"path\":\"/\"}"}}""",
            """{"type":"response.completed","response":{"usage":{"input_tokens":3,"output_tokens":1}}}""");

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(streamed, Encoding.UTF8, "text/event-stream") };
        await using var stream = new ChatGptAdapter.Stream(null, response, "gpt-x");
        var result = await ChatGptAdapter.CollectAsync(stream, "gpt-x", CancellationToken.None);

        var message = result.Response["choices"]![0]!["message"]!;
        Assert.Null((string?)message["content"]);
        Assert.Equal("tool_calls", (string?)result.Response["choices"]![0]!["finish_reason"]);
        var calls = message["tool_calls"]!.AsArray();
        Assert.Equal(2, calls.Count);
        Assert.Equal(("call_9", "ssh_exec", "{\"command\":\"df\"}"), ((string?)calls[0]!["id"], (string?)calls[0]!["function"]!["name"], (string?)calls[0]!["function"]!["arguments"]));
        Assert.Equal(("call_10", "http_request", "{\"path\":\"/\"}"), ((string?)calls[1]!["id"], (string?)calls[1]!["function"]!["name"], (string?)calls[1]!["function"]!["arguments"]));
        Assert.Equal(new ProviderUsage(3, 1), result.Usage);
    }

    [Fact]
    public async Task A_stream_that_breaks_off_or_fails_throws_and_the_usage_limit_inside_it_is_a_429()
    {
        var broken = await Assert.ThrowsAsync<ProviderException>(() => ChunksAsync(Sse("""{"type":"response.output_text.delta","delta":"half"}""")));
        Assert.Equal((502, "ChatGPT broke off the answer."), (broken.StatusCode, broken.Message));

        var failed = await Assert.ThrowsAsync<ProviderException>(() => ChunksAsync(Sse("""{"type":"response.failed","response":{"error":{"code":"server_error","message":"The model broke."}}}""")));
        Assert.Equal("ChatGPT did not deliver the answer: The model broke. (server_error)", failed.Message);

        var limited = await Assert.ThrowsAsync<ProviderException>(() => ChunksAsync(Sse("""{"type":"error","error":{"code":"usage_limit_reached","message":"limit","resets_in_seconds":120}}""")));
        Assert.Equal(429, limited.StatusCode);
        Assert.Contains("It resets in 2 min.", limited.Message);

        var incomplete = await ChunksAsync(Sse("""{"type":"response.output_text.delta","delta":"a"}""", """{"type":"response.incomplete","response":{"incomplete_details":{"reason":"max_output_tokens"}}}"""));
        Assert.Equal("length", (string?)incomplete[^1]["choices"]![0]!["finish_reason"]);
    }

    [Fact]
    public void The_refusals_say_what_to_do()
    {
        var limit = ChatGptAdapter.Refusal(429, """{"error":{"type":"usage_limit_reached","message":"The usage limit has been reached","plan_type":"plus","resets_in_seconds":5400}}""", "ChatGPT");
        Assert.Equal(429, limit.StatusCode);
        Assert.Equal("The usage limit of the ChatGPT account (plus) is reached. It resets in 1 h 30 min. MatAi tries the next route of the model, if it has one.", limit.Message);
        Assert.False(limit.IsClientError);

        var refused = ChatGptAdapter.Refusal(403, """{"detail":"Forbidden"}""", "Team");
        Assert.Contains("Connect it again under Profiles → Team.", refused.Message);
        Assert.False(refused.IsClientError);

        var model = ChatGptAdapter.Refusal(400, """{"detail":"The 'gpt-x' model is not supported when using Codex with a ChatGPT account."}""", "Team");
        Assert.True(model.IsClientError);
        Assert.Contains("not supported", model.Message);
    }

    [Fact]
    public async Task The_adapter_renews_a_refused_token_once_and_has_no_embeddings()
    {
        var time = new ManualTime();
        var fake = new FakeChatGpt(() => time.Now);
        var store = new MemoryTokenStore();
        var state = new ChatGptLoginState();
        var ep = new ChatGptEndpoints(FakeChatGpt.Issuer, FakeChatGpt.Backend, 3);
        var account = new ChatGptAccount(store, () => new HttpClient(fake, false), ep, state, time, "Profiles → x");
        var (pending, _) = await account.StartLoginAsync();
        fake.Approve(pending!.UserCode);
        time.Advance(TimeSpan.FromSeconds(3));
        await account.GetStatusAsync(poll: true);

        var adapter = new ChatGptAdapter(new FixedAccounts(account));
        var target = new ProviderTarget(1, "x", ProviderKind.ChatGpt, FakeChatGpt.Backend, null, null, null, "gpt-text");
        fake.RejectNextAccess = true;
        var result = await adapter.ChatAsync(target, JsonNode.Parse("""{"messages":[{"role":"user","content":"hello"}]}""")!.AsObject(), CancellationToken.None);

        Assert.Equal("chatgpt: hello", ProviderHttp.MessageText(result.Response));
        Assert.Equal(2, fake.To("/responses").Count);
        Assert.Equal(new ProviderUsage(12, 6), result.Usage);
        Assert.Equal(["gpt-text", "gpt-tools"], await adapter.ListModelsAsync(target, CancellationToken.None));
        var embed = await Assert.ThrowsAsync<ProviderException>(() => adapter.EmbedAsync(target, new JsonObject(), CancellationToken.None));
        Assert.True(embed.IsClientError);

        var limited = await Assert.ThrowsAsync<ProviderException>(() => adapter.ChatAsync(target with { Model = "gpt-limited" }, JsonNode.Parse("""{"messages":[{"role":"user","content":"x"}]}""")!.AsObject(), CancellationToken.None));
        Assert.Equal(429, limited.StatusCode);

        await account.DisconnectAsync();
        var gone = await Assert.ThrowsAsync<ProviderException>(() => adapter.ChatAsync(target, JsonNode.Parse("""{"messages":[{"role":"user","content":"x"}]}""")!.AsObject(), CancellationToken.None));
        Assert.Equal(401, gone.StatusCode);
        Assert.Contains("not connected", gone.Message);
    }

    /// <summary>The adapter with one account (no database).</summary>
    private sealed class FixedAccounts(ChatGptAccount account) : IChatGptAccountSource
    {
        public ChatGptAccount For(long profileId, string? profileName = null) => account;
    }
}
