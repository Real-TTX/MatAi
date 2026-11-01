using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The limits on three levels (the client, the virtual model, the client with that model): every one that applies is checked, the tightest decides, and the answer
/// is OpenAI's 429 (<c>rate_limit_exceeded</c> with Retry-After for a full minute, <c>insufficient_quota</c> for a used-up monthly budget).
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class LimitTests
{
    private readonly AiFactory _site;

    public LimitTests(AiFactory site)
    {
        _site = site;
    }

    private static StringContent Chat(string model) => new(new JsonObject
    {
        ["model"] = model,
        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
    }.ToJsonString(), Encoding.UTF8, "application/json");

    private static async Task<JsonNode> ErrorOf(HttpResponseMessage response) => JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!;

    [Fact]
    public async Task A_full_minute_of_the_client_is_openais_429_rate_limit_exceeded_with_retry_after()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (_, key) = await _site.ClientAsync(tag, perMinute: 2);
        var api = _site.OpenAi(key);

        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag))).StatusCode);
        var limited = await api.PostAsync("/v1/chat/completions", Chat(tag));

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(int.Parse(limited.Headers.GetValues("Retry-After").Single()) is > 0 and <= 60);
        var json = JsonNode.Parse(await limited.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(["error"], json.Select(p => p.Key).ToList());
        Assert.Equal(["message", "type", "param", "code"], json["error"]!.AsObject().Select(p => p.Key).ToList());
        Assert.Equal(("requests", "rate_limit_exceeded"), ((string?)json["error"]!["type"], (string?)json["error"]!["code"]));
        Assert.Contains($"client '{tag}'", (string?)json["error"]!["message"]);
        // The refused request reached no provider.
        Assert.Equal(2, (await FakeProvider.InstanceAsync()).Of(tag).Count);
    }

    [Fact]
    public async Task The_tightest_rate_wins_model_over_client_and_pair_over_both()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-m", [(ok, "gpt-test")], m => m with { RequestsPerMinute = 2 });
        await _site.ModelAsync(tag + "-p", [(ok, "gpt-test")]);
        await _site.ModelAsync(tag + "-free", [(ok, "gpt-test")]);
        var (client, key) = await _site.ClientAsync(tag, perMinute: 10);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().SetPairLimitsAsync(client.Id, [new PairLimitInput(tag + "-p", null, 1, null)]));
        var api = _site.OpenAi(key);

        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag + "-m"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag + "-m"))).StatusCode);
        var model = await api.PostAsync("/v1/chat/completions", Chat(tag + "-m"));
        Assert.Equal(HttpStatusCode.TooManyRequests, model.StatusCode);
        Assert.Contains($"model '{tag}-m'", (string?)(await ErrorOf(model))["message"]);

        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag + "-p"))).StatusCode);
        var pair = await api.PostAsync("/v1/chat/completions", Chat(tag + "-p"));
        Assert.Equal(HttpStatusCode.TooManyRequests, pair.StatusCode);
        Assert.Contains($"client '{tag}' with model '{tag}-p'", (string?)(await ErrorOf(pair))["message"]);

        // Another model of the same client still has room: the pair limits only its pair.
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag + "-free"))).StatusCode);
    }

    [Fact]
    public async Task A_used_up_monthly_budget_is_insufficient_quota_on_each_level()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-a", [(ok, "gpt-test")]);
        await _site.ModelAsync(tag + "-shared", [(ok, "gpt-test")], m => m with { MonthlyTokenBudget = 20 });
        await _site.ModelAsync(tag + "-pair", [(ok, "gpt-test")]);
        var (budgeted, budgetKey) = await _site.ClientAsync(tag + "-c", budget: 10);
        var (first, firstKey) = await _site.ClientAsync(tag + "-1");
        var (_, secondKey) = await _site.ClientAsync(tag + "-2");
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().SetPairLimitsAsync(first.Id, [new PairLimitInput(tag + "-pair", 5, null, null)]));

        // The client: 18 tokens of 10 are used by the first request, the second is refused.
        var api = _site.OpenAi(budgetKey);
        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag + "-a"))).StatusCode);
        var client = await api.PostAsync("/v1/chat/completions", Chat(tag + "-a"));
        Assert.Equal(HttpStatusCode.TooManyRequests, client.StatusCode);
        var error = await ErrorOf(client);
        Assert.Equal(("insufficient_quota", "insufficient_quota"), ((string?)error["type"], (string?)error["code"]));
        Assert.Contains($"client '{tag}-c'", (string?)error["message"]);

        // The virtual model: across clients (18 + 18 > 20 after two requests).
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(firstKey).PostAsync("/v1/chat/completions", Chat(tag + "-shared"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(secondKey).PostAsync("/v1/chat/completions", Chat(tag + "-shared"))).StatusCode);
        var model = await _site.OpenAi(firstKey).PostAsync("/v1/chat/completions", Chat(tag + "-shared"));
        Assert.Equal(HttpStatusCode.TooManyRequests, model.StatusCode);
        Assert.Contains($"model '{tag}-shared'", (string?)(await ErrorOf(model))["message"]);

        // The pair: only this client with this model.
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(firstKey).PostAsync("/v1/chat/completions", Chat(tag + "-pair"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _site.OpenAi(firstKey).PostAsync("/v1/chat/completions", Chat(tag + "-pair"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(secondKey).PostAsync("/v1/chat/completions", Chat(tag + "-pair"))).StatusCode);

        // A refused request is recorded as limited, with no tokens.
        var records = await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().RecentAsync(10, budgeted.Id));
        Assert.Equal([UsageStatus.Limited, UsageStatus.Ok], records.Select(r => r.Status).ToList());
        Assert.Equal(0, records[0].InputTokens + records[0].OutputTokens);
    }

    [Fact]
    public async Task When_two_budgets_are_used_up_the_tighter_one_is_named()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")], m => m with { MonthlyTokenBudget = 15 });
        var (_, key) = await _site.ClientAsync(tag, budget: 12);
        var api = _site.OpenAi(key);

        Assert.Equal(HttpStatusCode.OK, (await api.PostAsync("/v1/chat/completions", Chat(tag))).StatusCode);
        var refused = await api.PostAsync("/v1/chat/completions", Chat(tag));

        Assert.Contains($"client '{tag}'", (string?)(await ErrorOf(refused))["message"]);
    }
}
