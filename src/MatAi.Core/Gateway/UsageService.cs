using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Gateway;

/// <summary>A row of a usage table: what it is about, the requests, the tokens, the cost and how many ended in an error or a limit.</summary>
public sealed record UsageRow(string Key, string Label, int Requests, long InputTokens, long OutputTokens, long CostMicros, int Failed, int Limited, double AverageLatencyMs)
{
    public long TotalTokens => InputTokens + OutputTokens;
}

/// <summary>The figures of the start page and the platform tiles.</summary>
public sealed record UsageSummary(int Requests24h, int Failed24h, long TokensThisMonth, long CostThisMonthMicros);

/// <summary>
/// The usage of the gateway: one row per request (never the content), the sums the budgets need, the tables of the usage pages (per client, per virtual model,
/// per day) and the price table that turns tokens into a cost estimate.
/// </summary>
public sealed class UsageService
{
    private readonly MatAiDbContext _db;
    private readonly TimeProvider _clock;
    private readonly UsageWriter _writer;

    public UsageService(MatAiDbContext db, TimeProvider clock, UsageWriter writer)
    {
        _db = db;
        _clock = clock;
        _writer = writer;
    }

    /// <summary>The first moment of the current calendar month (UTC).</summary>
    public DateTime MonthStart()
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        return new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>Writes a row of usage through the one writer (<see cref="UsageWriter"/>), also when the caller went away: the tokens were used.</summary>
    public Task RecordAsync(UsageRecord record)
    {
        record.Error = record.Error is { Length: > 500 } error ? error[..500] : record.Error;
        return _writer.WriteAsync(record);
    }

    /// <summary>The tokens (in + out) used this month by what the filters name (all null: everything).</summary>
    public async Task<long> TokensThisMonthAsync(long? clientId = null, string? model = null, long? assistantId = null, CancellationToken ct = default)
    {
        var start = MonthStart();
        var query = _db.Usage.Where(u => u.CreateDate >= start);
        if (clientId is { } c)
        {
            query = query.Where(u => u.ClientId == c);
        }

        if (model is not null)
        {
            query = query.Where(u => u.VirtualModel == model);
        }

        if (assistantId is { } a)
        {
            query = query.Where(u => u.AssistantId == a);
        }

        return await query.SumAsync(u => (long)u.InputTokens + u.OutputTokens, ct);
    }

    /// <summary>The tokens of this month per client (the list of clients and the engine API).</summary>
    public async Task<Dictionary<long, long>> TokensThisMonthByClientAsync(CancellationToken ct = default)
    {
        var start = MonthStart();
        return await _db.Usage.Where(u => u.CreateDate >= start && u.ClientId != null)
            .GroupBy(u => u.ClientId!.Value)
            .Select(g => new { g.Key, Tokens = g.Sum(u => (long)u.InputTokens + u.OutputTokens) })
            .ToDictionaryAsync(x => x.Key, x => x.Tokens, ct);
    }

    public async Task<UsageSummary> SummaryAsync(CancellationToken ct = default)
    {
        var day = _clock.GetUtcNow().UtcDateTime.AddDays(-1);
        var start = MonthStart();
        var requests = await _db.Usage.CountAsync(u => u.CreateDate >= day, ct);
        var failed = await _db.Usage.CountAsync(u => u.CreateDate >= day && u.Status == UsageStatus.Failed, ct);
        var month = _db.Usage.Where(u => u.CreateDate >= start);
        var tokens = await month.SumAsync(u => (long)u.InputTokens + u.OutputTokens, ct);
        var cost = await month.SumAsync(u => u.CostMicros, ct);
        return new UsageSummary(requests, failed, tokens, cost);
    }

