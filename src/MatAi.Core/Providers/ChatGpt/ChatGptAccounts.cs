using System.Collections.Concurrent;
using MatAi.Core.Data;
using MatAi.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Providers.ChatGpt;

/// <summary>
/// Hands out the ChatGPT account of a profile (a singleton): the login state and its lock are one object per profile for the life of the process, and the
/// tokens live in <c>Profile.AccountProtected</c>, encrypted with Data Protection. The store reads and writes in a scope of its own, so a renewal in the middle
/// of a request never saves that request's changes.
/// </summary>
public sealed class ChatGptAccounts : IChatGptAccountSource
{
    /// <summary>The HTTP client of the sign-in and the backend: no timeout of its own (a call may stream long; the sign-in sets 20 s per request).</summary>
    public const string ClientName = "chatgpt";

    private readonly ConcurrentDictionary<long, ChatGptLoginState> _states = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly ChatGptEndpoints _endpoints;
    private readonly TimeProvider _time;
    private readonly ILogger<ChatGptAccounts> _logger;

    public ChatGptAccounts(IServiceScopeFactory scopes, IHttpClientFactory http, ChatGptEndpoints endpoints, TimeProvider time, ILogger<ChatGptAccounts> logger)
    {
        _scopes = scopes;
        _http = http;
        _endpoints = endpoints;
        _time = time;
        _logger = logger;
    }

    public ChatGptEndpoints Endpoints => _endpoints;

    public ChatGptAccount For(long profileId, string? profileName = null)
        => new(new ProfileStore(_scopes, profileId), () => _http.CreateClient(ClientName), _endpoints, _states.GetOrAdd(profileId, _ => new ChatGptLoginState()), _time,
            "Profiles → " + (string.IsNullOrWhiteSpace(profileName) ? "the profile" : profileName),
            message => _logger.LogInformation("Profile {Profile}: {Message}", profileId, message));

    /// <summary>Drops the login state of a profile (deleted, or no longer a ChatGPT account).</summary>
    public void Forget(long profileId) => _states.TryRemove(profileId, out _);

    /// <summary>The tokens of one profile: one encrypted column. A value that cannot be decrypted any more (the keys of the data folder changed) counts as none.</summary>
    private sealed class ProfileStore : IChatGptTokenStore
    {
        private readonly IServiceScopeFactory _scopes;
        private readonly long _id;

        public ProfileStore(IServiceScopeFactory scopes, long id)
        {
            _scopes = scopes;
            _id = id;
        }

        public async Task<string?> LoadAsync(CancellationToken ct)
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MatAiDbContext>();
            var raw = await db.Profiles.AsNoTracking().Where(p => p.Id == _id).Select(p => p.AccountProtected).FirstOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            try
            {
                return scope.ServiceProvider.GetRequiredService<ISecretProtector>().Unprotect(raw);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return null;
            }
        }

        public async Task SaveAsync(string? json, CancellationToken ct)
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MatAiDbContext>();
            var value = json is null ? null : scope.ServiceProvider.GetRequiredService<ISecretProtector>().Protect(json);
            var now = DateTime.UtcNow;

            // Never cancelled half-way: a renewed refresh token that is not written is lost (the old one is used up).
            await db.Profiles.Where(p => p.Id == _id).ExecuteUpdateAsync(s => s.SetProperty(p => p.AccountProtected, value).SetProperty(p => p.UpdateDate, now), CancellationToken.None);
        }
    }
}

/// <summary>Where the adapter finds the account of a profile (<see cref="ChatGptAccounts"/>; a test hands it one directly).</summary>
public interface IChatGptAccountSource
{
    ChatGptAccount For(long profileId, string? profileName = null);
}
