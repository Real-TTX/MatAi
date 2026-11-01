using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Providers;

namespace MatAi.Tests;

/// <summary>The translation of OpenAI's chat completions to Anthropic's Messages API and to Gemini, and back; what goes to OpenAI itself.</summary>
public sealed class AdapterTests
{
    private static JsonObject Request() => (JsonObject)JsonNode.Parse("""
        {
          "model": "default",
          "temperature": 0.4,
          "max_tokens": 300,
          "stop": "END",
          "messages": [
            { "role": "system", "content": "Base." },
            { "role": "system", "content": "Client." },
            { "role": "user", "content": [ { "type": "text", "text": "What is on it?" }, { "type": "image_url", "image_url": { "url": "data:image/jpeg;base64,AAAA" } } ] },
            { "role": "assistant", "content": null, "tool_calls": [ { "id": "call_9", "type": "function", "function": { "name": "lookup", "arguments": "{\"q\":\"cat\"}" } } ] },
            { "role": "tool", "tool_call_id": "call_9", "content": "{\"found\":true}" },
            { "role": "user", "content": "And now?" }
          ],
          "tools": [ { "type": "function", "function": { "name": "lookup", "description": "Look up", "parameters": { "$schema": "x", "type": "object", "additionalProperties": false, "properties": { "q": { "type": "string" } } } } } ],
          "tool_choice": "required"
        }
        """)!;

