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
/// The provider connections. A key is encrypted with Data Protection when it is saved and decrypted only for a request (<see cref="Target"/>); it is never shown
/// again and never written to a log. A test asks the provider for its models.
/// </summary>
public sealed class ProfileService
{
    /// <summary>When a success of each profile was last written (in memory).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> LastSuccess = new();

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
}
