namespace MatAi.Core.Entities;

/// <summary>The state of a row: 0 deleted (soft delete), 1 created, 2 updated.</summary>
public enum UpdateState
{
    Deleted = 0,
    Created = 1,
    Updated = 2,
}

/// <summary>What a person may do in MatAi: an administrator manages the gateway, a user chats.</summary>
public enum UserRole
{
    User = 0,
    Admin = 1,
}

/// <summary>The kind of AI provider a profile connects to; it decides the protocol MatAi speaks to it.</summary>
public enum ProviderKind
{
    /// <summary>api.openai.com with an API key.</summary>
    OpenAi = 0,

    /// <summary>Anthropic's Messages API.</summary>
    Anthropic = 1,

    /// <summary>Google Gemini (Generative Language API).</summary>
    Gemini = 2,

    /// <summary>Mistral (an OpenAI-like API at api.mistral.ai).</summary>
    Mistral = 3,

    /// <summary>Azure OpenAI: deployments at a resource address with an api-version.</summary>
    AzureOpenAi = 4,

    /// <summary>Any server that speaks the OpenAI API: Ollama, LM Studio, vLLM, LiteLLM, ...</summary>
    OpenAiCompatible = 5,

    /// <summary>A local Ollama (its OpenAI-compatible <c>/v1</c>; no key, the address defaults to the container <c>ollama</c> on the same network).</summary>
    Ollama = 6,

    /// <summary>A ChatGPT account (Plus, Pro, Business, ...) signed in with OpenAI's device code flow instead of an API key: the Responses API of the Codex backend.</summary>
    ChatGpt = 7,
}

/// <summary>What a routing policy does with a request it matches.</summary>
public enum PolicyAction
{
    /// <summary>The request goes to another virtual model (its routes, fallbacks, instructions and limits).</summary>
    Route = 0,

    /// <summary>The request is refused (403 <c>model_not_allowed</c>) before it reaches a provider.</summary>
    Deny = 1,
}

/// <summary>What a virtual model is for: chat completions or embeddings.</summary>
public enum ModelKind
{
    Chat = 0,
    Embedding = 1,
}

/// <summary>Who may pick a virtual model in the chat of MatAi.</summary>
public enum ChatAccess
{
    Nobody = 0,
    Admins = 1,
    Everyone = 2,
}

/// <summary>Where a request came from.</summary>
public enum UsageSource
{
    Api = 0,
    Chat = 1,
    Assistant = 2,

    /// <summary>An agent of MatAi thinking in the chat (its tools run in MatAi).</summary>
    Agent = 3,
}

/// <summary>How a request ended.</summary>
public enum UsageStatus
{
    Ok = 0,
    Failed = 1,
    Limited = 2,
    Cancelled = 3,
}

/// <summary>The lines of the activity list.</summary>
public enum ActivityKind
{
    SignIn = 0,
    SignInFailed = 1,
    SignOut = 2,
    SetupCompleted = 3,
    SettingsChanged = 4,
    UserChanged = 5,
    ProfileChanged = 6,
    ProfileTested = 7,
    ModelChanged = 8,
    ClientChanged = 9,
    ClientKeyIssued = 10,
    AssistantChanged = 11,
    PricesChanged = 12,
    TwoFactorChanged = 13,
    PasswordChanged = 14,
    LinkedWithIdentity = 15,
    PolicyChanged = 16,
    BindingChanged = 17,
    CredentialChanged = 18,
    AgentChanged = 19,
    AutomationChanged = 20,
}
