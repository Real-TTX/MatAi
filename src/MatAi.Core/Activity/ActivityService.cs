using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Activity;

/// <summary>The activity list: sign-ins and what administrators change (never a secret, never a prompt). Kept for <see cref="KeepDays"/> days.</summary>
public sealed class ActivityService
{
    public const int KeepDays = 90;

    private readonly MatAiDbContext _db;

    public ActivityService(MatAiDbContext db)
    {
        _db = db;
    }

    public async Task WriteAsync(ActivityKind kind, string? username = null, string? detail = null, string? ip = null, CancellationToken ct = default)
    {
        _db.Activity.Add(new ActivityEntry
        {
            Kind = kind,
            Username = Cut(username, 128),
            Detail = Cut(detail, 500),
            IpAddress = Cut(ip, 64),
        });
        await _db.SaveChangesAsync(ct);
    }

    public async Task<(List<ActivityEntry> Items, int Total)> PageAsync(ActivityKind? kind, string? search, int skip, int take, CancellationToken ct = default)
    {
        var query = _db.Activity.AsNoTracking();
        if (kind is { } k)
        {
            query = query.Where(a => a.Kind == k);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            query = query.Where(a => (a.Username != null && a.Username.ToLower().Contains(s)) || (a.Detail != null && a.Detail.ToLower().Contains(s)));
        }

        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(a => a.Id).Skip(skip).Take(take).ToListAsync(ct);
        return (items, total);
    }

    public Task<int> CountSinceAsync(DateTime sinceUtc, ActivityKind kind, CancellationToken ct = default)
        => _db.Activity.CountAsync(a => a.CreateDate >= sinceUtc && a.Kind == kind, ct);

    public Task<int> PruneAsync(CancellationToken ct = default)
    {
        var before = DateTime.UtcNow.AddDays(-KeepDays);
        return _db.Activity.IgnoreQueryFilters().Where(a => a.CreateDate < before).ExecuteDeleteAsync(ct);
    }

    private static string? Cut(string? value, int max) => value is { Length: > 0 } && value.Length > max ? value[..max] : value;
}
