using MatAi.Core.Entities;

namespace MatAi.Core.Providers;

/// <summary>The adapter that speaks the protocol of a kind of profile.</summary>
public sealed class ProviderRegistry
{
    private readonly OpenAiAdapter _openAi;
    private readonly AnthropicAdapter _anthropic;
    private readonly GeminiAdapter _gemini;

    public ProviderRegistry(OpenAiAdapter openAi, AnthropicAdapter anthropic, GeminiAdapter gemini)
    {
        _openAi = openAi;
        _anthropic = anthropic;
        _gemini = gemini;
    }

    public IProviderAdapter For(ProviderKind kind) => kind switch
    {
        ProviderKind.Anthropic => _anthropic,
        ProviderKind.Gemini => _gemini,
        _ => _openAi,
    };
}