    /// <summary>The usage of a period grouped by <paramref name="by"/> (<c>client</c>, <c>model</c>, <c>day</c> or <c>source</c>), the biggest first (days in order).</summary>
    public async Task<IReadOnlyList<UsageRow>> ReportAsync(string by, DateTime fromUtc, DateTime toUtc, long? clientId = null, string? model = null, CancellationToken ct = default)
    {
        var query = _db.Usage.AsNoTracking().Where(u => u.CreateDate >= fromUtc && u.CreateDate < toUtc);
        if (clientId is { } c)
        {
            query = query.Where(u => u.ClientId == c);
        }

        if (!string.IsNullOrEmpty(model))
        {
            query = query.Where(u => u.VirtualModel == model);
        }

        // SQLite and EF Core group well enough for this size; the rows are summed here.
        var rows = await query.Select(u => new
        {
            u.ClientId,
            u.AssistantId,
            u.AgentId,
            u.Source,
            u.VirtualModel,
            Day = u.CreateDate.Date,
            u.InputTokens,
            u.OutputTokens,
            u.CostMicros,
            u.Status,
            u.LatencyMs,
        }).ToListAsync(ct);

        var clients = await _db.Clients.IgnoreQueryFilters().AsNoTracking().Select(x => new { x.Id, x.DisplayName }).ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct);
        var assistants = await _db.Assistants.IgnoreQueryFilters().AsNoTracking().Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        var agents = await _db.Agents.IgnoreQueryFilters().AsNoTracking().Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);

        string KeyOf(UsageSource source, long? client, long? assistant, long? agent) => source switch
        {
            UsageSource.Api => "client:" + client,
            UsageSource.Chat => "chat",
            UsageSource.Agent => "agent:" + agent,
            _ => "assistant:" + assistant,
        };

        string LabelOf(UsageSource source, long? client, long? assistant, long? agent) => source switch
        {
            UsageSource.Api => client is { } id && clients.TryGetValue(id, out var n) ? n : "(deleted client)",
            UsageSource.Chat => "Chat (people)",
            UsageSource.Agent => agent is { } g && agents.TryGetValue(g, out var name) ? "Agent: " + name : "(deleted agent)",
            _ => assistant is { } id && assistants.TryGetValue(id, out var a) ? "Assistant: " + a : "(deleted assistant)",
        };

        var grouped = by switch
        {
            "model" => rows.GroupBy(r => (Key: r.VirtualModel, Label: r.VirtualModel)),
            "day" => rows.GroupBy(r => (Key: r.Day.ToString("yyyy-MM-dd"), Label: r.Day.ToString("yyyy-MM-dd"))),
            _ => rows.GroupBy(r => (Key: KeyOf(r.Source, r.ClientId, r.AssistantId, r.AgentId), Label: LabelOf(r.Source, r.ClientId, r.AssistantId, r.AgentId))),
        };

        var result = grouped.Select(g => new UsageRow(
            g.Key.Key,
            g.Key.Label,
            g.Count(),
            g.Sum(r => (long)r.InputTokens),
            g.Sum(r => (long)r.OutputTokens),
            g.Sum(r => r.CostMicros),
            g.Count(r => r.Status == UsageStatus.Failed),
            g.Count(r => r.Status == UsageStatus.Limited),
            g.Average(r => (double)r.LatencyMs)));

        return by == "day" ? result.OrderBy(r => r.Key).ToList() : result.OrderByDescending(r => r.TotalTokens).ThenByDescending(r => r.Requests).ToList();
    }

    /// <summary>The latest requests (the activity of the gateway), newest first.</summary>
    public Task<List<UsageRecord>> RecentAsync(int take, long? clientId = null, CancellationToken ct = default)
    {
        var query = _db.Usage.AsNoTracking();
        if (clientId is { } c)
        {
            query = query.Where(u => u.ClientId == c);
        }

        return query.OrderByDescending(u => u.Id).Take(take).ToListAsync(ct);
    }

    /// <summary>Deletes the rows older than <paramref name="months"/> months.</summary>
    public Task<int> PruneAsync(int months, CancellationToken ct = default)
    {
        var before = MonthStart().AddMonths(-Math.Max(1, months) + 1);
        return _db.Usage.Where(u => u.CreateDate < before).ExecuteDeleteAsync(ct);
    }

    // ------------------------------------------------------------------ prices

    public Task<List<Price>> PricesAsync(CancellationToken ct = default) => _db.Prices.AsNoTracking().OrderBy(p => p.Model).ToListAsync(ct);

    /// <summary>The cost estimate in millionths of a dollar: the exact model, else the longest prefix ending in <c>*</c>; 0 without a price.</summary>
    public static long Cost(IReadOnlyList<Price> prices, string? model, int input, int output)
    {
        var price = PriceOf(prices, model);
        return price is null ? 0 : (long)Math.Round(input * price.InputPerMillion + output * price.OutputPerMillion);
    }

    /// <summary>The price that applies to a model: the exact name, else the longest prefix ending in <c>*</c>; null when none does.</summary>
    public static Price? PriceOf(IReadOnlyList<Price> prices, string? model)
    {
        if (string.IsNullOrEmpty(model))
        {
            return null;
        }

        return prices.FirstOrDefault(p => string.Equals(p.Model, model, StringComparison.OrdinalIgnoreCase))
               ?? prices.Where(p => p.Model.EndsWith('*') && model.StartsWith(p.Model[..^1], StringComparison.OrdinalIgnoreCase))
                   .OrderByDescending(p => p.Model.Length).FirstOrDefault();
    }

    public async Task<long> CostAsync(string? model, int input, int output, CancellationToken ct = default)
        => Cost(await PricesAsync(ct), model, input, output);

    public async Task<string?> SavePriceAsync(long? id, string model, decimal input, decimal output, CancellationToken ct = default)
    {
        model = model.Trim();
        if (model.Length is 0 or > 200)
        {
            return "Enter the model (an exact name, or a prefix that ends in *).";
        }

        if (input < 0 || output < 0 || input > 10000 || output > 10000)
        {
            return "Enter prices from 0 to 10000 dollars per million tokens.";
        }

        if (await _db.Prices.AnyAsync(p => p.Model.ToLower() == model.ToLower() && p.Id != id, ct))
        {
            return "There is a price for this model already.";
        }

        var price = id is null ? new Price() : await _db.Prices.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (price is null)
        {
            return "The price does not exist.";
        }

        price.Model = model;
        price.InputPerMillion = input;
        price.OutputPerMillion = output;
        if (id is null)
        {
            _db.Prices.Add(price);
        }

        await _db.SaveChangesAsync(ct);
        return null;
    }

    public async Task DeletePriceAsync(long id, CancellationToken ct = default)
    {
        var price = await _db.Prices.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (price is not null)
        {
            _db.Prices.Remove(price);
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// A few prices of common models to start with (dollars per million tokens, as the providers listed them in 2025). They are examples: the administrator
    /// keeps the table up to date. Only on a fresh database.
    /// </summary>
    public async Task SeedPricesAsync(CancellationToken ct = default)
    {
        if (await _db.Prices.IgnoreQueryFilters().AnyAsync(ct))
        {
            return;
        }

        (string Model, decimal In, decimal Out)[] seed =
        [
            ("gpt-4o-mini*", 0.15m, 0.60m),
            ("gpt-4o*", 2.50m, 10.00m),
            ("gpt-4.1-mini*", 0.40m, 1.60m),
            ("gpt-4.1*", 2.00m, 8.00m),
            ("text-embedding-3-small", 0.02m, 0m),
            ("text-embedding-3-large", 0.13m, 0m),
            ("claude-3-5-haiku*", 0.80m, 4.00m),
            ("claude-sonnet-4*", 3.00m, 15.00m),
            ("gemini-2.5-flash*", 0.30m, 2.50m),
            ("gemini-2.5-pro*", 1.25m, 10.00m),
            ("mistral-small*", 0.10m, 0.30m),
            ("mistral-large*", 2.00m, 6.00m),
        ];
        foreach (var (model, input, output) in seed)
        {
            _db.Prices.Add(new Price { Model = model, InputPerMillion = input, OutputPerMillion = output });
        }

        await _db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------------ prompt logs

    public Task WritePromptAsync(long? clientId, string model, string request, string? response)
        => _writer.WriteAsync(new PromptLog
        {
            ClientId = clientId,
            VirtualModel = model,
            Request = request.Length > 65536 ? request[..65536] : request,
            Response = response is { Length: > 65536 } ? response[..65536] : response,
        });

    public async Task<(List<PromptLog> Items, int Total)> PromptsAsync(long? clientId, int skip, int take, CancellationToken ct = default)
    {
        var query = _db.PromptLogs.AsNoTracking();
        if (clientId is { } c)
        {
            query = query.Where(p => p.ClientId == c);
        }

        return (await query.OrderByDescending(p => p.Id).Skip(skip).Take(take).ToListAsync(ct), await query.CountAsync(ct));
    }

    public Task<PromptLog?> PromptAsync(long id, CancellationToken ct = default) => _db.PromptLogs.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public Task<int> PrunePromptsAsync(int days, CancellationToken ct = default)
    {
        var before = _clock.GetUtcNow().UtcDateTime.AddDays(-Math.Max(1, days));
        return _db.PromptLogs.Where(p => p.CreateDate < before).ExecuteDeleteAsync(ct);
    }

    /// <summary>Deletes every kept prompt (the button of the settings).</summary>
    public Task<int> DeleteAllPromptsAsync(CancellationToken ct = default) => _db.PromptLogs.ExecuteDeleteAsync(ct);
}
