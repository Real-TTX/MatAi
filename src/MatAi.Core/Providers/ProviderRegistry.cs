using MatAi.Core.Entities;
using MatAi.Core.Providers.ChatGpt;

namespace MatAi.Core.Providers;

/// <summary>The adapter that speaks the protocol of a kind of profile.</summary>
public sealed class ProviderRegistry
{
    private readonly OpenAiAdapter _openAi;
    private readonly AnthropicAdapter _anthropic;
    private readonly GeminiAdapter _gemini;
    private readonly ChatGptAdapter _chatGpt;

    public ProviderRegistry(OpenAiAdapter openAi, AnthropicAdapter anthropic, GeminiAdapter gemini, ChatGptAdapter chatGpt)
    {
        _openAi = openAi;
        _anthropic = anthropic;
        _gemini = gemini;
        _chatGpt = chatGpt;
    }

    public IProviderAdapter For(ProviderKind kind) => kind switch
    {
        ProviderKind.Anthropic => _anthropic,
        ProviderKind.Gemini => _gemini,
        ProviderKind.ChatGpt => _chatGpt,
        _ => _openAi,
    };
}
