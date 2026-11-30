namespace MatAi.Core.Entities;

/// <summary>
/// A connection to an AI provider: its kind, its address and its key. The key is encrypted with Data Protection (<see cref="ApiKeyProtected"/>) and never shown again.
/// </summary>
public class Profile : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    public ProviderKind Kind { get; set; }

    /// <summary>The base address; empty: the provider's public one (required for Azure and OpenAI-compatible servers).</summary>
    public string? BaseUrl { get; set; }

    public string? ApiKeyProtected { get; set; }

    /// <summary>A ChatGPT account: its sign-in (the tokens) as one JSON document encrypted with Data Protection; null while none is connected. Read and written
    /// only by <c>ChatGptAccounts</c>, never shown, never copied.</summary>
    public string? AccountProtected { get; set; }

    /// <summary>Azure OpenAI: the api-version of the requests.</summary>
    public string? ApiVersion { get; set; }

    /// <summary>OpenAI: the organization header (optional).</summary>
    public string? Organization { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTime? LastOkUtc { get; set; }

    public DateTime? LastErrorUtc { get; set; }

    public string? LastError { get; set; }

    /// <summary>True when the last request or test through it failed.</summary>
    public bool IsFailing => LastErrorUtc is { } error && (LastOkUtc is null || error > LastOkUtc);
}

/// <summary>
/// A virtual model: the name a client sends as <c>model</c> (<c>default</c>, <c>fast</c>, <c>support-de</c>). It routes to a profile and a real model with an ordered
/// fallback list (<see cref="Routes"/>), puts its base instructions in front of the messages and has limits of its own.
/// </summary>
public class VirtualModel : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public ModelKind Kind { get; set; } = ModelKind.Chat;

    /// <summary>It takes images (vision): the chat offers attachments for it.</summary>
    public bool Vision { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Instructions MatAi puts IN FRONT of the client's messages (a system message); the client's own system message stays and comes after.</summary>
    public string? BaseInstructions { get; set; }

    /// <summary>Tokens (in + out) per calendar month across every caller; null: no limit.</summary>
    public long? MonthlyTokenBudget { get; set; }

    public int? RequestsPerMinute { get; set; }

    /// <summary>The most output tokens of an answer: a larger max_tokens of the client is lowered to it.</summary>
    public int? MaxOutputTokens { get; set; }

    public double? Temperature { get; set; }

    public double? TopP { get; set; }

    public double? PresencePenalty { get; set; }

    public double? FrequencyPenalty { get; set; }

    /// <summary>False: the values above are defaults the client may change. True: they always apply.</summary>
    public bool ParametersLocked { get; set; }

    public ChatAccess ChatAccess { get; set; } = ChatAccess.Everyone;

    public List<ModelRoute> Routes { get; set; } = [];
}

/// <summary>One step of a virtual model's route: a profile and the real model there. The first is the primary, the rest are the fallbacks in order.</summary>
public class ModelRoute : AuditableEntity
{
    public long VirtualModelId { get; set; }

    public VirtualModel? VirtualModel { get; set; }

    public int Position { get; set; }

    public long ProfileId { get; set; }

    public Profile? Profile { get; set; }

    /// <summary>The model at the provider (gpt-4o-mini, a Claude or Gemini model, an Azure deployment, llama3.1:8b).</summary>
    public string Model { get; set; } = string.Empty;
}

/// <summary>An app that calls the OpenAI-compatible API with its own key (stored as a hash; shown once).</summary>
public class Client : AuditableEntity
{
    /// <summary>The id in the address of the engine API (<c>[a-z0-9-]{2,64}</c>).</summary>
    public string ApiId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Who created it through the engine API (<c>mattiverse</c>); null: made here.</summary>
    public string? ManagedBy { get; set; }

    public string KeyHash { get; set; } = string.Empty;

    /// <summary>The first characters of the key, to recognise it (<c>mai-AbC1…</c>).</summary>
    public string KeyHint { get; set; } = string.Empty;

    /// <summary>The virtual models it may use, separated by spaces; null: all.</summary>
    public string? AllowedModels { get; set; }

    public long? MonthlyTokenBudget { get; set; }

