using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Providers.ChatGpt;

/// <summary>
/// Renews the sign-in of every connected ChatGPT account on its own, every ten minutes: an access token that expires within a quarter of an hour, and one that was not
/// renewed for a week (a refresh token that is used now and then stays alive), so that the first request after a quiet night does not have to wait. A sign-in the
/// server refused marks the profile as failing with the message, so the list of profiles says it.
/// </summary>
public sealed class ChatGptRefreshWorker : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopes;
    private readonly ChatGptAccounts _accounts;
    private readonly ILogger<ChatGptRefreshWorker> _logger;

    public ChatGptRefreshWorker(IServiceScopeFactory scopes, ChatGptAccounts accounts, ILogger<ChatGptRefreshWorker> logger)
    {
        _scopes = scopes;
        _accounts = accounts;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("The renewal of the ChatGPT accounts failed: {Message}", ex.Message);
                }

                await Task.Delay(Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One round: every enabled ChatGPT profile with a stored sign-in. Returns how many were refused (for the tests).</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MatAiDbContext>();
        var profiles = await db.Profiles.AsNoTracking()
            .Where(p => p.Kind == ProviderKind.ChatGpt && p.Enabled && p.AccountProtected != null)
            .Select(p => new { p.Id, p.Name })
            .ToListAsync(ct);

        var refused = 0;
        foreach (var p in profiles)
        {
            var error = await _accounts.For(p.Id, p.Name).RefreshIfDueAsync(ct);
            if (error is null)
            {
                continue;
            }

            var status = await _accounts.For(p.Id, p.Name).GetStatusAsync(poll: false, ct);
            if (status.Dead)
            {
                refused++;
                await scope.ServiceProvider.GetRequiredService<ProfileService>().MarkAsync(p.Id, error, ct);
            }
        }

        return refused;
    }
}
