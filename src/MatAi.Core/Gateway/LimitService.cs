using System.Globalization;
using MatAi.Core.Entities;

namespace MatAi.Core.Gateway;

/// <summary>
/// The limits of a request, on three levels: the client, the virtual model, and the pair of both (<see cref="ClientModelLimit"/>); for a public assistant its
/// budget and the limits per visitor. Every limit that applies is checked and the tightest one decides: a monthly budget that is used up answers 429
/// <c>insufficient_quota</c>, a full minute 429 <c>rate_limit_exceeded</c> with <c>Retry-After</c>. A refused request uses no budget and no rate.
/// </summary>
public sealed class LimitService
{
    private readonly RateCounter _counter;
    private readonly UsageService _usage;

    public LimitService(RateCounter counter, UsageService usage)
    {
        _counter = counter;
        _usage = usage;
    }

    /// <summary>The pair limits of a client for a virtual model, or null.</summary>
    public static ClientModelLimit? PairOf(Client? client, string model)
        => client?.ModelLimits.FirstOrDefault(l => string.Equals(l.VirtualModel, model, StringComparison.OrdinalIgnoreCase));

    /// <summary>The tightest cap of the output tokens: the virtual model's and the pair's (null: none).</summary>
    public static int? MaxOutputTokens(VirtualModel model, ClientModelLimit? pair)
        => (model.MaxOutputTokens, pair?.MaxOutputTokens) switch
        {
            (null, null) => null,
            ({ } m, null) => m,
            (null, { } p) => p,
            ({ } m, { } p) => Math.Min(m, p),
        };

    /// <summary>The rate limits of a request, the tightest first (that is the one a refusal names).</summary>
    public static IReadOnlyList<RateLimit> RateLimitsOf(GatewayCaller caller, VirtualModel model, IReadOnlyList<RateLimit>? extra = null)
    {
        var limits = new List<RateLimit>();
        var minute = TimeSpan.FromMinutes(1);
        if (caller.Client is { RequestsPerMinute: { } clientRate } client)
        {
            limits.Add(new RateLimit("client:" + client.Id, clientRate, minute, $"client '{client.ApiId}' ({clientRate} requests per minute)"));
        }

        if (PairOf(caller.Client, model.Name) is { RequestsPerMinute: { } pairRate })
        {
            limits.Add(new RateLimit($"pair:{caller.Client!.Id}:{model.Name.ToLowerInvariant()}", pairRate, minute,
                $"client '{caller.Client.ApiId}' with model '{model.Name}' ({pairRate} requests per minute)"));
        }

        if (model.RequestsPerMinute is { } modelRate)
        {
            limits.Add(new RateLimit("model:" + model.Name.ToLowerInvariant(), modelRate, minute, $"model '{model.Name}' ({modelRate} requests per minute)"));
        }

        if (extra is not null)
        {
            limits.AddRange(extra);
        }

        // Per minute first, then the longer windows; within them the smallest number first.
        return limits.OrderBy(l => l.Window).ThenBy(l => l.Limit).ToList();
    }

    /// <summary>Checks the budgets, then takes the rate; null when the request may go.</summary>
    public async Task<GatewayError?> CheckAsync(GatewayCaller caller, VirtualModel model, IReadOnlyList<RateLimit>? extra = null, CancellationToken ct = default)
    {
        var budgets = new List<(long Budget, Func<Task<long>> Used, string What)>();
        var client = caller.Client;
        if (client?.MonthlyTokenBudget is { } clientBudget)
        {
            budgets.Add((clientBudget, () => _usage.TokensThisMonthAsync(clientId: client.Id, ct: ct), $"client '{client.ApiId}'"));
        }

        if (PairOf(client, model.Name)?.MonthlyTokenBudget is { } pairBudget)
        {
            budgets.Add((pairBudget, () => _usage.TokensThisMonthAsync(clientId: client!.Id, model: model.Name, ct: ct), $"client '{client!.ApiId}' with model '{model.Name}'"));
        }

        if (model.MonthlyTokenBudget is { } modelBudget)
        {
            budgets.Add((modelBudget, () => _usage.TokensThisMonthAsync(model: model.Name, ct: ct), $"model '{model.Name}'"));
        }

        if (caller.Assistant is { } assistant)
        {
            budgets.Add((assistant.MonthlyTokenBudget, () => _usage.TokensThisMonthAsync(assistantId: assistant.Id, ct: ct), $"assistant '{assistant.Name}'"));
        }

        // The smallest budget first: when two are used up, the tighter one is named.
        foreach (var (budget, used, what) in budgets.OrderBy(b => b.Budget))
        {
            var tokens = await used();
            if (tokens >= budget)
            {
                return GatewayError.QuotaExceeded(string.Create(CultureInfo.InvariantCulture,
                    $"The monthly token budget of {what} is used up ({tokens:N0} of {budget:N0} tokens). It starts again on the first of next month."));
            }
        }

        if (!_counter.TryTake(RateLimitsOf(caller, model, extra), out var hit, out var retry))
        {
            return GatewayError.RateLimited($"Rate limit reached for {hit!.Description}. Try again in {retry} s.", retry);
        }

        return null;
    }
}
