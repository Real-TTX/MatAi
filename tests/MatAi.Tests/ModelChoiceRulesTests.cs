using MatAi.Core.Entities;
using MatAi.Core.Gateway;

namespace MatAi.Tests;

/// <summary>The pure rules of the model selects and the route form: what a model lacks, which one a new agent starts with, which models suit a kind.</summary>
public sealed class ModelChoiceRulesTests
{
    private static Profile Profile(ProviderKind kind = ProviderKind.OpenAi, bool enabled = true, bool signedIn = false)
        => new() { Name = "p", Kind = kind, Enabled = enabled, AccountProtected = signedIn ? "protected" : null };

    private static VirtualModel Model(bool enabled = true, params Profile[] profiles)
        => new() { Name = "m", Enabled = enabled, Routes = profiles.Select((p, i) => new ModelRoute { Position = i, Profile = p, Model = "x" }).ToList() };

    [Fact]
    public void A_model_answers_when_it_is_on_and_one_route_goes_through_a_profile_that_is_on_and_connected()
    {
        Assert.True(VirtualModelService.IsUsable(Model(true, Profile())));
        Assert.False(VirtualModelService.IsUsable(Model(true)));
        Assert.False(VirtualModelService.IsUsable(Model(false, Profile())));
        Assert.False(VirtualModelService.IsUsable(Model(true, Profile(enabled: false))));
        Assert.False(VirtualModelService.IsUsable(Model(true, Profile(ProviderKind.ChatGpt))));
        Assert.True(VirtualModelService.IsUsable(Model(true, Profile(ProviderKind.ChatGpt), Profile(ProviderKind.ChatGpt, signedIn: true))));
    }

    [Fact]
    public void A_profile_is_named_with_its_kind_and_what_keeps_it_from_answering()
    {
        Assert.Equal("p (OpenAI)", ProfileService.Describe(Profile()));
        Assert.Equal("p (OpenAI, off)", ProfileService.Describe(Profile(enabled: false)));
        Assert.Equal("p (ChatGPT account, not connected)", ProfileService.Describe(Profile(ProviderKind.ChatGpt)));
        Assert.Equal("p (ChatGPT account)", ProfileService.Describe(Profile(ProviderKind.ChatGpt, signedIn: true)));
    }

    [Fact]
    public void The_label_of_a_choice_says_what_it_lacks()
    {
        Assert.Equal("a", new ModelChoice("a", ModelKind.Chat, true, 1, true).Label);
        Assert.Equal("a (no route yet)", new ModelChoice("a", ModelKind.Chat, true, 0, false).Label);
        Assert.Equal("a (off)", new ModelChoice("a", ModelKind.Chat, false, 1, false).Label);
        Assert.Equal("a (its profiles are off or not connected)", new ModelChoice("a", ModelKind.Chat, true, 2, false).Label);
    }

    [Fact]
    public void A_new_agent_starts_on_default_only_when_it_answers()
    {
        ModelChoice C(string name, bool usable) => new(name, ModelKind.Chat, true, usable ? 1 : 0, usable);
        Assert.Equal("default", VirtualModelService.PickDefault([C("default", true), C("fast", true)]));
        Assert.Equal("gpt", VirtualModelService.PickDefault([C("default", false), C("fast", false), C("gpt", true)]));
        Assert.Equal("default", VirtualModelService.PickDefault([C("default", false), C("fast", false)]));
        Assert.Equal("fast", VirtualModelService.PickDefault([C("fast", false)]));
        Assert.Equal("default", VirtualModelService.PickDefault([]));
    }

    [Fact]
    public void The_route_form_offers_the_models_that_suit_the_kind_and_everything_when_none_would_be_left()
    {
        IReadOnlyList<string> openai = ["gpt-4o", "gpt-4o-mini", "text-embedding-3-small", "whisper-1", "tts-1", "dall-e-3", "omni-moderation-latest"];
        Assert.Equal(["gpt-4o", "gpt-4o-mini"], ProfileService.ForKind(openai, ModelKind.Chat));
        Assert.Equal(["text-embedding-3-small"], ProfileService.ForKind(openai, ModelKind.Embedding));
        Assert.Equal(["llama3.1:8b", "qwen2.5:7b"], ProfileService.ForKind(["llama3.1:8b", "qwen2.5:7b"], ModelKind.Embedding));
        Assert.Empty(ProfileService.ForKind([], ModelKind.Chat));
    }

    [Fact]
    public void A_chat_route_is_not_offered_the_models_that_cannot_chat()
    {
        IReadOnlyList<string> openai = ["babbage-002", "davinci-002", "gpt-3.5-turbo-instruct", "gpt-4o-realtime-preview", "computer-use-preview", "gpt-4o-mini", "gpt-5"];
        Assert.Equal(["gpt-4o-mini", "gpt-5"], ProfileService.ForKind(openai, ModelKind.Chat));
        IReadOnlyList<string> gemini = ["gemini-2.5-flash", "imagen-4.0-generate-001", "veo-3.0-generate-001", "text-embedding-004"];
        Assert.Equal(["gemini-2.5-flash"], ProfileService.ForKind(gemini, ModelKind.Chat));
    }

    [Fact]
    public void Price_of_finds_the_exact_name_else_the_longest_prefix()
    {
        Price P(string model) => new() { Model = model, InputPerMillion = 1, OutputPerMillion = 1 };
        IReadOnlyList<Price> prices = [P("gpt-4o*"), P("gpt-4o-mini*"), P("gpt-4o-mini-2024")];
        Assert.Equal("gpt-4o-mini-2024", UsageService.PriceOf(prices, "gpt-4o-mini-2024")!.Model);
        Assert.Equal("gpt-4o-mini*", UsageService.PriceOf(prices, "gpt-4o-mini")!.Model);
        Assert.Equal("gpt-4o*", UsageService.PriceOf(prices, "gpt-4o")!.Model);
        Assert.Null(UsageService.PriceOf(prices, "llama3.1:8b"));
        Assert.Null(UsageService.PriceOf(prices, null));
    }

    [Fact]
    public void The_suggestions_for_a_chatgpt_account_start_with_the_plain_models()
    {
        Assert.DoesNotContain("codex", MatAi.Core.Providers.ChatGpt.ChatGptAccount.SuggestedModels[0], StringComparison.Ordinal);
    }
}
