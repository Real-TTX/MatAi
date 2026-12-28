using MatAi.Core.Activity;
using MatAi.Core.Assistants;
using MatAi.Core.Configuration;
using MatAi.Core.Gateway;
using MatAi.Core.Users;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Maintenance;

/// <summary>
/// Once an hour: deletes what is kept only for a time (prompt logs after their days, transcripts after their assistant's days, usage after its months,
/// expired sessions, the activity after 90 days, uploads nobody sent after a day). Privacy depends on it, so it also runs right after the start.
/// </summary>
public sealed class MaintenanceWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<MaintenanceWorker> _logger;

    public MaintenanceWorker(IServiceScopeFactory scopes, ILogger<MaintenanceWorker> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await RunOnceAsync(_scopes, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "The cleanup failed; it runs again in an hour.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One round of the cleanup (also for the tests).</summary>
    public static async Task RunOnceAsync(IServiceScopeFactory scopes, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var provider = scope.ServiceProvider;
        var config = await provider.GetRequiredService<SystemConfigService>().GetAsync(ct);
        var usage = provider.GetRequiredService<UsageService>();
        await usage.PrunePromptsAsync(config.PromptLogDays, ct);
        await usage.PruneAsync(config.UsageRetentionMonths, ct);
        await provider.GetRequiredService<AssistantService>().PruneTranscriptsAsync(ct);
        await provider.GetRequiredService<SessionService>().PruneAsync(ct);
        await provider.GetRequiredService<ActivityService>().PruneAsync(ct);
        await provider.GetRequiredService<MatAi.Core.Agents.ToolRunService>().PruneAsync(ct);
        await provider.GetRequiredService<MatAi.Core.Automations.AutomationService>().PruneAsync(ct);
        await provider.GetRequiredService<MatAi.Core.Files.ChatFileService>().PruneAsync(DateTime.UtcNow, ct);
    }
}
