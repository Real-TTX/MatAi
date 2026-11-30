using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Providers;
using MatAi.Core.Providers.ChatGpt;
using MatAi.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Gateway;

/// <summary>What the form of a profile sends. <see cref="ApiKey"/> empty keeps the stored key; <see cref="ClearKey"/> removes it.</summary>
public sealed record ProfileInput(string Name, ProviderKind Kind, string? BaseUrl, string? ApiKey, string? ApiVersion, string? Organization, bool Enabled, bool ClearKey = false);

/// <summary>The result of a connection test.</summary>
public sealed record ProfileTest(bool Ok, string Message, IReadOnlyList<string> Models);

/// <summary>
/// The models a route through a profile can name, for the route form: the provider's own list, or, for a ChatGPT account that lists none, the models of the
/// Codex CLI (<see cref="Suggested"/>). <see cref="Error"/> says why the provider's list is missing, <see cref="Note"/> why a provider has no list to offer (an
/// Azure deployment); a name can always be typed. <see cref="Preferred"/> is the model the form may choose by itself: only one the provider offers this
/// account in its own order (a ChatGPT account's list), never the first of an alphabetical list (that is babbage-002 for an OpenAI key).
/// </summary>
public sealed record ProfileModels(IReadOnlyList<string> Models, bool Suggested, string? Error, string? Preferred = null, string? Note = null);

/// <summary>
/// The provider connections. A key is encrypted with Data Protection when it is saved and decrypted only for a request (<see cref="Target"/>); it is never shown
/// again and never written to a log. A test asks the provider for its models.
/// </summary>
public sealed class ProfileService
{
    /// <summary>When a success of each profile was last written (in memory).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> LastSuccess = new();

    /// <summary>The lists of models of the route form, per profile (in memory): ten minutes, a failure one minute, so an open form never waits on every change.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, CachedModels> ModelCache = new();

    /// <summary>
    /// Names that are no chat model (for a chat model's route): embeddings, speech, pictures, moderation, OpenAI's completion-only models (babbage, davinci,
    /// *-instruct), the realtime and computer-use models (not on chat completions), and Gemini's pictures and videos.
    /// </summary>
    private static readonly string[] NotChat =
        ["embed", "whisper", "tts", "dall-e", "moderation", "transcri", "gpt-image", "sora", "babbage", "davinci", "-instruct", "realtime", "computer-use", "imagen", "veo-"];

    private readonly MatAiDbContext _db;
    private readonly ISecretProtector _protector;
    private readonly ProviderRegistry _providers;
    private readonly SystemConfigService _config;
    private readonly ChatGptAccounts _accounts;

    public ProfileService(MatAiDbContext db, ISecretProtector protector, ProviderRegistry providers, SystemConfigService config, ChatGptAccounts accounts)
    {
        _db = db;
        _protector = protector;
        _providers = providers;
        _config = config;
        _accounts = accounts;
    }

    /// <summary>The ChatGPT account of a profile of that kind: its sign-in, its state, its models (<see cref="ChatGptAccount"/>).</summary>
    public ChatGptAccount Account(Profile profile) => _accounts.For(profile.Id, profile.Name);

