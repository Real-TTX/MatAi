namespace MatAi.Core.Configuration;

/// <summary>The settings an administrator changes at runtime (<c>config/system.json</c>). The rules are in <see cref="SystemConfigService"/>.</summary>
public sealed class SystemConfig
{
    public const string FileName = "system";

    /// <summary>The name in the menu and on the sign-in page.</summary>
    public string InstanceName { get; set; } = "MatAi";

    /// <summary>The address people and other sites reach MatAi at (https://ai.example.com): the snippet of the widget uses it. Empty: the address of the request.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The chat for signed-in people.</summary>
    public bool ChatEnabled { get; set; } = true;

    /// <summary>Public assistants answer visitors (each one still has to be public itself).</summary>
    public bool AssistantsEnabled { get; set; } = true;

    /// <summary>The instructions of every request: a system message in front of all others (the model's, the app's, an assistant's, the caller's). Empty: none.</summary>
    public string? BaseInstructions { get; set; }

    /// <summary>The virtual model a new conversation starts with.</summary>
    public string DefaultChatModel { get; set; } = "default";

    /// <summary>How many days the prompts of clients with prompt logging are kept.</summary>
    public int PromptLogDays { get; set; } = 14;

    /// <summary>How many months the usage counts are kept.</summary>
    public int UsageRetentionMonths { get; set; } = 13;

    /// <summary>How long MatAi waits for a provider before it tries the next one.</summary>
    public int RequestTimeoutSeconds { get; set; } = 120;

    /// <summary>Without activity a person has to sign in again after this many days.</summary>
    public int SessionLifetimeDays { get; set; } = 14;

    /// <summary>The first-run setup is done (or was skipped by MatOS through the engine API).</summary>
    public bool SetupCompleted { get; set; }
}
