using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Security;

namespace MatAi.Tests;

/// <summary>The rules of the gateway without the site: the order of the instructions, the parameters, the caps, the order of the limits, the errors, the counter.</summary>
public sealed class GatewayRulesTests
{
    private static JsonArray Messages(params (string Role, string Content)[] messages)
        => new(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray());

    private static List<(string, string)> Pairs(JsonArray messages) => messages.Select(m => ((string)m!["role"]!, (string)m["content"]!)).ToList();

    [Fact]
    public void The_base_instructions_come_first_then_the_assistant_then_the_callers_messages_with_its_own_system_message()
    {
        var result = GatewayService.BuildMessages("Base.", "Assistant.", Messages(("system", "Client."), ("user", "Q"), ("assistant", "A"), ("user", "Q2")));

        Assert.Equal([("system", "Base."), ("system", "Assistant."), ("system", "Client."), ("user", "Q"), ("assistant", "A"), ("user", "Q2")], Pairs(result));
    }

    [Fact]
    public void Empty_instructions_add_nothing()
    {
        Assert.Equal([("user", "Q")], Pairs(GatewayService.BuildMessages(null, "  ", Messages(("user", "Q")))));
        Assert.Equal([("system", "Assistant."), ("user", "Q")], Pairs(GatewayService.BuildMessages("", "Assistant.", Messages(("user", "Q")))));
    }

    [Fact]
    public void The_callers_messages_are_not_changed()
    {
        var original = Messages(("user", "Q"));
        var result = GatewayService.BuildMessages("Base.", null, original);
        result[1]!["content"] = "changed";

        Assert.Equal("Q", (string?)original[0]!["content"]);
    }

    [Fact]
    public void Parameters_are_defaults_the_client_may_override_unless_they_are_locked()
    {
        var model = new VirtualModel { Temperature = 0.2, TopP = 0.9, PresencePenalty = 0.5 };
        var body = new JsonObject { ["temperature"] = 1.0 };
        GatewayService.ApplyParameters(body, model, null);
        Assert.Equal((1.0, 0.9, 0.5), ((double)body["temperature"]!, (double)body["top_p"]!, (double)body["presence_penalty"]!));
        Assert.Null(body["frequency_penalty"]);

        model.ParametersLocked = true;
        var locked = new JsonObject { ["temperature"] = 1.0 };
        GatewayService.ApplyParameters(locked, model, null);
        Assert.Equal(0.2, (double)locked["temperature"]!);
    }

    [Theory]
    [InlineData(null, 100, 100)]
    [InlineData(50, 100, 50)]
    [InlineData(500, 100, 100)]
    [InlineData(0, 100, 100)]
    public void The_cap_of_the_output_lowers_max_tokens_and_sets_it_when_missing(int? asked, int cap, int expected)
    {
        var body = new JsonObject();
        if (asked is { } a)
        {
            body["max_tokens"] = a;
        }

        GatewayService.ApplyParameters(body, new VirtualModel(), cap);

        Assert.Equal(expected, (int)body["max_tokens"]!);
    }

    [Fact]
    public void The_cap_applies_to_max_completion_tokens_too_and_adds_no_second_field()
    {
        var body = new JsonObject { ["max_completion_tokens"] = 9000 };
        GatewayService.ApplyParameters(body, new VirtualModel(), 1000);

        Assert.Equal(1000, (int)body["max_completion_tokens"]!);
        Assert.Null(body["max_tokens"]);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(100, null, 100)]
    [InlineData(null, 40, 40)]
    [InlineData(100, 40, 40)]
    [InlineData(30, 40, 30)]
    public void The_tightest_output_cap_of_model_and_pair_wins(int? model, int? pair, int? expected)
    {
        var client = new Client { Id = 1, ApiId = "app", ModelLimits = pair is null ? [] : [new ClientModelLimit { VirtualModel = "default", MaxOutputTokens = pair }] };

        Assert.Equal(expected, LimitService.MaxOutputTokens(new VirtualModel { Name = "default", MaxOutputTokens = model }, LimitService.PairOf(client, "DEFAULT")));
    }

    [Fact]
    public void The_rate_limits_of_a_request_are_the_three_levels_the_tightest_first()
    {
        var client = new Client { Id = 7, ApiId = "app", RequestsPerMinute = 60, ModelLimits = [new ClientModelLimit { VirtualModel = "smart", RequestsPerMinute = 5 }] };
        var model = new VirtualModel { Name = "smart", RequestsPerMinute = 20 };

        var limits = LimitService.RateLimitsOf(GatewayCaller.ForClient(client), model);

        Assert.Equal(["pair:7:smart", "model:smart", "client:7"], limits.Select(l => l.Key).ToList());
        Assert.Equal([5, 20, 60], limits.Select(l => l.Limit).ToList());
        Assert.Empty(LimitService.RateLimitsOf(GatewayCaller.ForUser(1), new VirtualModel { Name = "x" }));
    }

    [Fact]
    public void A_client_may_use_the_models_of_its_list_in_any_case_or_all_without_a_list()
    {
        Assert.True(GatewayCaller.ForClient(new Client { AllowedModels = null }).MayUse("anything"));
        var listed = GatewayCaller.ForClient(new Client { AllowedModels = "default fast" });
        Assert.True(listed.MayUse("FAST"));
        Assert.False(listed.MayUse("smart"));
        Assert.True(GatewayCaller.ForUser(3).MayUse("smart"));
    }

