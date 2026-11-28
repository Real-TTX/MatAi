using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>The rules of the policy-based routing (pure): the first enabled policy that matches decides, every condition it has must hold, tags are cleaned.</summary>
public sealed class RoutingRulesTests
{
    private static RoutingPolicy Policy(int position, string? client = null, string? tag = null, string? model = null, string? target = "fast", PolicyAction action = PolicyAction.Route, bool enabled = true)
        => new() { Id = position, Name = "p" + position, Position = position, ClientApiId = client, Tag = tag, RequestedModel = model, TargetModel = target, Action = action, Enabled = enabled };

    [Fact]
    public void The_first_enabled_policy_that_matches_decides_in_the_order_of_the_list()
    {
        var policies = new[] { Policy(3, target: "third"), Policy(1, client: "matcms", target: "first"), Policy(2, model: "default", target: "second", enabled: false) };

        Assert.Equal("first", PolicyService.Decide(policies, "matcms", [], "default")!.TargetModel);
        Assert.Equal("third", PolicyService.Decide(policies, "matsplit", [], "default")!.TargetModel);
        Assert.Null(PolicyService.Decide([Policy(1, client: "matcms")], "matsplit", [], "default"));
    }

    [Fact]
    public void Every_condition_of_a_policy_must_hold_and_an_empty_one_matches_everything()
    {
        var policy = Policy(1, client: "matcms", tag: "private", model: "smart", target: "local");

        Assert.NotNull(PolicyService.Decide([policy], "matcms", ["private"], "SMART"));
        Assert.Null(PolicyService.Decide([policy], "matcms", ["public"], "smart"));
        Assert.Null(PolicyService.Decide([policy], "matcms", ["private"], "default"));
        Assert.Null(PolicyService.Decide([policy], null, ["private"], "smart"));
        Assert.NotNull(PolicyService.Decide([Policy(1)], null, [], "anything"));
    }

    [Fact]
    public void A_deny_policy_refuses_and_names_no_target()
    {
        var decision = PolicyService.Decide([Policy(1, tag: "blocked", action: PolicyAction.Deny)], "x", ["blocked"], "default");

        Assert.True(decision!.Denied);
        Assert.Null(decision.TargetModel);
    }

    [Fact]
    public void Tags_are_small_letters_each_once_and_what_is_not_a_tag_is_left_out()
    {
        Assert.Equal(["private", "eu-only", "a.b_c"], PolicyService.ParseTags("Private, eu-only;  a.b_c private  -bad <x>"));
        Assert.Empty(PolicyService.ParseTags(null));
        Assert.Equal("one two", PolicyService.NormalizeTags("one,two"));
        Assert.Null(PolicyService.NormalizeTags(" , "));
    }

    [Fact]
    public void A_policy_needs_a_name_and_a_route_policy_a_target_other_than_what_it_asks_for()
    {
        Assert.Contains("Name", PolicyService.Validate(new PolicyInput("", true, null, null, null, PolicyAction.Deny, null, null)).Keys);
        Assert.Contains("TargetModel", PolicyService.Validate(new PolicyInput("x", true, null, null, null, PolicyAction.Route, null, null)).Keys);
        Assert.Contains("TargetModel", PolicyService.Validate(new PolicyInput("x", true, null, null, "fast", PolicyAction.Route, "FAST", null)).Keys);
        Assert.Contains("Tag", PolicyService.Validate(new PolicyInput("x", true, null, "Not A Tag", null, PolicyAction.Deny, null, null)).Keys);
        Assert.Empty(PolicyService.Validate(new PolicyInput("x", true, "matcms", "private", "default", PolicyAction.Route, "local", null)));
    }