    public int? RequestsPerMinute { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Keep the prompts and answers of this client (off by default; the settings say for how long).</summary>
    public bool LogPrompts { get; set; }

    /// <summary>
    /// The instructions of this app: a system message after the global and the model's instructions, before an assistant's prompt and the app's own messages
    /// (<see cref="Gateway.GatewayService.BuildMessages"/>).
    /// </summary>
    public string? Instructions { get; set; }

    /// <summary>Tags of the app, separated by spaces (<c>internal</c>, <c>eu-only</c>): a routing policy matches them like the tags of a request.</summary>
    public string? Tags { get; set; }

    public DateTime? LastUsedUtc { get; set; }

    public List<ClientModelLimit> ModelLimits { get; set; } = [];

    /// <summary>The tags of the app (never null).</summary>
    public IReadOnlyList<string> TagList => Tags is null ? [] : Tags.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The virtual models it may use; null: all.</summary>
    public IReadOnlyList<string>? AllowedList => AllowedModels is null ? null : AllowedModels.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>The limits of one client for one virtual model (the pair). The tightest of client, model and pair wins.</summary>
public class ClientModelLimit : AuditableEntity
{
    public long ClientId { get; set; }

    public Client? Client { get; set; }

    public string VirtualModel { get; set; } = string.Empty;

    public long? MonthlyTokenBudget { get; set; }

    public int? RequestsPerMinute { get; set; }

    public int? MaxOutputTokens { get; set; }
}

/// <summary>One request through the gateway: who, which virtual model, where it went, tokens, time and the cost estimate. Never the content.</summary>
public class UsageRecord : AuditableEntity
{
    public UsageSource Source { get; set; }

    public long? ClientId { get; set; }

    public long? UserId { get; set; }

    public long? AssistantId { get; set; }

    /// <summary>The agent of a request of the source Agent.</summary>
    public long? AgentId { get; set; }

    public string VirtualModel { get; set; } = string.Empty;

    public long? ProfileId { get; set; }

    public string? ProviderModel { get; set; }

    public int InputTokens { get; set; }

    public int OutputTokens { get; set; }

    public int LatencyMs { get; set; }

    /// <summary>The estimate in millionths of a dollar (from the price table).</summary>
    public long CostMicros { get; set; }

    public UsageStatus Status { get; set; }

    public int Attempts { get; set; }

    public bool Stream { get; set; }

    public string? Error { get; set; }
}

/// <summary>A prompt and its answer, kept only for a client with prompt logging on, and only for the days of the settings.</summary>
public class PromptLog : AuditableEntity
{
    public long? ClientId { get; set; }

    public string VirtualModel { get; set; } = string.Empty;

    public string Request { get; set; } = string.Empty;

    public string? Response { get; set; }
}

/// <summary>A price of the table: dollars per million tokens for a model (an exact name, or a prefix ending in <c>*</c>).</summary>
public class Price : AuditableEntity
{
    public string Model { get; set; } = string.Empty;

    public decimal InputPerMillion { get; set; }

    public decimal OutputPerMillion { get; set; }
}

/// <summary>
/// A rule of the policy-based routing: when a request matches (an app, a tag of the request or of the app, the virtual model it asks for; an empty condition matches
/// everything), it goes to <see cref="TargetModel"/> instead, or it is refused. The policies are checked in <see cref="Position"/> order and the first one that matches
/// decides; when none matches, the request keeps its virtual model. The fallbacks are those of the virtual model the request ends up at.
/// </summary>
public class RoutingPolicy : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    public int Position { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>The <see cref="Client.ApiId"/> of an app; null: any caller (the chat and the public assistants too).</summary>
    public string? ClientApiId { get; set; }

    /// <summary>A tag of the request (<c>X-MatAi-Tags</c>) or of the app; null: any.</summary>
    public string? Tag { get; set; }

    /// <summary>The virtual model the request asks for; null: any.</summary>
    public string? RequestedModel { get; set; }

    public PolicyAction Action { get; set; }

    /// <summary>The virtual model the request goes to (<see cref="PolicyAction.Route"/>).</summary>
    public string? TargetModel { get; set; }

    public string? Note { get; set; }
}