    [Fact]
    public void Anthropic_gets_system_images_tools_and_tool_results_in_its_own_shape()
    {
        var body = AnthropicAdapter.ToAnthropic("claude-x", Request(), stream: true);

        Assert.Equal("claude-x", (string?)body["model"]);
        Assert.Equal("Base.\n\nClient.", (string?)body["system"]);
        Assert.Equal(300, (int)body["max_tokens"]!);
        Assert.Equal(0.4, (double)body["temperature"]!);
        Assert.Equal("END", (string?)body["stop_sequences"]![0]);
        Assert.True((bool)body["stream"]!);
        var messages = body["messages"]!.AsArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(m => (string?)m!["role"]).ToList());
        var image = messages[0]!["content"]![1]!;
        Assert.Equal(("base64", "image/jpeg", "AAAA"), ((string?)image["source"]!["type"], (string?)image["source"]!["media_type"], (string?)image["source"]!["data"]));
        var use = messages[1]!["content"]![0]!;
        Assert.Equal(("tool_use", "call_9", "lookup", "cat"), ((string?)use["type"], (string?)use["id"], (string?)use["name"], (string?)use["input"]!["q"]));
        // The tool result and the next question are one user turn (the roles take turns).
        var turn = messages[2]!["content"]!.AsArray();
        Assert.Equal(("tool_result", "call_9"), ((string?)turn[0]!["type"], (string?)turn[0]!["tool_use_id"]));
        Assert.Equal("And now?", (string?)turn[1]!["text"]);
        Assert.Equal(("lookup", "object"), ((string?)body["tools"]![0]!["name"], (string?)body["tools"]![0]!["input_schema"]!["type"]));
        Assert.Equal("any", (string?)body["tool_choice"]!["type"]);
    }

    [Fact]
    public void Anthropics_answer_becomes_openais_with_tool_calls_and_finish_reasons()
    {
        var answer = (JsonObject)JsonNode.Parse("""
            { "id": "msg_1", "content": [ { "type": "text", "text": "Let me look." }, { "type": "tool_use", "id": "toolu_1", "name": "lookup", "input": { "q": "dog" } } ],
              "stop_reason": "tool_use", "usage": { "input_tokens": 20, "output_tokens": 8 } }
            """)!;

        var result = AnthropicAdapter.FromAnthropic(answer, "claude-x");

        var choice = result.Response["choices"]![0]!;
        Assert.Equal("tool_calls", (string?)choice["finish_reason"]);
        Assert.Equal("Let me look.", (string?)choice["message"]!["content"]);
        Assert.Equal(("toolu_1", "lookup", "{\"q\":\"dog\"}"), ((string?)choice["message"]!["tool_calls"]![0]!["id"], (string?)choice["message"]!["tool_calls"]![0]!["function"]!["name"], (string?)choice["message"]!["tool_calls"]![0]!["function"]!["arguments"]));
        Assert.Equal(new ProviderUsage(20, 8), result.Usage);
        Assert.Equal("length", AnthropicAdapter.FinishReason("max_tokens"));
        Assert.Equal("stop", AnthropicAdapter.FinishReason("end_turn"));
    }

    [Fact]
    public void Gemini_gets_system_instruction_model_turns_function_parts_and_a_clean_schema()
    {
        var body = GeminiAdapter.ToGemini(Request());

        Assert.Equal("Base.\n\nClient.", (string?)body["systemInstruction"]!["parts"]![0]!["text"]);
        var contents = body["contents"]!.AsArray();
        Assert.Equal(["user", "model", "user"], contents.Select(c => (string?)c!["role"]).ToList());
        Assert.Equal(("image/jpeg", "AAAA"), ((string?)contents[0]!["parts"]![1]!["inlineData"]!["mimeType"], (string?)contents[0]!["parts"]![1]!["inlineData"]!["data"]));
        Assert.Equal("lookup", (string?)contents[1]!["parts"]![0]!["functionCall"]!["name"]);
        // The function response names the function of the call it answers.
        Assert.Equal("lookup", (string?)contents[2]!["parts"]![0]!["functionResponse"]!["name"]);
        Assert.True((bool)contents[2]!["parts"]![0]!["functionResponse"]!["response"]!["found"]!);
        Assert.Equal((0.4, 300), ((double)body["generationConfig"]!["temperature"]!, (int)body["generationConfig"]!["maxOutputTokens"]!));
        var parameters = body["tools"]![0]!["functionDeclarations"]![0]!["parameters"]!.AsObject();
        Assert.False(parameters.ContainsKey("$schema"));
        Assert.False(parameters.ContainsKey("additionalProperties"));
        Assert.Equal("ANY", (string?)body["toolConfig"]!["functionCallingConfig"]!["mode"]);
    }

    [Fact]
    public void Geminis_answer_becomes_openais()
    {
        var answer = (JsonObject)JsonNode.Parse("""
            { "candidates": [ { "content": { "parts": [ { "text": "thinking", "thought": true }, { "text": "Hello" }, { "text": " there" } ] }, "finishReason": "MAX_TOKENS" } ],
              "usageMetadata": { "promptTokenCount": 7, "candidatesTokenCount": 3, "thoughtsTokenCount": 2 } }
            """)!;

        var result = GeminiAdapter.FromGemini(answer, "gemini-x");

        Assert.Equal("Hello there", (string?)result.Response["choices"]![0]!["message"]!["content"]);
        Assert.Equal("length", (string?)result.Response["choices"]![0]!["finish_reason"]);
        Assert.Equal(new ProviderUsage(7, 5), result.Usage);
    }

    [Fact]
    public void Gemini_refuses_an_image_that_is_not_a_data_url()
    {
        var request = (JsonObject)JsonNode.Parse("""{"messages":[{"role":"user","content":[{"type":"image_url","image_url":{"url":"https://example.com/cat.png"}}]}]}""")!;

        var error = Assert.Throws<ProviderException>(() => GeminiAdapter.ToGemini(request));
        Assert.True(error.IsClientError);
    }

    [Fact]
    public void Openai_gets_the_real_model_max_completion_tokens_and_asks_for_the_usage_of_a_stream()
    {
        var target = new ProviderTarget(1, "p", ProviderKind.OpenAi, "https://api.openai.com/v1", "sk", null, null, "gpt-4o-mini");
        var body = OpenAiAdapter.Prepare(target, new JsonObject { ["model"] = "default", ["max_tokens"] = 50, ["stream"] = true }, stream: true);

        Assert.Equal("gpt-4o-mini", (string?)body["model"]);
        Assert.Null(body["max_tokens"]);
        Assert.Equal(50, (int)body["max_completion_tokens"]!);
        Assert.True((bool)body["stream_options"]!["include_usage"]!);

        var compatible = OpenAiAdapter.Prepare(target with { Kind = ProviderKind.OpenAiCompatible }, new JsonObject { ["max_tokens"] = 50 }, stream: false);
        Assert.Equal(50, (int)compatible["max_tokens"]!);
        Assert.Null(compatible["stream"]);
        Assert.Null(OpenAiAdapter.Prepare(target with { Kind = ProviderKind.Mistral }, new JsonObject(), stream: true)["stream_options"]);
    }

    [Fact]
    public void A_target_never_shows_its_key()
    {
        var target = new ProviderTarget(1, "OpenAI", ProviderKind.OpenAi, "https://api.openai.com/v1", "sk-secret", null, null, "gpt");

        Assert.DoesNotContain("sk-secret", target.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Server_sent_events_are_read_with_several_data_lines_comments_and_crlf()
    {
        var text = ": comment\r\nevent: x\r\ndata: {\"a\":1}\r\n\r\ndata: one\ndata: two\n\ndata: [DONE]\n\n";
        var events = new List<string>();
        await foreach (var data in ProviderHttp.ReadEventsAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), CancellationToken.None))
        {
            events.Add(data);
        }

        Assert.Equal(["{\"a\":1}", "one\ntwo", "[DONE]"], events);
    }

    [Theory]
    [InlineData("""{"error":{"message":"Bad key"}}""", "Bad key")]
    [InlineData("""{"error":"Plain"}""", "Plain")]
    [InlineData("not json", "not json")]
    [InlineData("", "no details")]
    public void The_message_of_an_error_answer(string body, string message) => Assert.Equal(message, ProviderHttp.ErrorMessage(body));

    [Fact]
    public void A_data_url_is_split_into_type_and_data()
    {
        Assert.Equal(("image/png", "AAA="), ProviderHttp.DataUrl("data:image/png;base64,AAA=")!.Value);
        Assert.Null(ProviderHttp.DataUrl("https://example.com/a.png"));
        Assert.Null(ProviderHttp.DataUrl("data:text/plain,hello"));
    }
}