    [Fact]
    public void The_instructions_come_in_their_order_global_model_app_assistant_and_then_the_callers_messages()
    {
        var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = "Own." }, new JsonObject { ["role"] = "user", ["content"] = "Q" });

        var result = GatewayService.BuildMessages(["Global.", "Model.", null, "  ", "App.", "Assistant."], messages);

        Assert.Equal(["Global.", "Model.", "App.", "Assistant.", "Own.", "Q"], result.Select(m => (string)m!["content"]!).ToList());
    }

    [Fact]
    public void The_broker_marks_of_matos_and_its_earlier_name_are_one_owner()
    {
        Assert.True(ClientService.SameOwner("matos", "mattiverse"));
        Assert.True(ClientService.SameOwner("manual", "manual"));
        Assert.False(ClientService.SameOwner("manual", "matos"));
        Assert.False(ClientService.SameOwner(null, "matos"));
    }

    [Fact]
    public void The_address_of_a_binding_is_the_internal_one_with_v1_and_falls_back_to_the_public_ones()
    {
        Assert.Equal("http://matos-matai-matai:2310/v1", AiBindings.ApiUrl(new MatBindingParty("matai", "MatAi", "https://ai.example.com", "http://matos-matai-matai:2310/"), null, null));
        Assert.Equal("https://ai.example.com/v1", AiBindings.ApiUrl(new MatBindingParty("matai", "MatAi", "https://ai.example.com"), "https://other.example.com", null));
        Assert.Equal("https://set.example.com/v1", AiBindings.ApiUrl(new MatBindingParty("matai", "MatAi"), "https://set.example.com", null));
        var request = new DefaultHttpContext().Request;
        request.Scheme = "http";
        request.Host = new HostString("localhost", 2310);
        Assert.Equal("http://localhost:2310/v1", AiBindings.ApiUrl(new MatBindingParty("matai", "MatAi"), null, request));
    }
}

/// <summary>The routing policies, the instructions of the settings and of an app, and the bindings of <c>ai.openai</c>, end to end against the fake provider.</summary>
[Collection(SiteCollection.Name)]
public sealed class RoutingApiTests
{
    private readonly AiFactory _site;

    public RoutingApiTests(AiFactory site)
    {
        _site = site;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static JsonObject Chat(string model) => new()
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
    };

    private Task<RoutingPolicy> PolicyAsync(PolicyInput input)
        => _site.WithScopeAsync(async sp =>
        {
            var (policy, errors) = await sp.GetRequiredService<PolicyService>().SaveAsync(null, input);
            Assert.True(policy is not null, string.Join(", ", errors.Values));
            return policy!;
        });