    public Task<List<Profile>> ListAsync(CancellationToken ct = default) => _db.Profiles.AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct);

    public Task<Profile?> FindAsync(long id, CancellationToken ct = default) => _db.Profiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<int> CountAsync(CancellationToken ct = default) => _db.Profiles.CountAsync(ct);

    public async Task<int> CountFailingAsync(CancellationToken ct = default)
        => (await _db.Profiles.AsNoTracking().Where(p => p.Enabled && p.LastErrorUtc != null).ToListAsync(ct)).Count(p => p.IsFailing);

    /// <summary>The virtual models that route to a profile (a profile in use cannot be deleted).</summary>
    public Task<List<string>> UsedByAsync(long id, CancellationToken ct = default)
        => _db.ModelRoutes.Where(r => r.ProfileId == id).Select(r => r.VirtualModel!.Name).Distinct().OrderBy(n => n).ToListAsync(ct);

    public static Dictionary<string, string> Validate(ProfileInput input, bool hasKey)
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 100)
        {
            errors["Name"] = "Enter a name of 1 to 100 characters.";
        }

        if (!string.IsNullOrWhiteSpace(input.BaseUrl))
        {
            if (!Uri.TryCreate(input.BaseUrl.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                errors["BaseUrl"] = "Enter an address that starts with http:// or https://.";
            }
        }
        else if (ProviderDefaults.NeedsBaseUrl(input.Kind))
        {
            errors["BaseUrl"] = input.Kind == ProviderKind.AzureOpenAi ? "Enter the address of the Azure resource." : "Enter the address of the server (it ends in /v1).";
        }

        if (ProviderDefaults.NeedsKey(input.Kind) && !hasKey && string.IsNullOrWhiteSpace(input.ApiKey))
        {
            errors["ApiKey"] = "Enter the API key.";
        }

        if (input.ApiKey is { Length: > 2000 })
        {
            errors["ApiKey"] = "The key is too long.";
        }

        return errors;
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a profile; the errors per field otherwise.</summary>
    public async Task<(Profile? Profile, IReadOnlyDictionary<string, string> Errors)> SaveAsync(long? id, ProfileInput input, CancellationToken ct = default)
    {
        var profile = id is null ? new Profile() : await _db.Profiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null)
        {
            return (null, new Dictionary<string, string> { [string.Empty] = "The profile does not exist." });
        }

        var errors = Validate(input, profile.ApiKeyProtected is not null && !input.ClearKey);
        var name = input.Name?.Trim() ?? string.Empty;
        if (errors.Count == 0 && await _db.Profiles.AnyAsync(p => p.Name.ToLower() == name.ToLower() && p.Id != profile.Id, ct))
        {
            errors["Name"] = "Another profile has this name.";
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        // A ChatGPT account has no address and no key: it signs in (its tokens are AccountProtected, written only by the account itself).
        var account = ProviderDefaults.IsAccount(input.Kind);
        var baseUrl = account ? null : Clean(input.BaseUrl);
        var connectionChanged = profile.Kind != input.Kind || profile.BaseUrl != baseUrl || (!account && !string.IsNullOrWhiteSpace(input.ApiKey)) || input.ClearKey;
        var leftAccount = id is not null && ProviderDefaults.IsAccount(profile.Kind) && !account;
        profile.Name = name;
        profile.Kind = input.Kind;
        profile.BaseUrl = baseUrl;
        profile.ApiVersion = account ? null : Clean(input.ApiVersion);
        profile.Organization = account ? null : Clean(input.Organization);
        profile.Enabled = input.Enabled;
        if (input.ClearKey || account)
        {
            profile.ApiKeyProtected = null;
        }

        if (!account && !string.IsNullOrWhiteSpace(input.ApiKey))
        {
            profile.ApiKeyProtected = _protector.Protect(input.ApiKey.Trim());
        }

        if (leftAccount)
        {
            // No longer a ChatGPT account: its sign-in goes (a copy kept elsewhere could only spoil it).
            profile.AccountProtected = null;
            _accounts.Forget(profile.Id);
        }

        if (connectionChanged)
        {
            // A new address or key: the old result of the test says nothing any more.
            profile.LastErrorUtc = null;
            profile.LastError = null;
        }

        if (id is null)
        {
            _db.Profiles.Add(profile);
        }

        await _db.SaveChangesAsync(ct);
        return (profile, new Dictionary<string, string>());
    }

    public async Task<string?> DeleteAsync(long id, CancellationToken ct = default)
    {
        var used = await UsedByAsync(id, ct);
        if (used.Count > 0)
        {
            return "The profile is used by " + string.Join(", ", used) + ". Change those virtual models first.";
        }

        var profile = await _db.Profiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is not null)
        {
            // The row stays as deleted: the sign-in of a ChatGPT account does not.
            profile.AccountProtected = null;
            _db.Profiles.Remove(profile);
            await _db.SaveChangesAsync(ct);
            _accounts.Forget(id);
        }

        return null;
    }

    /// <summary>Where a request through <paramref name="profile"/> goes, with the key decrypted (only in memory).</summary>
    public ProviderTarget Target(Profile profile, string model)
    {
        string? key = null;
        if (profile.ApiKeyProtected is not null)
        {
            try
            {
                key = _protector.Unprotect(profile.ApiKeyProtected);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                throw new ProviderException("The key of the profile cannot be read (the keys of the data folder changed). Enter it again.", 401);
            }
        }

        var baseUrl = profile.BaseUrl ?? ProviderDefaults.BaseUrl(profile.Kind) ?? throw new ProviderException("The profile has no address.", 400);
        return new ProviderTarget(profile.Id, profile.Name, profile.Kind, baseUrl, key, profile.ApiVersion, profile.Organization, model);
    }

    /// <summary>Asks the provider for its models: the key and the address work when it answers.</summary>
    public async Task<ProfileTest> TestAsync(long id, CancellationToken ct = default)
    {
        var profile = await FindAsync(id, ct);
        if (profile is null)
        {
            return new ProfileTest(false, "The profile does not exist.", []);
        }

        var timeout = (await _config.GetAsync(ct)).RequestTimeoutSeconds;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeout, 30)));
        try
        {
            var models = await _providers.For(profile.Kind).ListModelsAsync(Target(profile, string.Empty), cts.Token);
            await MarkAsync(profile.Id, null, CancellationToken.None);
            var sample = string.Join(", ", models.Take(5));
            return new ProfileTest(true, models.Count == 0 ? "Connected." : $"Connected: {models.Count} models ({sample}{(models.Count > 5 ? ", …" : string.Empty)}).", models);
        }
        catch (ProviderException ex) when (ProviderDefaults.IsAccount(profile.Kind) && ex.StatusCode is >= 400 and < 500 and not (401 or 403 or 429))
        {
            // ChatGPT was reached and took the sign-in; only the list (which OpenAI does not document) was refused: the sign-in works, so an earlier failure
            // mark goes, and the routes use the suggestions.
            await MarkAsync(profile.Id, null, CancellationToken.None);
            return new ProfileTest(true, $"Signed in, but the account did not list its models ({ex.Message.TrimEnd('.')}). The routes suggest the models of the Codex CLI ("
                + string.Join(", ", ChatGptAccount.SuggestedModels.Take(4)) + ", …).", ChatGptAccount.SuggestedModels);
        }
        catch (ProviderException ex) when (ProviderDefaults.IsAccount(profile.Kind) && ex.StatusCode is 429 or >= 500)
        {
            // Reached, but busy or failing on a list it does not document: no pass, and no mark either (the calls may well work; they mark it if they fail).
            return new ProfileTest(false, $"Signed in, but ChatGPT did not answer the list of models ({ex.Message.TrimEnd('.')}). Try again in a while.", []);
        }
        catch (ProviderException ex)
        {
            await MarkAsync(profile.Id, ex.Message, CancellationToken.None);
            return new ProfileTest(false, ex.Message, []);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await MarkAsync(profile.Id, "No answer in time.", CancellationToken.None);
            return new ProfileTest(false, "No answer in time.", []);
        }
    }

    /// <summary>
    /// The models the route form offers for a profile (null: no such profile). The provider is asked with a short timeout and the answer kept ten minutes (a
    /// failure one); the profile is never marked by it. A ChatGPT account uses its own list (kept by the account) and falls back to
    /// <see cref="ChatGptAccount.SuggestedModels"/> when it has none, also while it is not connected yet. Azure OpenAI has no list (a route names a
    /// deployment). Only a ChatGPT account's own list has a <see cref="ProfileModels.Preferred"/> model.
    /// </summary>
    public async Task<ProfileModels?> ModelsAsync(long id, CancellationToken ct = default)
    {
        var profile = await FindAsync(id, ct);
        if (profile is null)
        {
            return null;
        }

        if (ProviderDefaults.IsAccount(profile.Kind))
        {
            var account = Account(profile);
            var status = await account.GetStatusAsync(poll: false, ct);
            IReadOnlyList<string> slugs = [];
            var error = status.Connected ? null : status.Error ?? $"The ChatGPT account is not connected yet: connect it under Profiles → {profile.Name}.";
            if (status.Connected)
            {
                var (listed, listError) = await account.ListModelsAsync(ct);
                slugs = listed.Select(m => m.Slug).ToList();
                error = listError;
            }

            // The account's own list is what this plan offers, in the backend's order: its first may be chosen by the form. The suggestions are not tried
            // with every plan, so the person chooses one.
            return slugs.Count > 0 ? new ProfileModels(slugs, false, null, slugs[0]) : new ProfileModels(ChatGptAccount.SuggestedModels, true, error);
        }

        if (profile.Kind == ProviderKind.AzureOpenAi)
        {
            // Azure's list names the base models, but a route names a deployment (a name the administrator chose): no list to choose from.
            return new ProfileModels([], false, null, null, "Azure OpenAI routes to a deployment: type the name of the deployment as Azure AI Foundry shows it under Deployments.");
        }

        var key = string.Join('|', profile.Kind, profile.BaseUrl, profile.ApiVersion, profile.Organization, profile.ApiKeyProtected);
        var now = DateTime.UtcNow;
        if (ModelCache.TryGetValue(profile.Id, out var cached) && cached.Key == key && cached.Until > now)
        {
            return new ProfileModels(cached.Models, false, cached.Error);
        }

        var timeout = Math.Min((await _config.GetAsync(ct)).RequestTimeoutSeconds, 10);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeout));
        IReadOnlyList<string> models = [];
        string? failed = null;
        try
        {
            models = (await _providers.For(profile.Kind).ListModelsAsync(Target(profile, string.Empty), cts.Token)).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (ProviderException ex)
        {
            failed = ex.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            failed = "No answer in time.";
        }

        ModelCache[profile.Id] = new CachedModels(key, now.Add(failed is null ? TimeSpan.FromMinutes(10) : TimeSpan.FromMinutes(1)), models, failed);
        return new ProfileModels(models, false, failed);
    }

    /// <summary>
    /// The models of a list that suit a virtual model of <paramref name="kind"/>: for embeddings those whose name says so, for a chat no embedding, speech or
    /// picture model. A list the rule would empty stays as it is (a local server names its models freely).
    /// </summary>
    public static IReadOnlyList<string> ForKind(IReadOnlyList<string> models, ModelKind kind)
    {
        bool Other(string m) => NotChat.Any(n => m.Contains(n, StringComparison.OrdinalIgnoreCase));
        var fitting = kind == ModelKind.Embedding
            ? models.Where(m => m.Contains("embed", StringComparison.OrdinalIgnoreCase)).ToList()
            : models.Where(m => !Other(m)).ToList();
        return fitting.Count > 0 ? fitting : models;
    }

    /// <summary>A route through the profile can answer: it is on, and a ChatGPT account has a sign-in.</summary>
    public static bool IsUsable(Profile profile) => profile.Enabled && (!ProviderDefaults.IsAccount(profile.Kind) || profile.AccountProtected is not null);

    /// <summary>The profile as the route form names it: its name, its kind, and why it would not answer (off, not connected).</summary>
    public static string Describe(Profile profile)
    {
        var state = !profile.Enabled ? ", off" : ProviderDefaults.IsAccount(profile.Kind) && profile.AccountProtected is null ? ", not connected" : string.Empty;
        return $"{profile.Name} ({ProviderDefaults.Label(profile.Kind)}{state})";
    }

    /// <summary>Remembers the result of a request or test: null for success, else the message.</summary>
    public async Task MarkAsync(long id, string? error, CancellationToken ct = default)
    {
        // A success is written at most once a minute per profile (a busy gateway would otherwise ask for the write lock with every request).
        var now = DateTime.UtcNow;
        if (error is null && LastSuccess.TryGetValue(id, out var last) && now - last < TimeSpan.FromMinutes(1))
        {
            return;
        }

        if (error is null)
        {
            LastSuccess[id] = now;
        }
        else
        {
            LastSuccess.TryRemove(id, out _);
        }

        var profile = await _db.Profiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null)
        {
            return;
        }

        if (error is null)
        {
            // Only once a minute: a busy gateway would otherwise write on every request.
            if (profile.LastOkUtc is { } ok && DateTime.UtcNow - ok < TimeSpan.FromMinutes(1) && !profile.IsFailing)
            {
                return;
            }

            profile.LastOkUtc = DateTime.UtcNow;
        }
        else
        {
            profile.LastErrorUtc = DateTime.UtcNow;
            profile.LastError = error.Length > 500 ? error[..500] : error;
        }

        await _db.SaveChangesAsync(ct);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('/');

    private sealed record CachedModels(string Key, DateTime Until, IReadOnlyList<string> Models, string? Error);
}
