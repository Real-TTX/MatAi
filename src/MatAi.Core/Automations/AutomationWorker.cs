using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Automations;

/// <summary>
/// Runs the automations: after a start it ends what was running when MatAi stopped and queues again what was queued; then it works the queue one run at a time
/// (SQLite and the servers an agent reaches are better served by one than by many) and looks at the schedule every half minute.
/// </summary>
public sealed class AutomationWorker : BackgroundService
{
    /// <summary>How often the schedule is looked at.</summary>
    public static TimeSpan TickEvery { get; set; } = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly AutomationQueue _queue;
    private readonly TimeProvider _time;
    private readonly ILogger<AutomationWorker> _logger;

    public AutomationWorker(IServiceScopeFactory scopes, AutomationQueue queue, TimeProvider time, ILogger<AutomationWorker> logger)
    {
        _scopes = scopes;
        _queue = queue;
        _time = time;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AutomationService>().RecoverAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The database may not be there yet on the very first start (the migrations run first); the queue still works.
            _logger.LogWarning(ex, "The automations could not be recovered after the start.");
        }

        await Task.WhenAll(TickAsync(stoppingToken), WorkAsync(stoppingToken));
    }

    private async Task TickAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TickEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AutomationService>().TickAsync(_time.GetUtcNow().UtcDateTime, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "The schedule of the automations failed; it is looked at again shortly.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // MatAi stops.
        }
    }

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<AutomationService>().ExecuteAsync(work, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Run {Run} of an automation failed.", work.RunId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // MatAi stops: a running run is ended at the next start (RecoverAsync).
        }
    }
}