    [Fact]
    public async Task A_policy_sends_the_requests_of_one_app_to_another_model_and_says_so()
    {
        var tag = AiFactory.Tag();
        var cloud = await _site.ProfileAsync(tag + "c", "openai");
        var local = await _site.ProfileAsync(tag + "l", "openai");
        await _site.ModelAsync(tag, [(cloud, "gpt-cloud")]);
        await _site.ModelAsync(tag + "-local", [(local, "llama-local")]);
        var (_, routed) = await _site.ClientAsync(tag + "-a");
        var (_, other) = await _site.ClientAsync(tag + "-b");
        await PolicyAsync(new PolicyInput("Local for " + tag, true, tag + "-a", null, tag, PolicyAction.Route, tag + "-local", null));

        var answer = await _site.OpenAi(routed).PostAsync("/v1/chat/completions", Json(Chat(tag)));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.StartsWith(Uri.EscapeDataString("Local for " + tag), answer.Headers.GetValues("X-MatAi-Policy").Single());
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(other).PostAsync("/v1/chat/completions", Json(Chat(tag)))).StatusCode);

        var fake = await FakeProvider.InstanceAsync();
        Assert.Equal("llama-local", (string?)fake.Of(tag + "l").Single().Body!["model"]);
        Assert.Equal("gpt-cloud", (string?)fake.Of(tag + "c").Single().Body!["model"]);
    }

    [Fact]
    public async Task A_tag_of_the_request_or_of_the_app_matches_and_a_deny_policy_answers_403_before_any_provider()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(profile, "gpt-test")]);
        var (client, key) = await _site.ClientAsync(tag);
        await PolicyAsync(new PolicyInput("No " + tag, true, null, tag + "-blocked", tag, PolicyAction.Deny, null, null));

        var api = _site.OpenAi(key);
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions") { Content = Json(Chat(tag)) };
        request.Headers.Add("X-MatAi-Tags", "other, " + tag + "-blocked");
        var refused = await api.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("model_not_allowed", (string?)JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["error"]!["code"]);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Json(Chat(tag)))).StatusCode);

        await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().UpdateAsync(client.Id, new ClientInput(client.ApiId, client.DisplayName, null, null, null, true, false, null, tag + "-blocked")));
        Assert.Equal(HttpStatusCode.Forbidden, (await api.PostAsync("/v1/chat/completions", Json(Chat(tag)))).StatusCode);
        Assert.Single((await FakeProvider.InstanceAsync()).Of(tag));
    }

    [Fact]
    public async Task The_global_the_models_and_the_apps_instructions_reach_the_provider_in_this_order()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(profile, "gpt-test")], m => m with { BaseInstructions = "Model." });
        var (client, key) = await _site.ClientAsync(tag);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().UpdateAsync(client.Id, new ClientInput(client.ApiId, client.DisplayName, null, null, null, true, false, "App.")));
        await SetGlobalAsync("Global.");
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag)))).StatusCode);
        }
        finally
        {
            await SetGlobalAsync(null);
        }

        var sent = (await FakeProvider.InstanceAsync()).Of(tag).Single().Body!["messages"]!.AsArray();
        Assert.Equal(["Global.", "Model.", "App.", "hi"], sent.Select(m => (string)m!["content"]!).ToList());
    }

    [Fact]
    public async Task A_broker_binds_an_app_its_key_works_once_shown_a_rebind_keeps_it_and_unbind_removes_the_client()
    {
        var consumer = "app-" + AiFactory.Tag();
        var platform = _site.Engine(AiFactory.PlatformApiKey);
        object Body(bool renew = false) => new
        {
            version = 1,
            managedBy = "matos",
            consumer = new { id = consumer, name = "The App", url = "https://app.example.com", internalUrl = "http://app:8080" },
            provider = new { url = "https://ai.example.com", internalUrl = "http://matos-matai-matai:2310" },
            @params = new { model = "fast" },
            renew,
        };

        var made = await platform.PutAsJsonAsync($"/api/bindings/ai.openai/{consumer}", Body());
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var variables = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["variables"]!;
        Assert.Equal("http://matos-matai-matai:2310/v1", (string?)variables["MATAI_URL"]);
        Assert.Equal("fast", (string?)variables["MATAI_MODEL"]);
        var key = (string)variables["MATAI_KEY"]!;
        Assert.StartsWith("mai-", key);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        var again = JsonNode.Parse(await (await platform.PutAsJsonAsync($"/api/bindings/ai.openai/{consumer}", Body())).Content.ReadAsStringAsync())!["variables"]!;
        Assert.True((bool)again["MATAI_KEY"]!["isSet"]!);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        var list = JsonNode.Parse(await platform.GetStringAsync("/api/bindings"))!["bindings"]!.AsArray();
        var listed = Assert.Single(list, b => (string?)b!["consumer"] == consumer)!;
        Assert.Equal(("ai.openai", "The App", "matos"), ((string)listed["capability"]!, (string)listed["name"]!, (string)listed["managedBy"]!));

        Assert.Equal(HttpStatusCode.NotFound, (await platform.DeleteAsync($"/api/bindings/ai.openai/{consumer}?managedBy=manual")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await platform.DeleteAsync($"/api/bindings/ai.openai/{consumer}?managedBy=matos")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);
    }

    [Fact]
    public async Task A_client_made_by_hand_is_not_taken_over_by_a_binding_and_the_bindings_need_the_platform_key()
    {
        var tag = AiFactory.Tag();
        await _site.ClientAsync(tag);
        var body = new { version = 1, managedBy = "matos", consumer = new { id = tag, name = tag }, provider = new { }, @params = new { }, renew = false };

        Assert.Equal(HttpStatusCode.Conflict, (await _site.Engine(AiFactory.PlatformApiKey).PutAsJsonAsync($"/api/bindings/ai.openai/{tag}", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _site.Engine(null).GetAsync("/api/bindings")).StatusCode);
    }

    private Task SetGlobalAsync(string? instructions)
        => _site.WithScopeAsync(async sp =>
        {
            var config = sp.GetRequiredService<SystemConfigService>();
            var c = await config.GetAsync();
            c.BaseInstructions = instructions;
            Assert.Empty(await config.SaveAsync(c));
        });
}