    [Fact]
    public void The_errors_have_openais_shape()
    {
        Assert.Equal(
            """{"error":{"message":"The model 'x' does not exist or you do not have access to it.","type":"invalid_request_error","param":"model","code":"model_not_found"}}""",
            GatewayError.ModelNotFound("x").ToJson().ToJsonString(MatAi.Core.Providers.ProviderHttp.Output));
        var limited = GatewayError.RateLimited("Too many.", 12);
        Assert.Equal((429, 12), (limited.Status, limited.RetryAfterSeconds!.Value));
        Assert.Equal("""{"error":{"message":"Too many.","type":"requests","param":null,"code":"rate_limit_exceeded"}}""", limited.ToJson().ToJsonString());
        Assert.Equal("""{"error":{"message":"Used up.","type":"insufficient_quota","param":null,"code":"insufficient_quota"}}""", GatewayError.QuotaExceeded("Used up.").ToJson().ToJsonString());
        Assert.Equal(401, GatewayError.InvalidKey().Status);
    }

    [Theory]
    [InlineData("default", true)]
    [InlineData("support-de", true)]
    [InlineData("llama3.1:8b", true)]
    [InlineData("-x", false)]
    [InlineData("has space", false)]
    [InlineData("", false)]
    public void Names_of_virtual_models(string name, bool valid) => Assert.Equal(valid, ModelNames.IsValid(name));

    [Fact]
    public void A_client_key_is_long_random_and_stored_as_its_hash()
    {
        var key = ClientKeys.New();
        Assert.Matches("^mai-[A-Za-z0-9]{40}$", key);
        Assert.NotEqual(key, ClientKeys.New());
        Assert.Equal(64, ClientKeys.Hash(key).Length);
        Assert.Equal(ClientKeys.Hash(key), ClientKeys.Hash(key));
        Assert.True(ClientKeys.FixedTimeEquals("abc", "abc"));
        Assert.False(ClientKeys.FixedTimeEquals("abc", "abd"));
        Assert.False(ClientKeys.FixedTimeEquals(null, "abc"));
    }

    [Fact]
    public void The_price_is_the_exact_model_else_the_longest_prefix()
    {
        Price[] prices =
        [
            new() { Model = "gpt-4o*", InputPerMillion = 2.5m, OutputPerMillion = 10m },
            new() { Model = "gpt-4o-mini*", InputPerMillion = 0.15m, OutputPerMillion = 0.6m },
            new() { Model = "gpt-4o-mini-2024", InputPerMillion = 1m, OutputPerMillion = 1m },
        ];

        Assert.Equal(1_000_000 * 15 / 100 + 1_000_000 * 60 / 100, UsageService.Cost(prices, "gpt-4o-mini", 1_000_000, 1_000_000));
        Assert.Equal(2_500_000 + 10_000_000, UsageService.Cost(prices, "GPT-4o-2024-08-06", 1_000_000, 1_000_000));
        Assert.Equal(2_000_000, UsageService.Cost(prices, "gpt-4o-mini-2024", 1_000_000, 1_000_000));
        Assert.Equal(0, UsageService.Cost(prices, "llama3.1:8b", 1_000_000, 1_000_000));
    }
}

/// <summary>The counter of requests in fixed windows: all limits or none, a new window starts empty.</summary>
public sealed class RateCounterTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 1, 10, 0, 5, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_request_counts_on_every_limit_or_on_none()
    {
        var clock = new Clock();
        var counter = new RateCounter(clock);
        var tight = new RateLimit("a", 1, TimeSpan.FromMinutes(1), "a");
        var loose = new RateLimit("b", 10, TimeSpan.FromMinutes(1), "b");

        Assert.True(counter.TryTake([tight, loose], out _, out _));
        Assert.False(counter.TryTake([loose, tight], out var hit, out var retry));
        Assert.Equal("a", hit!.Key);
        Assert.Equal(55, retry);

        // The refused request did not count on the loose limit: nine more fit.
        for (var i = 0; i < 9; i++)
        {
            Assert.True(counter.TryTake([loose], out _, out _));
        }

        Assert.True(counter.IsFull(loose));
        Assert.False(counter.TryTake([loose], out _, out _));

        clock.Now = clock.Now.AddMinutes(1);
        Assert.False(counter.IsFull(loose));
        Assert.True(counter.TryTake([tight, loose], out _, out _));
    }

    [Fact]
    public void A_day_and_a_minute_of_the_same_key_count_apart()
    {
        var clock = new Clock();
        var counter = new RateCounter(clock);
        var minute = new RateLimit("v", 2, TimeSpan.FromMinutes(1), "minute");
        var day = new RateLimit("v", 3, TimeSpan.FromDays(1), "day");

        Assert.True(counter.TryTake([minute, day], out _, out _));
        Assert.True(counter.TryTake([minute, day], out _, out _));
        Assert.False(counter.TryTake([minute, day], out var first, out _));
        Assert.Equal("minute", first!.Description);

        clock.Now = clock.Now.AddMinutes(2);
        Assert.True(counter.TryTake([minute, day], out _, out _));
        Assert.False(counter.TryTake([minute, day], out var second, out _));
        Assert.Equal("day", second!.Description);
    }

    [Fact]
    public void A_limit_of_zero_refuses_everything()
    {
        Assert.False(new RateCounter(new Clock()).TryTake([new RateLimit("z", 0, TimeSpan.FromMinutes(1), "zero")], out _, out _));
    }
}
