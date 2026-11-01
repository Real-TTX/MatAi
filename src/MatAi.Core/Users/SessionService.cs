using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Users;

/// <summary>A person whose sessions a back-channel logout of MatIdentity ended.</summary>
public sealed record EndedSessions(long UserId, string Username, int Count);

/// <summary>
/// The sign-in sessions in SQLite: they survive a restart of the container (the cookie only carries the token). A session ends after
/// <see cref="SystemConfig.SessionLifetimeDays"/> without activity, at the sign-out, or when MatIdentity says so (back-channel logout).
/// </summary>
public sealed class SessionService
{
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(5);

    private readonly MatAiDbContext _db;
    private readonly SystemConfigService _config;

    public SessionService(MatAiDbContext db, SystemConfigService config)
    {
        _db = db;
        _config = config;
    }

    public async Task<UserSession> CreateAsync(long userId, string? userAgent, string? ipAddress, string? idToken = null, string? identitySessionId = null, CancellationToken ct = default)
    {
        var days = (await _config.GetAsync(ct)).SessionLifetimeDays;
        var session = new UserSession
        {
            Token = Guid.NewGuid().ToString("N"),
            UserId = userId,
            ExpiresAt = DateTime.UtcNow.AddDays(Math.Max(1, days)),
            LastSeenAt = DateTime.UtcNow,
            UserAgent = Truncate(userAgent, 512),
            IpAddress = Truncate(ipAddress, 64),
            IdToken = idToken is { Length: <= 8000 } ? idToken : null,
            IdentitySessionId = Truncate(identitySessionId, 256),
        };

        _db.UserSessions.Add(session);
        await _db.SaveChangesAsync(ct);
        return session;
    }

    /// <summary>The session (with its user) when the token is valid, else null; slides the expiry with activity.</summary>
    public async Task<UserSession?> ValidateAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var session = await _db.UserSessions.Include(s => s.User).FirstOrDefaultAsync(s => s.Token == token, ct);
        if (session is null || session.ExpiresAt <= DateTime.UtcNow || session.User is null || !session.User.IsActive)
        {
            return null;
        }

        if (DateTime.UtcNow - session.LastSeenAt > TouchInterval)
        {
            var days = (await _config.GetAsync(ct)).SessionLifetimeDays;
            session.LastSeenAt = DateTime.UtcNow;
            session.ExpiresAt = DateTime.UtcNow.AddDays(Math.Max(1, days));
            await _db.SaveChangesAsync(ct);
        }

        return session;
    }

    public Task<UserSession?> FindAsync(string token, CancellationToken ct = default)
        => _db.UserSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Token == token, ct);

    public async Task InvalidateAsync(string? token, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(token))
        {
            await _db.UserSessions.Where(s => s.Token == token).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>Ends every session of a person except <paramref name="exceptToken"/> (a new password, a disabled account).</summary>
    public Task<int> InvalidateAllAsync(long userId, string? exceptToken = null, CancellationToken ct = default)
        => _db.UserSessions.Where(s => s.UserId == userId && s.Token != exceptToken).ExecuteDeleteAsync(ct);

    /// <summary>
    /// The back-channel logout of MatIdentity: with a <c>sid</c> the sessions that started with it, else every session of the person with the subject.
    /// Unknown subject or sid: nothing.
    /// </summary>
    public async Task<IReadOnlyList<EndedSessions>> EndIdentitySessionsAsync(string? subject, string? sessionId, CancellationToken ct = default)
    {
        var query = _db.UserSessions.Include(s => s.User).AsQueryable();
        if (!string.IsNullOrEmpty(sessionId))
        {
            query = query.Where(s => s.IdentitySessionId == sessionId);
            if (!string.IsNullOrEmpty(subject))
            {
                query = query.Where(s => s.User!.ExternalSubject == subject);
            }
        }
        else if (!string.IsNullOrEmpty(subject))
        {
            query = query.Where(s => s.User!.ExternalSubject == subject);
        }
        else
        {
            return [];
        }

        var sessions = await query.ToListAsync(ct);
        if (sessions.Count == 0)
        {
            return [];
        }

        _db.UserSessions.RemoveRange(sessions);
        await _db.SaveChangesAsync(ct);
        return sessions.GroupBy(s => s.UserId).Select(g => new EndedSessions(g.Key, g.First().User?.Username ?? "?", g.Count())).ToList();
    }

    public Task<List<UserSession>> ListActiveAsync(long userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return _db.UserSessions.AsNoTracking().Where(s => s.UserId == userId && s.ExpiresAt > now).OrderByDescending(s => s.LastSeenAt).ToListAsync(ct);
    }

    /// <summary>Deletes the sessions that have expired.</summary>
    public Task<int> PruneAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return _db.UserSessions.Where(s => s.ExpiresAt <= now).ExecuteDeleteAsync(ct);
    }

    private static string? Truncate(string? value, int maxLength)
        => value is { Length: > 0 } && value.Length > maxLength ? value[..maxLength] : value;
}
