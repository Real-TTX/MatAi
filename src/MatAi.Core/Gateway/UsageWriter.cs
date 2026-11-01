using System.Threading.Channels;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Gateway;

/// <summary>
/// The one writer of the usage rows and the prompt logs. Every request through the gateway writes a row; many requests at once would each wait for SQLite's write
/// lock, and Microsoft.Data.Sqlite waits for a busy database by putting a thread to sleep, so a burst of requests could starve the thread pool. Here the rows queue
/// up and one loop writes what is waiting in a single transaction; the caller still waits (asynchronously) until its row is in the database.
/// </summary>
public sealed class UsageWriter : BackgroundService
{
    private readonly Channel<(AuditableEntity Row, TaskCompletionSource Done)> _queue = Channel.CreateUnbounded<(AuditableEntity, TaskCompletionSource)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<UsageWriter> _logger;

    public UsageWriter(IServiceScopeFactory scopes, ILogger<UsageWriter> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    /// <summary>Queues a <see cref="UsageRecord"/> or a <see cref="PromptLog"/>; the task ends when it is written (or could not be, which is logged and not thrown).</summary>
    public Task WriteAsync(AuditableEntity row)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.Writer.TryWrite((row, done)))
        {
            done.TrySetResult();
        }

        return done.Task;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<(AuditableEntity Row, TaskCompletionSource Done)>();
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                await WriteWaitingAsync(batch);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping: what is still waiting is written below.
        }

        _queue.Writer.TryComplete();
        await WriteWaitingAsync(batch);
    }

    private async Task WriteWaitingAsync(List<(AuditableEntity Row, TaskCompletionSource Done)> batch)
    {
        batch.Clear();
        while (batch.Count < 200 && _queue.Reader.TryRead(out var item))
        {
            batch.Add(item);
        }

        if (batch.Count == 0)
        {
            return;
        }

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MatAiDbContext>();
            db.AddRange(batch.Select(b => (object)b.Row));
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Count} usage rows could not be written.", batch.Count);
        }
        finally
        {
            foreach (var (_, done) in batch)
            {
                done.TrySetResult();
            }
        }
    }
}
