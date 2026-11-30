namespace MatAi.Core.Configuration;

/// <summary>
/// The settings and their rules, shared by the Settings page and the platform API (<c>PUT /api/configure</c>): a value is checked in one place only.
/// </summary>
public sealed class SystemConfigService
{
    public const int MinPromptLogDays = 1;
    public const int MaxPromptLogDays = 365;
    public const int MinUsageMonths = 1;
    public const int MaxUsageMonths = 60;
    public const int MinTimeoutSeconds = 5;
    public const int MaxTimeoutSeconds = 600;
    public const int MinSessionDays = 1;
    public const int MaxSessionDays = 90;
    public const int MaxInstructions = 20_000;

    private readonly JsonConfigStore _store;

    public SystemConfigService(JsonConfigStore store)
    {
        _store = store;
    }

    public Task<SystemConfig> GetAsync(CancellationToken ct = default) => _store.GetAsync<SystemConfig>(SystemConfig.FileName, ct);

    /// <summary>Checks <paramref name="config"/> and saves it when every value is valid; returns the errors per key (the names of the platform fields) otherwise.</summary>
    public Task<IReadOnlyDictionary<string, string>> SaveAsync(SystemConfig config, CancellationToken ct = default) => SaveAsync(config, null, ct);

    /// <summary>
    /// As <see cref="SaveAsync(SystemConfig, CancellationToken)"/>; a new model of new conversations must also be one of <paramref name="chatModels"/> (the names of
    /// the chat virtual models), so a typo through the platform API cannot make the chat quietly use another model. An unchanged one is not checked again.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> SaveAsync(SystemConfig config, IReadOnlyCollection<string>? chatModels, CancellationToken ct = default)
    {
        var errors = Validate(config);
        if (chatModels is not null && !errors.ContainsKey("defaultChatModel"))
        {
            var wanted = config.DefaultChatModel.Trim();
            var stored = (await GetAsync(ct)).DefaultChatModel;
            if (!string.Equals(wanted, stored, StringComparison.Ordinal) && !chatModels.Contains(wanted, StringComparer.OrdinalIgnoreCase))
            {
                errors["defaultChatModel"] = chatModels.Count == 0
                    ? "There is no chat model yet: add one under Virtual models."
                    : "Choose one of the chat models: " + string.Join(", ", chatModels) + ".";
            }
            else
            {
                // The name as the model spells it.
                config.DefaultChatModel = chatModels.FirstOrDefault(n => string.Equals(n, wanted, StringComparison.OrdinalIgnoreCase)) ?? wanted;
            }
        }

        if (errors.Count == 0)
        {
            config.InstanceName = config.InstanceName.Trim();
            config.PublicUrl = string.IsNullOrWhiteSpace(config.PublicUrl) ? null : config.PublicUrl.Trim().TrimEnd('/');
            config.DefaultChatModel = config.DefaultChatModel.Trim();
            config.BaseInstructions = string.IsNullOrWhiteSpace(config.BaseInstructions) ? null : config.BaseInstructions.Trim();
            await _store.SaveAsync(SystemConfig.FileName, config, ct);
        }

        return errors;
    }

    /// <summary>A virtual model was renamed: the model of new conversations follows (<c>VirtualModelService</c>).</summary>
    public Task RenameChatModelAsync(string from, string to, CancellationToken ct = default)
        => _store.UpdateAsync<SystemConfig>(SystemConfig.FileName, c =>
        {
            if (string.Equals(c.DefaultChatModel, from, StringComparison.OrdinalIgnoreCase))
            {
                c.DefaultChatModel = to;
            }
        }, ct);

    /// <summary>Marks the first-run setup as done or not (the engine API and the setup page).</summary>
    public Task SetSetupCompletedAsync(bool completed, CancellationToken ct = default)
        => _store.UpdateAsync<SystemConfig>(SystemConfig.FileName, c => c.SetupCompleted = completed, ct);

    public static Dictionary<string, string> Validate(SystemConfig config)
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(config.InstanceName) || config.InstanceName.Trim().Length > 80)
        {
            errors["instanceName"] = "Enter a name of 1 to 80 characters.";
        }

        if (!string.IsNullOrWhiteSpace(config.PublicUrl) && !IsValidPublicUrl(config.PublicUrl.Trim()))
        {
            errors["publicUrl"] = "Enter an address like https://ai.example.com (http or https, no path).";
        }

        if (string.IsNullOrWhiteSpace(config.DefaultChatModel) || !Gateway.ModelNames.IsValid(config.DefaultChatModel.Trim()))
        {
            errors["defaultChatModel"] = "Enter the name of a virtual model (letters, digits, - . _).";
        }

        if (config.BaseInstructions is { Length: > MaxInstructions })
        {
            errors["baseInstructions"] = $"Keep the instructions under {MaxInstructions} characters.";
        }

        Range(errors, "promptLogDays", config.PromptLogDays, MinPromptLogDays, MaxPromptLogDays);
        Range(errors, "usageRetentionMonths", config.UsageRetentionMonths, MinUsageMonths, MaxUsageMonths);
        Range(errors, "requestTimeoutSeconds", config.RequestTimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds);
        Range(errors, "sessionLifetimeDays", config.SessionLifetimeDays, MinSessionDays, MaxSessionDays);
        return errors;
    }

    /// <summary>An absolute http(s) address without a path, query or fragment.</summary>
    public static bool IsValidPublicUrl(string value)
        => Uri.TryCreate(value.TrimEnd('/'), UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
           && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

    /// <summary>The names of the settings that differ (for the activity list).</summary>
    public static IReadOnlyList<string> Changes(SystemConfig before, SystemConfig after)
    {
        var changed = new List<string>();
        void Check(string name, object? a, object? b)
        {
            if (!Equals(a, b))
            {
                changed.Add(name);
            }
        }

        Check("name", before.InstanceName, after.InstanceName);
        Check("public address", before.PublicUrl, after.PublicUrl);
        Check("base instructions", before.BaseInstructions, after.BaseInstructions);
        Check("chat", before.ChatEnabled, after.ChatEnabled);
        Check("assistants", before.AssistantsEnabled, after.AssistantsEnabled);
        Check("default chat model", before.DefaultChatModel, after.DefaultChatModel);
        Check("prompt log days", before.PromptLogDays, after.PromptLogDays);
        Check("usage months", before.UsageRetentionMonths, after.UsageRetentionMonths);
        Check("timeout", before.RequestTimeoutSeconds, after.RequestTimeoutSeconds);
        Check("session days", before.SessionLifetimeDays, after.SessionLifetimeDays);
        return changed;
    }

    private static void Range(Dictionary<string, string> errors, string key, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors[key] = $"Enter a whole number from {min} to {max}.";
        }
    }
}
