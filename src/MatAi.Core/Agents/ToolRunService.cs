using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Agents;

/// <summary>The log of the agents' tool calls: what ran, where, for whom, who decided, with what result. Kept a year, then really deleted.</summary>
public sealed class ToolRunService
{
    public const int KeepDays = 365;

    private readonly MatAiDbContext _db;

    public ToolRunService(MatAiDbContext db)
    {
        _db = db;
    }

    /// <summary>The newest runs first, at most <paramref name="max"/>, narrowed by agent, credential and state.</summary>
    public Task<List<ToolRun>> ListAsync(long? agentId = null, long? credentialId = null, ToolRunStatus? status = null, int max = 2000, CancellationToken ct = default)
    {
        var query = _db.ToolRuns.AsNoTracking();
        if (agentId is { } a)
        {
            query = query.Where(r => r.AgentId == a);
        }

        if (credentialId is { } c)
        {
            query = query.Where(r => r.CredentialId == c);
        }

        if (status is { } s)
        {
            query = query.Where(r => r.Status == s);
        }

        return query.OrderByDescending(r => r.Id).Take(max).ToListAsync(ct);
    }

    public Task<ToolRun?> FindAsync(long id, CancellationToken ct = default)
        => _db.ToolRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);

    /// <summary>The runs of a conversation by their id (the chat draws them next to the tool results).</summary>
    public Task<Dictionary<long, ToolRun>> OfConversationAsync(long conversationId, CancellationToken ct = default)
        => _db.ToolRuns.AsNoTracking().Where(r => r.ConversationId == conversationId).ToDictionaryAsync(r => r.Id, ct);

    /// <summary>The call of a conversation that waits for its person, if any.</summary>
    public Task<ToolRun?> WaitingAsync(long conversationId, CancellationToken ct = default)
        => _db.ToolRuns.AsNoTracking().Where(r => r.ConversationId == conversationId && r.Status == ToolRunStatus.Waiting).OrderBy(r => r.Id).FirstOrDefaultAsync(ct);

    /// <summary>How many calls wait for a person, for the menu.</summary>
    public Task<int> WaitingCountAsync(long userId, CancellationToken ct = default)
        => _db.ToolRuns.CountAsync(r => r.UserId == userId && r.Status == ToolRunStatus.Waiting, ct);

    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        var before = DateTime.UtcNow.AddDays(-KeepDays);
        return await _db.ToolRuns.Where(r => r.CreateDate < before).ExecuteDeleteAsync(ct);
    }
}
