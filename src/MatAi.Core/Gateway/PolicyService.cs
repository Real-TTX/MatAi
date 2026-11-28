using System.Text.RegularExpressions;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Gateway;

/// <summary>What the form of a routing policy sends.</summary>
public sealed record PolicyInput(string Name, bool Enabled, string? ClientApiId, string? Tag, string? RequestedModel, PolicyAction Action, string? TargetModel, string? Note);

/// <summary>The policy that decided a request, and where it sent it (null: refused).</summary>
public sealed record PolicyDecision(RoutingPolicy Policy, string? TargetModel)
{
    public bool Denied => Policy.Action == PolicyAction.Deny;
}

/// <summary>
/// The policy-based routing: an ordered list of rules (<see cref="RoutingPolicy"/>) that sends a request to another virtual model, or refuses it, by the app that
/// calls, a tag of the request or of the app, and the virtual model it asks for. The first enabled policy that matches decides (<see cref="Decide"/>, pure, so the
/// gateway and the tests share it). The fallbacks are not a policy: they are the routes of the virtual model the request ends up at.
/// </summary>
public sealed partial class PolicyService
{
    /// <summary>The header with the tags of a request.</summary>
    public const string TagsHeader = "X-MatAi-Tags";

    private readonly MatAiDbContext _db;

    public PolicyService(MatAiDbContext db)
    {
        _db = db;
    }

    /// <summary>A tag: small letters, digits, <c>.</c>, <c>_</c> and <c>-</c>.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    private static partial Regex TagRegex();

    public static bool IsValidTag(string? tag) => tag is not null && TagRegex().IsMatch(tag);

