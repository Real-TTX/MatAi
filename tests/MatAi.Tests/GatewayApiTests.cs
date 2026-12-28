using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The OpenAI-compatible API end to end, against the fake provider: the models a client sees, the errors in OpenAI's shape, the instructions in front of the
/// messages, the parameters and the cap of the output, the fallbacks, streaming, tools, images, embeddings and the translation to Anthropic and Gemini.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class GatewayApiTests
{
    private readonly AiFactory _site;

    public GatewayApiTests(AiFactory site)
    {
        _site = site;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static JsonObject Chat(string model, string question = "hi", bool stream = false) => new()
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = question }),
        ["stream"] = stream,
    };

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response) => (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [Fact]
    public async Task Models_lists_exactly_the_virtual_models_the_client_may_use()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-a", [(profile, "gpt-test")]);
        await _site.ModelAsync(tag + "-b", [(profile, "gpt-test")]);
        await _site.ModelAsync(tag + "-c", [(profile, "gpt-test")]);
        await _site.ModelAsync(tag + "-noroute", []);
        await _site.ModelAsync(tag + "-off", [(profile, "gpt-test")], m => m with { Enabled = false });
        var (_, key) = await _site.ClientAsync(tag, [tag + "-a", tag + "-b", tag + "-noroute", tag + "-off", tag + "-missing"]);

        var response = await _site.OpenAi(key).GetAsync("/v1/models");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadAsync(response);
        Assert.Equal("list", (string?)json["object"]);
        var ids = json["data"]!.AsArray().Select(m => (string?)m!["id"]).ToList();
        Assert.Equal([tag + "-a", tag + "-b"], ids.Order().ToList());
        var first = json["data"]![0]!.AsObject();
        Assert.Equal(["id", "object", "created", "owned_by"], first.Select(p => p.Key).ToList());
        Assert.Equal("model", (string?)first["object"]);
        Assert.Equal("matai", (string?)first["owned_by"]);
    }

    [Fact]
    public async Task An_unknown_model_or_one_the_client_may_not_use_is_openais_404_model_not_found()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-secret", [(profile, "gpt-test")]);
        var (_, key) = await _site.ClientAsync(tag, [tag + "-other"]);
        var client = _site.OpenAi(key);

        foreach (var model in new[] { "nope-" + tag, tag + "-secret" })
        {
            var response = await client.PostAsync("/v1/chat/completions", Json(Chat(model)));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(
                "{\"error\":{\"message\":\"The model '" + model + "' does not exist or you do not have access to it.\",\"type\":\"invalid_request_error\",\"param\":\"model\",\"code\":\"model_not_found\"}}",
                await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/v1/models/" + tag + "-secret")).StatusCode);
    }

    [Fact]
    public async Task Without_a_valid_key_the_api_answers_401_invalid_api_key()
    {
        foreach (var key in new[] { null, "mai-wrong", "sk-something" })
        {
            var response = await _site.OpenAi(key).GetAsync("/v1/models");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = (await ReadAsync(response))["error"]!;
            Assert.Equal("invalid_api_key", (string?)error["code"]);
            Assert.Equal("invalid_request_error", (string?)error["type"]);
        }
    }

    [Fact]
    public async Task A_chat_completion_goes_to_the_route_and_comes_back_with_the_virtual_name_and_is_recorded()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(profile, "gpt-test")]);
        var (client, key) = await _site.ClientAsync(tag);

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "hello there")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await ReadAsync(response);
        Assert.Equal(tag, (string?)json["model"]);
        Assert.Equal("echo: hello there", (string?)json["choices"]![0]!["message"]!["content"]);
        Assert.EndsWith("/gpt-test", response.Headers.GetValues("X-MatAi-Route").Single());

        var fake = await FakeProvider.InstanceAsync();
        var sent = Assert.Single(fake.Of(tag));
        Assert.Equal("gpt-test", (string?)sent.Body!["model"]);
        Assert.Equal("Bearer sk-test-secret-key", sent.Headers["authorization"]);

        var usage = await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().RecentAsync(5, client.Id));
        var record = Assert.Single(usage);
        Assert.Equal((11, 7, UsageStatus.Ok, tag, "gpt-test"), (record.InputTokens, record.OutputTokens, record.Status, record.VirtualModel, record.ProviderModel));
    }

    [Fact]
    public async Task The_base_instructions_come_first_and_the_clients_own_system_message_stays_after_them()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(profile, "gpt-test")], m => m with { BaseInstructions = "Answer in German." });
        var (_, key) = await _site.ClientAsync(tag);
        var request = new JsonObject
        {
            ["model"] = tag,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = "You are the bot of MatSplit." },
                new JsonObject { ["role"] = "user", ["content"] = "hi" }),
        };

        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(request))).StatusCode);

        var sent = (await FakeProvider.InstanceAsync()).Of(tag).Single().Body!["messages"]!.AsArray();
        Assert.Equal(
            [("system", "Answer in German."), ("system", "You are the bot of MatSplit."), ("user", "hi")],
            sent.Select(m => ((string)m!["role"]!, (string)m["content"]!)).ToList());
    }

    [Fact]
    public async Task Parameters_of_the_model_are_defaults_unless_locked_and_the_tightest_output_cap_wins()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-soft", [(profile, "gpt-test")], m => m with { Temperature = 0.3, MaxOutputTokens = 100 });
        await _site.ModelAsync(tag + "-hard", [(profile, "gpt-test")], m => m with { Temperature = 0.3, TopP = 0.5, ParametersLocked = true, MaxOutputTokens = 100 });
        var (client, key) = await _site.ClientAsync(tag);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().SetPairLimitsAsync(client.Id, [new PairLimitInput(tag + "-hard", null, null, 40)]));
        var api = _site.OpenAi(key);

        foreach (var model in new[] { tag + "-soft", tag + "-hard" })
        {
            var request = Chat(model);
            request["temperature"] = 0.9;
            request["max_tokens"] = 500;
            Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Json(request))).StatusCode);
        }

        var noCap = Chat(tag + "-soft");
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Json(noCap))).StatusCode);

        var sent = (await FakeProvider.InstanceAsync()).Of(tag).Select(r => r.Body!).ToList();
        Assert.Equal(0.9, (double)sent[0]["temperature"]!);
        Assert.Equal(100, (int)sent[0]["max_tokens"]!);
        Assert.Equal(0.3, (double)sent[1]["temperature"]!);
        Assert.Equal(0.5, (double)sent[1]["top_p"]!);
        Assert.Equal(40, (int)sent[1]["max_tokens"]!);
        // Without max_tokens of its own the cap is set, and the default temperature too.
        Assert.Equal(100, (int)sent[2]["max_tokens"]!);
        Assert.Equal(0.3, (double)sent[2]["temperature"]!);
    }

    [Fact]
    public async Task A_failing_or_rate_limited_profile_passes_the_request_to_the_next_route()
    {
        var tag = AiFactory.Tag();
        var down = await _site.ProfileAsync(tag, "down");
        var limited = await _site.ProfileAsync(tag, "limited");
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(down, "m1"), (limited, "m2"), (ok, "m3")]);
        var (client, key) = await _site.ClientAsync(tag);

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["down", "limited", "openai"], (await FakeProvider.InstanceAsync()).Of(tag).Select(r => r.Mode).ToList());
        var record = Assert.Single(await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().RecentAsync(5, client.Id)));
        Assert.Equal((3, ok.Id, "m3"), (record.Attempts, record.ProfileId, record.ProviderModel));
        var profiles = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().ListAsync());
        Assert.True(profiles.Single(p => p.Id == down.Id).IsFailing);
        Assert.True(profiles.Single(p => p.Id == limited.Id).IsFailing);
        Assert.False(profiles.Single(p => p.Id == ok.Id).IsFailing);
    }

    [Fact]
    public async Task When_every_route_fails_the_answer_is_502_and_a_refused_request_is_400()
    {
        var tag = AiFactory.Tag();
        var down = await _site.ProfileAsync(tag, "down");
        var bad = await _site.ProfileAsync(tag, "bad");
        await _site.ModelAsync(tag + "-down", [(down, "m1"), (down, "m2")]);
        await _site.ModelAsync(tag + "-bad", [(bad, "m1")]);
        var (_, key) = await _site.ClientAsync(tag);
        var api = _site.OpenAi(key);

        var failed = await api.PostAsync("/v1/chat/completions", Json(Chat(tag + "-down")));
        Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
        var error = (await ReadAsync(failed))["error"]!;
        Assert.Equal(("server_error", "upstream_error"), ((string?)error["type"], (string?)error["code"]));
        Assert.Contains("2 tried", (string?)error["message"]);

        var refused = await api.PostAsync("/v1/chat/completions", Json(Chat(tag + "-bad")));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("invalid_request_error", (string?)(await ReadAsync(refused))["error"]!["type"]);
        // A refused request is the request's fault: the profile is not marked as failing.
        Assert.False((await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(bad.Id)))!.IsFailing);
    }

    [Fact]
    public async Task A_model_without_a_route_answers_503_model_not_configured()
    {
        var tag = AiFactory.Tag();
        await _site.ModelAsync(tag, []);
        var (_, key) = await _site.ClientAsync(tag);

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag)));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("model_not_configured", (string?)(await ReadAsync(response))["error"]!["code"]);
    }

    [Fact]
    public async Task Streaming_answers_as_server_sent_events_with_the_virtual_name_and_the_usage_only_when_asked()
    {
        var tag = AiFactory.Tag();
        var down = await _site.ProfileAsync(tag, "down");
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(down, "m1"), (ok, "gpt-test")]);
        var (_, key) = await _site.ClientAsync(tag);
        var api = _site.OpenAi(key);

        var plain = await api.PostAsync("/v1/chat/completions", Json(Chat(tag, "stream me", stream: true)));
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.Equal("text/event-stream", plain.Content.Headers.ContentType!.MediaType);
        var text = await plain.Content.ReadAsStringAsync();
        Assert.Equal("[DONE]", AiFactory.Events(text).Last());
        var chunks = AiFactory.Objects(text);
        Assert.All(chunks, c => Assert.Equal(tag, (string?)c["model"]));
        Assert.Equal("echo: stream me", string.Concat(chunks.Select(c => MatAi.Core.Providers.ProviderHttp.DeltaText(c) ?? string.Empty)));
        Assert.DoesNotContain(chunks, c => c["usage"] is not null);

        var request = Chat(tag, "count", stream: true);
        request["stream_options"] = new JsonObject { ["include_usage"] = true };
        var counted = AiFactory.Objects(await (await api.PostAsync("/v1/chat/completions", Json(request))).Content.ReadAsStringAsync());
        Assert.Equal(18, (int)counted.Last()["usage"]!["total_tokens"]!);
    }

    [Fact]
    public async Task A_stream_that_breaks_after_the_start_ends_with_an_error_event()
    {
        var tag = AiFactory.Tag();
        var broken = await _site.ProfileAsync(tag, "broken");
        await _site.ModelAsync(tag, [(broken, "m1")]);
        var (_, key) = await _site.ClientAsync(tag);

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "break", stream: true)));

        var events = AiFactory.Events(await response.Content.ReadAsStringAsync());
        Assert.Equal("[DONE]", events.Last());
        Assert.Equal("upstream_error", (string?)JsonNode.Parse(events[^2])!["error"]!["code"]);
    }

    [Fact]
    public async Task Tools_go_through_to_an_openai_compatible_provider_as_they_are()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (_, key) = await _site.ClientAsync(tag);
        var request = Chat(tag, "weather?");
        request["tools"] = Tools();
        request["tool_choice"] = "auto";

        var json = await ReadAsync(await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(request)));

        Assert.Equal("get_weather", (string?)json["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["name"]);
        var sent = (await FakeProvider.InstanceAsync()).Of(tag).Single().Body!;
        Assert.True(JsonNode.DeepEquals(Tools(), sent["tools"]));
    }

    [Fact]
    public async Task Anthropic_gets_the_messages_api_and_the_client_gets_openais_answer_streamed_or_not()
    {
        var tag = AiFactory.Tag();
        var claude = await _site.ProfileAsync(tag, "anthropic", ProviderKind.Anthropic);
        await _site.ModelAsync(tag, [(claude, "claude-test")], m => m with { BaseInstructions = "Be brief." });
        var (_, key) = await _site.ClientAsync(tag);
        var api = _site.OpenAi(key);

        var json = await ReadAsync(await api.PostAsync("/v1/chat/completions", Json(Chat(tag, "hallo"))));
        Assert.Equal("claude: hallo", (string?)json["choices"]![0]!["message"]!["content"]);
        Assert.Equal((13, 5), ((int)json["usage"]!["prompt_tokens"]!, (int)json["usage"]!["completion_tokens"]!));

        var stream = AiFactory.Objects(await (await api.PostAsync("/v1/chat/completions", Json(Chat(tag, "streamed", stream: true)))).Content.ReadAsStringAsync());
        Assert.Equal("claude: streamed", string.Concat(stream.Select(c => MatAi.Core.Providers.ProviderHttp.DeltaText(c) ?? string.Empty)));
        Assert.Equal("stop", stream.Select(c => (string?)c["choices"]?[0]?["finish_reason"]).Last(f => f is not null));

        var withTools = Chat(tag, "weather?");
        withTools["tools"] = Tools();
        var tool = await ReadAsync(await api.PostAsync("/v1/chat/completions", Json(withTools)));
        Assert.Equal("tool_calls", (string?)tool["choices"]![0]!["finish_reason"]);
        Assert.Equal("{\"city\":\"Berlin\"}", (string?)tool["choices"]![0]!["message"]!["tool_calls"]![0]!["function"]!["arguments"]);

        var sent = (await FakeProvider.InstanceAsync()).Of(tag).First();
        Assert.Equal("/v1/messages", sent.Path);
        Assert.Equal("Be brief.", (string?)sent.Body!["system"]);
        Assert.Equal(4096, (int)sent.Body["max_tokens"]!);
        Assert.Equal("sk-test-secret-key", sent.Headers["x-api-key"]);
    }

    [Fact]
    public async Task Gemini_gets_generate_content_with_the_key_in_a_header_and_streams_too()
    {
        var tag = AiFactory.Tag();
        var gemini = await _site.ProfileAsync(tag, "gemini", ProviderKind.Gemini);
        await _site.ModelAsync(tag, [(gemini, "gemini-test")]);
        await _site.ModelAsync(tag + "-embed", [(gemini, "text-embedding-test")], kind: ModelKind.Embedding);
        var (_, key) = await _site.ClientAsync(tag);
        var api = _site.OpenAi(key);

        var json = await ReadAsync(await api.PostAsync("/v1/chat/completions", Json(Chat(tag, "servus"))));
        Assert.Equal("gemini: servus", (string?)json["choices"]![0]!["message"]!["content"]);

        var stream = AiFactory.Objects(await (await api.PostAsync("/v1/chat/completions", Json(Chat(tag, "live", stream: true)))).Content.ReadAsStringAsync());
        Assert.Equal("gemini: live", string.Concat(stream.Select(c => MatAi.Core.Providers.ProviderHttp.DeltaText(c) ?? string.Empty)));

        var embeddings = await ReadAsync(await api.PostAsync("/v1/embeddings", Json(new JsonObject { ["model"] = tag + "-embed", ["input"] = new JsonArray("a", "b") })));
        Assert.Equal(2, embeddings["data"]!.AsArray().Count);
        Assert.Equal(tag + "-embed", (string?)embeddings["model"]);

        var requests = (await FakeProvider.InstanceAsync()).Of(tag);
        Assert.Equal("/v1beta/models/gemini-test:generateContent", requests[0].Path);
        Assert.Equal("?alt=sse", requests[1].Query);
        Assert.All(requests, r => Assert.Equal("sk-test-secret-key", r.Headers["x-goog-api-key"]));
        Assert.All(requests, r => Assert.DoesNotContain("key=", r.Query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Embeddings_go_to_an_embedding_model_and_a_chat_model_is_refused_there()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-embed", [(ok, "text-embedding-test")], kind: ModelKind.Embedding);
        await _site.ModelAsync(tag + "-chat", [(ok, "gpt-test")]);
        var (_, key) = await _site.ClientAsync(tag);
        var api = _site.OpenAi(key);

        var response = await api.PostAsync("/v1/embeddings", Json(new JsonObject { ["model"] = tag + "-embed", ["input"] = "hello" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, (await ReadAsync(response))["data"]![0]!["embedding"]!.AsArray().Count);

        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync("/v1/embeddings", Json(new JsonObject { ["model"] = tag + "-chat", ["input"] = "x" }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsync("/v1/chat/completions", Json(Chat(tag + "-embed")))).StatusCode);
    }

    [Fact]
    public async Task An_image_reaches_anthropic_as_a_base64_block()
    {
        var tag = AiFactory.Tag();
        var claude = await _site.ProfileAsync(tag, "anthropic", ProviderKind.Anthropic);
        await _site.ModelAsync(tag, [(claude, "claude-test")], m => m with { Vision = true });
        var (_, key) = await _site.ClientAsync(tag);
        var request = new JsonObject
        {
            ["model"] = tag,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "text", ["text"] = "what is it?" },
                    new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,iVBORw0KGgo=" } }),
            }),
        };

        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(request))).StatusCode);

        var block = (await FakeProvider.InstanceAsync()).Of(tag).Single().Body!["messages"]![0]!["content"]![1]!;
        Assert.Equal("image", (string?)block["type"]);
        Assert.Equal(("base64", "image/png", "iVBORw0KGgo="), ((string?)block["source"]!["type"], (string?)block["source"]!["media_type"], (string?)block["source"]!["data"]));
    }

    [Fact]
    public async Task The_prompt_log_keeps_the_words_and_never_the_data_of_a_picture_or_a_pdf()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai", ProviderKind.OpenAi);
        await _site.ModelAsync(tag, [(profile, "gpt-test")], m => m with { Vision = true });
        var (client, key) = await _site.ClientAsync(tag, logPrompts: true);
        var data = Convert.ToBase64String(new byte[300_000]);
        var request = Chat(tag);
        request["messages"] = new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64," + data } },
                new JsonObject { ["type"] = "file", ["file"] = new JsonObject { ["filename"] = "scan.pdf", ["file_data"] = "data:application/pdf;base64," + data } },
                new JsonObject { ["type"] = "text", ["text"] = "the words after them" }),
        });

        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(request))).StatusCode);

        var logged = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<UsageService>().PromptsAsync(client.Id, 0, 10)).Items.Single().Request);
        Assert.Contains("the words after them", logged);
        Assert.Contains("scan.pdf", logged);
        Assert.Contains("[image/png, 293 KB]", logged);
        Assert.Contains("[application/pdf, 293 KB]", logged);
        Assert.True(logged.Length < 1000);
        // The provider got all of it.
        Assert.Contains(data, (await FakeProvider.InstanceAsync()).Of(tag).Single().Body!.ToJsonString());
    }

    private static JsonArray Tools() => new(new JsonObject
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = "get_weather",
            ["description"] = "The weather of a city",
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["city"] = new JsonObject { ["type"] = "string" } },
                ["required"] = new JsonArray("city"),
            },
        },
    });
}
