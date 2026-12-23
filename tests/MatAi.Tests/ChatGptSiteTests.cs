using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers.ChatGpt;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatAi.Tests;

/// <summary>
/// A ChatGPT account in the whole site, against the fake OpenAI of <see cref="AiFactory.ChatGpt"/>: connected through the profile's page (the code, the asking,
/// no token in a page or in the database in plain text), then a provider like any other: a route of a virtual model for the apps (<c>/v1</c>, also streamed and
/// with tools), the next route when the plan's limit is reached, an agent's turn, the test, the renewal of the worker, disconnect and delete.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class ChatGptSiteTests
{
    private readonly AiFactory _site;

    public ChatGptSiteTests(AiFactory site)
    {
        _site = site;
    }

    private static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static JsonObject Chat(string model, string question, bool stream = false) => new()
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = question }),
        ["stream"] = stream,
    };

    /// <summary>A ChatGPT profile connected the way a person does it (start, confirm at OpenAI, the page asks), through the services.</summary>
    private Task<Profile> ConnectedAsync(string tag) => ConnectedAsync(_site, tag);

    /// <summary>The same on another site (<see cref="FirstStepsTests"/>).</summary>
    internal static async Task<Profile> ConnectedAsync(AiFactory site, string tag)
    {
        var profile = await site.WithScopeAsync(async sp =>
        {
            var (p, errors) = await sp.GetRequiredService<ProfileService>().SaveAsync(null, new ProfileInput(tag, ProviderKind.ChatGpt, "https://ignored.test", "sk-ignored", null, null, true));
            Assert.True(p is not null, string.Join(", ", errors.Values));
            return p!;
        });
        Assert.Null(profile.BaseUrl);
        Assert.Null(profile.ApiKeyProtected);

        var account = site.Services.GetRequiredService<ChatGptAccounts>().For(profile.Id, profile.Name);
        var (pending, error) = await account.StartLoginAsync();
        Assert.Null(error);
        site.ChatGpt.Approve(pending!.UserCode);
        for (var i = 0; i < 40 && !(await account.GetStatusAsync(poll: true)).Connected; i++)
        {
            await Task.Delay(100);
        }

        Assert.True((await account.GetStatusAsync(poll: false)).Connected);
        return profile;
    }

    [Fact]
    public async Task A_person_connects_the_account_on_its_profile_page_and_no_token_ever_reaches_the_page_or_the_database_in_plain_text()
    {
        var tag = AiFactory.Tag();
        var browser = await _site.AdminAsync();
        var created = await AiFactory.PostFormAsync(browser, "/Profiles/Edit", new Dictionary<string, string> { ["Input.Name"] = tag, ["Input.Kind"] = "ChatGpt", ["Input.Enabled"] = "true" });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var page = created.Headers.Location!.OriginalString;
        var html = await browser.GetStringAsync(page);
        Assert.Contains("Connect the ChatGPT account", html, StringComparison.Ordinal);
        Assert.Contains("data-chatgpt", html, StringComparison.Ordinal);
        Assert.Contains("Not connected", await browser.GetStringAsync("/Profiles?q=" + tag), StringComparison.Ordinal);

        var token = await AiFactory.TokenAsync(browser, page);
        using var start = new HttpRequestMessage(HttpMethod.Post, page + "&handler=Connect");
        start.Headers.Add("RequestVerificationToken", token);
        var started = JsonNode.Parse(await (await browser.SendAsync(start)).Content.ReadAsStringAsync())!;
        Assert.True((bool)started["ok"]!);
        var code = (string)started["status"]!["pending"]!["userCode"]!;
        Assert.Equal(FakeChatGpt.Issuer + "/codex/device", (string?)started["status"]!["pending"]!["verificationUrl"]);

        // Reloaded in the middle: the code is still there.
        Assert.Contains(code, await browser.GetStringAsync(page), StringComparison.Ordinal);
        var waiting = JsonNode.Parse(await browser.GetStringAsync(page + "&handler=Account"))!;
        Assert.False((bool)waiting["connected"]!);

        _site.ChatGpt.Approve(code);
        JsonNode status = waiting;
        for (var i = 0; i < 40 && !(bool)status["connected"]!; i++)
        {
            await Task.Delay(100);
            status = JsonNode.Parse(await browser.GetStringAsync(page + "&handler=Account"))!;
        }

        Assert.True((bool)status["connected"]!);
        Assert.Equal(("person@example.test", "plus"), ((string?)status["email"], (string?)status["plan"]));

        var connected = await browser.GetStringAsync(page);
        Assert.Contains("Connected.", connected, StringComparison.Ordinal);
        Assert.Contains("gpt-text, gpt-tools", connected, StringComparison.Ordinal);
        Assert.Contains("Disconnect", connected, StringComparison.Ordinal);

        var tested = await AiFactory.PostFormAsync(browser, page, new Dictionary<string, string> { ["Input.Name"] = tag }, page + "&handler=Test");
        Assert.Contains("Connected: 2 models", await tested.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var stored = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Profiles.AsNoTracking().SingleAsync(p => p.Name == tag));
        Assert.NotNull(stored.AccountProtected);
        Assert.DoesNotContain("rt-secret", stored.AccountProtected, StringComparison.Ordinal);
        Assert.DoesNotContain("acct-123", stored.AccountProtected, StringComparison.Ordinal);
        var issued = _site.ChatGpt.To("/oauth/token").Count;
        Assert.True(issued > 0);
        foreach (var shown in new[] { status.ToJsonString(), connected, await browser.GetStringAsync("/Profiles?q=" + tag), await browser.GetStringAsync("/Activity") })
        {
            Assert.DoesNotContain("rt-secret", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJ", shown, StringComparison.Ordinal); // no JWT
        }

        Assert.Contains("ChatGPT account connected (plus)", await browser.GetStringAsync("/Activity"), StringComparison.Ordinal);

        // Disconnect: the sign-in is gone, the card offers Connect again.
        var gone = await AiFactory.PostFormAsync(browser, page, [], page + "&handler=Disconnect");
        Assert.Equal(HttpStatusCode.Redirect, gone.StatusCode);
        Assert.Null((await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Profiles.AsNoTracking().SingleAsync(p => p.Name == tag))).AccountProtected);
        Assert.Contains("Connect the ChatGPT account", await browser.GetStringAsync(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_app_reaches_the_account_through_a_virtual_model_streamed_or_not_and_it_costs_nothing()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        await _site.ModelAsync(tag, [(profile, "gpt-text")]);
        var (client, key) = await _site.ClientAsync(tag);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().SavePriceAsync(null, "gpt-text", 100, 100)); // an API price that must not apply

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "hello there")));
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(tag, (string?)json["model"]);
        Assert.Equal("chatgpt: hello there", (string?)json["choices"]![0]!["message"]!["content"]);
        Assert.Equal(12, (int)json["usage"]!["prompt_tokens"]!);
        var sent = _site.ChatGpt.To("/responses").Last();
        Assert.Equal(("gpt-text", "acct-123", "matai"), ((string?)sent.Body!["model"], sent.Headers["chatgpt-account-id"], sent.Headers["originator"]));

        var stream = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "and now in pieces", stream: true)));
        var events = AiFactory.Events(await stream.Content.ReadAsStringAsync());
        Assert.Equal("[DONE]", events[^1]);
        Assert.Equal("chatgpt: and now in pieces", string.Concat(AiFactory.Objects(string.Join("\n\n", events.Select(e => "data: " + e)) + "\n\n").Select(MatAi.Core.Providers.ProviderHttp.DeltaText)));

        var usage = await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().RecentAsync(5, client.Id));
        Assert.Equal(2, usage.Count);
        Assert.All(usage, u => Assert.Equal((UsageStatus.Ok, 0L, profile.Id), (u.Status, u.CostMicros, u.ProfileId)));
    }

    [Fact]
    public async Task Json_mode_works_when_only_the_apps_system_message_says_json()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        await _site.ModelAsync(tag, [(profile, "gpt-text")]);
        var (_, key) = await _site.ClientAsync(tag);

        var ask = Chat(tag, "three words");
        ask["messages"]!.AsArray().Insert(0, new JsonObject { ["role"] = "system", ["content"] = "Answer as JSON." });
        ask["response_format"] = new JsonObject { ["type"] = "json_object" };
        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(ask));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("chatgpt: three words", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["choices"]![0]!["message"]!["content"]);
    }

    [Fact]
    public async Task Tools_go_through_as_function_calls_and_their_results_come_back()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        await _site.ModelAsync(tag, [(profile, "gpt-tools")]);
        var (_, key) = await _site.ClientAsync(tag);
        var tools = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "lookup", ["parameters"] = new JsonObject { ["type"] = "object" } } });

        var ask = Chat(tag, "find x");
        ask["tools"] = tools.DeepClone();
        var called = JsonNode.Parse(await (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(ask))).Content.ReadAsStringAsync())!;
        var call = called["choices"]![0]!["message"]!["tool_calls"]![0]!;
        Assert.Equal(("call_fake1", "lookup", "{\"q\":\"x\"}"), ((string?)call["id"], (string?)call["function"]!["name"], (string?)call["function"]!["arguments"]));
        Assert.Equal("tool_calls", (string?)called["choices"]![0]!["finish_reason"]);

        var answer = Chat(tag, "find x");
        answer["tools"] = tools.DeepClone();
        answer["messages"]!.AsArray().Add(called["choices"]![0]!["message"]!.DeepClone());
        answer["messages"]!.AsArray().Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = "call_fake1", ["content"] = "x is 42" });
        var done = JsonNode.Parse(await (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(answer))).Content.ReadAsStringAsync())!;
        Assert.Equal("The tool answered: x is 42", (string?)done["choices"]![0]!["message"]!["content"]);
        var input = _site.ChatGpt.To("/responses").Last().Body!["input"]!.AsArray();
        Assert.Equal(["message", "function_call", "function_call_output"], input.Select(i => (string?)i!["type"]));
    }

    [Fact]
    public async Task The_plans_usage_limit_passes_the_request_to_the_next_route_and_says_when_it_resets()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        var other = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(profile, "gpt-limited"), (other, "gpt-backup")]);
        var (_, key) = await _site.ClientAsync(tag);

        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "hi")));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.EndsWith("/gpt-backup", response.Headers.GetValues("X-MatAi-Route").Single());
        var failing = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id));
        Assert.True(failing!.IsFailing);
        Assert.Equal("The usage limit of the ChatGPT account (plus) is reached. It resets in 1 h 30 min. MatAi tries the next route of the model, if it has one.", failing.LastError);

        // Alone, the limit is the answer the app gets.
        var alone = AiFactory.Tag();
        await _site.ModelAsync(alone, [(profile, "gpt-limited")]);
        var (_, aloneKey) = await _site.ClientAsync(alone);
        var refused = await _site.OpenAi(aloneKey).PostAsync("/v1/chat/completions", Json(Chat(alone, "hi")));
        Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
        Assert.Contains("usage limit of the ChatGPT account", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_works_with_the_account_its_tool_runs_and_it_answers_with_the_result()
    {
        var tag = AiFactory.Tag();
        var host = tag + ".test";
        var profile = await ConnectedAsync(tag);
        await _site.ModelAsync(tag, [(profile, "gpt-tools")]);
        var agent = await _site.WithScopeAsync(async sp =>
        {
            var (key, keyErrors) = await sp.GetRequiredService<CredentialService>().SaveAsync(null, new CredentialInput(tag, CredentialKind.SshKey, host, null, "deploy", Generate: true));
            Assert.True(key is not null, string.Join(", ", keyErrors.Select(e => e.Message)));
            var (a, errors) = await sp.GetRequiredService<AgentService>().SaveAsync(null, new AgentInput(tag, "Tests things", tag, "Be brief.", true, ChatAccess.Admins, "uptime", false, 8, 30, 16_000, [key!.Id]));
            Assert.True(a is not null, string.Join(", ", errors.Select(e => e.Message)));
            return a!;
        });
        var browser = await _site.AdminAsync();
        var token = await AiFactory.TokenAsync(browser, "/Chat");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/chat/api/send") { Content = Json(new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: uptime" }) };
        request.Headers.Add("RequestVerificationToken", token);
        var events = AiFactory.Objects(await (await browser.SendAsync(request)).Content.ReadAsStringAsync());

        Assert.Equal("done", (string?)events.Last(e => (string?)e["type"] == "tool")["run"]!["status"]);
        Assert.Equal(["uptime"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        Assert.StartsWith("The tool answered:", (string?)events.Last(e => (string?)e["type"] == "text")["text"], StringComparison.Ordinal);
        Assert.Equal("done", (string?)events[^1]["type"]);
    }

    [Fact]
    public async Task The_worker_renews_the_sign_in_and_a_refused_one_marks_the_profile_failing_until_disconnected()
    {
        var tag = AiFactory.Tag();
        _site.ChatGpt.AccessLifetime = TimeSpan.FromMinutes(10);
        try
        {
            var profile = await ConnectedAsync(tag);
            var model = AiFactory.Tag();
            await _site.ModelAsync(model, [(profile, "gpt-text")]);
            var (_, key) = await _site.ClientAsync(model);
            var worker = ActivatorUtilities.CreateInstance<ChatGptRefreshWorker>(_site.Services, NullLogger<ChatGptRefreshWorker>.Instance);

            var before = _site.ChatGpt.To("/oauth/token").Count;
            await worker.RunOnceAsync();
            Assert.True(_site.ChatGpt.To("/oauth/token").Count > before);
            Assert.NotNull((await _site.Services.GetRequiredService<ChatGptAccounts>().For(profile.Id).GetStatusAsync(poll: false)).LastRefresh);

            _site.ChatGpt.RefreshStatus = HttpStatusCode.Unauthorized;
            Assert.True(await worker.RunOnceAsync() >= 1);
            var failing = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id));
            Assert.True(failing!.IsFailing);
            Assert.Contains("expired or was revoked. Connect it again under Profiles → " + tag, failing.LastError, StringComparison.Ordinal);

            var refused = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(model, "hi")));
            Assert.Equal(HttpStatusCode.BadGateway, refused.StatusCode);
            Assert.Contains("Connect it again", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var browser = await _site.AdminAsync();
            var page = await browser.GetStringAsync("/Profiles/Edit?id=" + profile.Id);
            Assert.Contains("The sign-in no longer works.", page, StringComparison.Ordinal);
            Assert.Contains("Connect again", page, StringComparison.Ordinal);
        }
        finally
        {
            _site.ChatGpt.RefreshStatus = null;
            _site.ChatGpt.AccessLifetime = TimeSpan.FromHours(1);
        }
    }

    [Fact]
    public async Task Another_kind_or_a_delete_takes_the_sign_in_away()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().SaveAsync(profile.Id, new ProfileInput(tag, ProviderKind.OpenAi, null, "sk-test", null, null, true)));
        var changed = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Profiles.AsNoTracking().SingleAsync(p => p.Id == profile.Id));
        Assert.Null(changed.AccountProtected);

        var second = await ConnectedAsync(AiFactory.Tag());
        Assert.Null(await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().DeleteAsync(second.Id)));
        var deleted = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Profiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == second.Id));
        Assert.Equal(UpdateState.Deleted, deleted.UpdateState);
        Assert.Null(deleted.AccountProtected);
    }

    [Fact]
    public async Task The_route_form_offers_the_models_of_the_account_and_the_models_of_the_codex_cli_while_it_lists_none()
    {
        var browser = await _site.AdminAsync();
        var connected = await ConnectedAsync(AiFactory.Tag());
        var listed = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={connected.Id}&kind=Chat"))!;
        Assert.Equal(["gpt-text", "gpt-tools"], listed["models"]!.AsArray().Select(m => (string?)m).ToList());
        Assert.False((bool)listed["suggested"]!);
        // The account's own list is what its plan offers, in the backend's order: the form may choose its first.
        Assert.Equal("gpt-text", (string?)listed["preferred"]);

        // Not connected yet: the suggestions, and why; none chosen by the form (they are not tried with every plan).
        var waiting = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<ProfileService>().SaveAsync(null, new ProfileInput(AiFactory.Tag(), ProviderKind.ChatGpt, null, null, null, null, true))).Profile!);
        var suggested = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={waiting.Id}&kind=Chat"))!;
        Assert.True((bool)suggested["suggested"]!);
        Assert.Null((string?)suggested["preferred"]);
        Assert.Equal(ChatGptAccount.SuggestedModels, suggested["models"]!.AsArray().Select(m => (string)m!).ToList());
        Assert.Contains("not connected", (string?)suggested["error"], StringComparison.Ordinal);
        Assert.Contains($"{waiting.Name} (ChatGPT account, not connected)", await browser.GetStringAsync("/Models/Edit"), StringComparison.Ordinal);
        foreach (var shown in new[] { listed.ToJsonString(), suggested.ToJsonString() })
        {
            Assert.DoesNotContain("eyJ", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("rt-", shown, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task When_the_backend_does_not_list_the_models_the_test_still_passes_the_profile_is_not_marked_and_a_route_works()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        // Marked failing before (the old test took any failing list for a refused sign-in): a passed test clears that.
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().MarkAsync(profile.Id, "ChatGPT refused the account (HTTP 401)."));
        Assert.True((await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id)))!.IsFailing);
        _site.ChatGpt.ModelsStatus = HttpStatusCode.BadRequest;
        try
        {
            var test = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().TestAsync(profile.Id));
            Assert.True(test.Ok, test.Message);
            Assert.Contains("Signed in, but the account did not list its models", test.Message, StringComparison.Ordinal);
            Assert.False((await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id)))!.IsFailing);

            var browser = await _site.AdminAsync();
            var suggested = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={profile.Id}&kind=Chat"))!;
            Assert.True((bool)suggested["suggested"]!);
            Assert.Contains("HTTP 400", (string?)suggested["error"], StringComparison.Ordinal);

            // The calls do not depend on the list.
            await _site.ModelAsync(tag, [(profile, "gpt-text")]);
            var (_, key) = await _site.ClientAsync(tag);
            var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions", Json(Chat(tag, "hello")));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        finally
        {
            _site.ChatGpt.ModelsStatus = null;
        }
    }

    [Fact]
    public async Task When_the_backend_fails_on_the_list_the_test_does_not_pass_and_marks_nothing()
    {
        var profile = await ConnectedAsync(AiFactory.Tag());
        _site.ChatGpt.ModelsStatus = HttpStatusCode.ServiceUnavailable;
        try
        {
            var test = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().TestAsync(profile.Id));
            Assert.False(test.Ok, test.Message);
            Assert.Contains("did not answer the list of models", test.Message, StringComparison.Ordinal);
            Assert.False((await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id)))!.IsFailing);
        }
        finally
        {
            _site.ChatGpt.ModelsStatus = null;
        }
    }

    [Fact]
    public async Task A_route_to_a_model_the_account_does_not_offer_is_named_on_the_page_of_the_model()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        var wrong = await _site.ModelAsync(tag + "-old", [(profile, "gpt-4o-mini")]);
        var right = await _site.ModelAsync(tag + "-ok", [(profile, "gpt-text")]);
        var browser = await _site.AdminAsync();

        var page = await browser.GetStringAsync($"/Models/Edit?id={wrong.Id}");
        Assert.Contains("A route fails.", page, StringComparison.Ordinal);
        Assert.Contains($"gpt-4o-mini through {profile.Name} (the account does not offer it)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("A route fails.", await browser.GetStringAsync($"/Models/Edit?id={right.Id}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_embedding_model_cannot_route_to_a_chatgpt_account()
    {
        var tag = AiFactory.Tag();
        var profile = await ConnectedAsync(tag);
        var (model, errors) = await _site.WithScopeAsync(sp => sp.GetRequiredService<VirtualModelService>().SaveAsync(null,
            new VirtualModelInput(tag, null, ModelKind.Embedding, false, true, null, null, null, null, null, null, null, null, false, ChatAccess.Nobody, [new RouteInput(profile.Id, "gpt-text")])));
        Assert.Null(model);
        Assert.Equal(VirtualModelService.NoEmbeddings, errors["Routes"]);
    }
}