    /// <summary>
    /// Tags from a header or a field (separated by commas, semicolons or spaces), in small letters; what is not a valid tag is left out, each once, at most 16.
    /// </summary>
    public static IReadOnlyList<string> ParseTags(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? []
            : text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(t => t.ToLowerInvariant()).Where(IsValidTag).Distinct().Take(16).ToList();

    /// <summary>The tags as one line for a field (separated by spaces), cleaned like <see cref="ParseTags"/>; null when there is none.</summary>
    public static string? NormalizeTags(string? text)
        => ParseTags(text) is { Count: > 0 } tags ? string.Join(' ', tags) : null;

    /// <summary>
    /// The first enabled policy that matches the request, in <see cref="RoutingPolicy.Position"/> order: every condition it has holds (the app by its id, the tag among the
    /// tags of the request and of the app, the virtual model by its name, ignoring case). Null: none matches, and the request keeps its virtual model.
    /// </summary>
    public static PolicyDecision? Decide(IEnumerable<RoutingPolicy> policies, string? clientApiId, IReadOnlyCollection<string> tags, string requestedModel)
    {
        foreach (var policy in policies.Where(p => p.Enabled).OrderBy(p => p.Position).ThenBy(p => p.Id))
        {
            if (policy.ClientApiId is { Length: > 0 } client && !string.Equals(client, clientApiId, StringComparison.Ordinal))
            {
                continue;
            }

            if (policy.Tag is { Length: > 0 } tag && !tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            if (policy.RequestedModel is { Length: > 0 } model && !string.Equals(model, requestedModel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return new PolicyDecision(policy, policy.Action == PolicyAction.Route ? policy.TargetModel : null);
        }

        return null;
    }

    public Task<List<RoutingPolicy>> ListAsync(CancellationToken ct = default)
        => _db.RoutingPolicies.AsNoTracking().OrderBy(p => p.Position).ThenBy(p => p.Id).ToListAsync(ct);

    public Task<int> CountAsync(CancellationToken ct = default) => _db.RoutingPolicies.CountAsync(ct);

    public Task<RoutingPolicy?> FindAsync(long id, CancellationToken ct = default) => _db.RoutingPolicies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct);

    public static Dictionary<string, string> Validate(PolicyInput input)
    {
        var errors = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 100)
        {
            errors["Name"] = "Enter a name of 1 to 100 characters.";
        }

        if (!string.IsNullOrWhiteSpace(input.ClientApiId) && !ClientService.IsValidId(input.ClientApiId.Trim()))
        {
            errors["ClientApiId"] = "Choose a client.";
        }

        if (!string.IsNullOrWhiteSpace(input.Tag) && !IsValidTag(input.Tag.Trim().ToLowerInvariant()))
        {
            errors["Tag"] = "A tag uses small letters, digits and . _ - (up to 64).";
        }

        if (!string.IsNullOrWhiteSpace(input.RequestedModel) && !ModelNames.IsValid(input.RequestedModel.Trim()))
        {
            errors["RequestedModel"] = "Choose a virtual model.";
        }

        if (input.Action == PolicyAction.Route)
        {
            if (string.IsNullOrWhiteSpace(input.TargetModel) || !ModelNames.IsValid(input.TargetModel.Trim()))
            {
                errors["TargetModel"] = "Choose the virtual model the requests go to.";
            }
            else if (string.Equals(input.TargetModel.Trim(), input.RequestedModel?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                errors["TargetModel"] = "The requests already ask for this model; choose another one.";
            }
        }

        if (input.Note is { Length: > 500 })
        {
            errors["Note"] = "Keep the note under 500 characters.";
        }

        return errors;
    }

    /// <summary>Creates (<paramref name="id"/> null, at the end of the list) or changes a policy; the errors per field otherwise.</summary>
    public async Task<(RoutingPolicy? Policy, IReadOnlyDictionary<string, string> Errors)> SaveAsync(long? id, PolicyInput input, CancellationToken ct = default)
    {
        var errors = Validate(input);
        if (errors.Count == 0 && input.Action == PolicyAction.Route && !await _db.VirtualModels.AnyAsync(m => m.Name == input.TargetModel!.Trim(), ct))
        {
            errors["TargetModel"] = "There is no virtual model of this name.";
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        RoutingPolicy? policy;
        if (id is { } existing)
        {
            policy = await _db.RoutingPolicies.FirstOrDefaultAsync(p => p.Id == existing, ct);
            if (policy is null)
            {
                return (null, new Dictionary<string, string> { [string.Empty] = "The policy does not exist." });
            }
        }
        else
        {
            var last = await _db.RoutingPolicies.MaxAsync(p => (int?)p.Position, ct) ?? 0;
            policy = new RoutingPolicy { Position = last + 1 };
            _db.RoutingPolicies.Add(policy);
        }

        policy.Name = input.Name.Trim();
        policy.Enabled = input.Enabled;
        policy.ClientApiId = Clean(input.ClientApiId);
        policy.Tag = Clean(input.Tag)?.ToLowerInvariant();
        policy.RequestedModel = Clean(input.RequestedModel);
        policy.Action = input.Action;
        policy.TargetModel = input.Action == PolicyAction.Route ? Clean(input.TargetModel) : null;
        policy.Note = Clean(input.Note);
        await _db.SaveChangesAsync(ct);
        return (policy, errors);
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        if (await _db.RoutingPolicies.FirstOrDefaultAsync(p => p.Id == id, ct) is { } policy)
        {
            _db.RoutingPolicies.Remove(policy);
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Moves a policy one place up (<paramref name="up"/>) or down; the positions are numbered 1, 2, 3, ... again.</summary>
    public async Task MoveAsync(long id, bool up, CancellationToken ct = default)
    {
        var all = await _db.RoutingPolicies.OrderBy(p => p.Position).ThenBy(p => p.Id).ToListAsync(ct);
        var index = all.FindIndex(p => p.Id == id);
        var other = up ? index - 1 : index + 1;
        if (index < 0 || other < 0 || other >= all.Count)
        {
            return;
        }

        (all[index], all[other]) = (all[other], all[index]);
        for (var i = 0; i < all.Count; i++)
        {
            all[i].Position = i + 1;
        }

        await _db.SaveChangesAsync(ct);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
