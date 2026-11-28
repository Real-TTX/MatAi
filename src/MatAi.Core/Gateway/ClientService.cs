using System.Text.RegularExpressions;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Gateway;

/// <summary>What the form of a client sends. <see cref="AllowedModels"/> null: every virtual model.</summary>
public sealed record ClientInput(string ApiId, string DisplayName, IReadOnlyList<string>? AllowedModels, long? MonthlyTokenBudget, int? RequestsPerMinute, bool Enabled, bool LogPrompts, string? Instructions = null, string? Tags = null);

/// <summary>A binding of <c>ai.openai</c> as the client sees it: the client, its key (only when it was made now) and whether it was created.</summary>
public sealed record ClientBinding(Client Client, string? Key, bool Created);

/// <summary>The limits of one client for one virtual model.</summary>
public sealed record PairLimitInput(string VirtualModel, long? MonthlyTokenBudget, int? RequestsPerMinute, int? MaxOutputTokens);

/// <summary>The answer of the engine API's upsert: the status, the client, the key (only when it was made now) and whether it was created.</summary>
public sealed record ClientUpsert(int Status, Client? Client, string? Key, bool Created, string? Error);

/// <summary>
/// The clients (the apps that call the API): their keys (shown once, stored as a hash), which virtual models they may use, their limits and the limits per pair.
/// Shared by the pages and the engine API of MatOS, so a rule is checked in one place.
/// </summary>
public sealed partial class ClientService
{
    /// <summary>When each client was last written as used (in memory: one write a minute per client).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> LastTouched = new();

    private readonly MatAiDbContext _db;

    public ClientService(MatAiDbContext db)
    {
        _db = db;
    }

    [GeneratedRegex("^[a-z0-9-]{2,64}$")]
    private static partial Regex IdRegex();

    public static bool IsValidId(string? id) => id is not null && IdRegex().IsMatch(id);

    public Task<List<Client>> ListAsync(CancellationToken ct = default) => _db.Clients.AsNoTracking().Include(c => c.ModelLimits).OrderBy(c => c.DisplayName).ToListAsync(ct);

    public Task<int> CountAsync(CancellationToken ct = default) => _db.Clients.CountAsync(ct);

    public Task<Client?> FindAsync(long id, CancellationToken ct = default)
        => _db.Clients.AsNoTracking().Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.Id == id, ct);

    public Task<Client?> FindByApiIdAsync(string apiId, CancellationToken ct = default)
        => _db.Clients.AsNoTracking().Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.ApiId == apiId, ct);

    /// <summary>The enabled client of a key, or null (the key is compared by its hash).</summary>
    public Task<Client?> FindByKeyAsync(string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(ClientKeys.Prefix, StringComparison.Ordinal) || key.Length > 100)
        {
            return Task.FromResult<Client?>(null);
        }

        var hash = ClientKeys.Hash(key.Trim());
        return _db.Clients.AsNoTracking().Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.KeyHash == hash && c.Enabled, ct);
    }

    public static Dictionary<string, string> Validate(ClientInput input)
    {
        var errors = new Dictionary<string, string>();
        if (!IsValidId(input.ApiId))
        {
            errors["ApiId"] = "Use 2 to 64 small letters, digits and -.";
        }

        if (string.IsNullOrWhiteSpace(input.DisplayName) || input.DisplayName.Trim().Length > 200)
        {
            errors["DisplayName"] = "Enter a name of 1 to 200 characters.";
        }

        if (input.AllowedModels?.Any(m => !ModelNames.IsValid(m)) == true)
        {
            errors["AllowedModels"] = "A virtual model name uses letters, digits and . _ : -.";
        }

        if (input.MonthlyTokenBudget is < 0)
        {
            errors["MonthlyTokenBudget"] = "Enter 0 or more, or leave it empty for no limit.";
        }

        if (input.RequestsPerMinute is <= 0)
        {
            errors["RequestsPerMinute"] = "Enter a number above 0, or leave it empty for no limit.";
        }

        if (input.Instructions is { Length: > Configuration.SystemConfigService.MaxInstructions })
        {
            errors["Instructions"] = $"Keep the instructions under {Configuration.SystemConfigService.MaxInstructions} characters.";
        }

        if (!string.IsNullOrWhiteSpace(input.Tags)
            && PolicyService.ParseTags(input.Tags).Count != input.Tags.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            errors["Tags"] = "A tag uses small letters, digits and . _ - (up to 64), at most 16 tags.";
        }

        return errors;
    }

    /// <summary>Creates a client and its key; the key is in the answer only.</summary>
    public async Task<(Client? Client, string? Key, IReadOnlyDictionary<string, string> Errors)> CreateAsync(ClientInput input, string? managedBy = null, CancellationToken ct = default)
    {
        var errors = Validate(input);
        if (errors.Count == 0 && await _db.Clients.AnyAsync(c => c.ApiId == input.ApiId, ct))
        {
            errors["ApiId"] = "Another client has this id.";
        }

        if (errors.Count > 0)
        {
            return (null, null, errors);
        }

        var key = ClientKeys.New();
        var client = new Client { ApiId = input.ApiId, ManagedBy = managedBy, KeyHash = ClientKeys.Hash(key), KeyHint = ClientKeys.Hint(key) };
        Apply(client, input);
        _db.Clients.Add(client);
        await _db.SaveChangesAsync(ct);
        return (client, key, errors);
    }

    public async Task<IReadOnlyDictionary<string, string>> UpdateAsync(long id, ClientInput input, CancellationToken ct = default)
    {
        var errors = Validate(input);
        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (client is null)
        {
            return new Dictionary<string, string> { [string.Empty] = "The client does not exist." };
        }

        if (errors.Count == 0 && input.ApiId != client.ApiId && await _db.Clients.AnyAsync(c => c.ApiId == input.ApiId, ct))
        {
            errors["ApiId"] = "Another client has this id.";
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        client.ApiId = input.ApiId;
        Apply(client, input);
        await _db.SaveChangesAsync(ct);
        return errors;
    }

    /// <summary>A new key for the client; the old one stops working at once.</summary>
    public async Task<string?> RenewKeyAsync(long id, CancellationToken ct = default)
    {
        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (client is null)
        {
            return null;
        }

        var key = ClientKeys.New();
        client.KeyHash = ClientKeys.Hash(key);
        client.KeyHint = ClientKeys.Hint(key);
        await _db.SaveChangesAsync(ct);
        return key;
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var client = await _db.Clients.Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.Id == id, ct);
        if (client is not null)
        {
            _db.ClientModelLimits.RemoveRange(client.ModelLimits);
            _db.Clients.Remove(client);
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>Replaces the limits per virtual model of a client (an empty row is left out).</summary>
    public async Task<IReadOnlyDictionary<string, string>> SetPairLimitsAsync(long id, IReadOnlyList<PairLimitInput> limits, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        var client = await _db.Clients.Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.Id == id, ct);
        if (client is null)
        {
            errors[string.Empty] = "The client does not exist.";
            return errors;
        }

        var rows = limits.Where(l => !string.IsNullOrWhiteSpace(l.VirtualModel) && (l.MonthlyTokenBudget is not null || l.RequestsPerMinute is not null || l.MaxOutputTokens is not null)).ToList();
        if (rows.Any(l => !ModelNames.IsValid(l.VirtualModel.Trim())))
        {
            errors["Limits"] = "Choose a virtual model for every row.";
        }

        if (rows.GroupBy(l => l.VirtualModel.Trim().ToLowerInvariant()).Any(g => g.Count() > 1))
        {
            errors["Limits"] = "A virtual model may have one row only.";
        }

        if (rows.Any(l => l.MonthlyTokenBudget is < 0 || l.RequestsPerMinute is <= 0 || l.MaxOutputTokens is <= 0))
        {
            errors["Limits"] = "Enter numbers above 0, or leave a field empty for no limit.";
        }

        if (errors.Count > 0)
        {
            return errors;
        }

        _db.ClientModelLimits.RemoveRange(client.ModelLimits);
        await _db.SaveChangesAsync(ct);
        foreach (var row in rows)
        {
            _db.ClientModelLimits.Add(new ClientModelLimit
            {
                ClientId = client.Id,
                VirtualModel = row.VirtualModel.Trim(),
                MonthlyTokenBudget = row.MonthlyTokenBudget,
                RequestsPerMinute = row.RequestsPerMinute,
                MaxOutputTokens = row.MaxOutputTokens,
            });
        }

        await _db.SaveChangesAsync(ct);
        return errors;
    }

    /// <summary>Remembers when the client last called (at most once a minute; the other requests of the minute do not even ask the database for its write lock).</summary>
    public async Task TouchAsync(long id, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        if (LastTouched.TryGetValue(id, out var last) && now - last < TimeSpan.FromMinutes(1))
        {
            return;
        }

        LastTouched[id] = now;
        var limit = now.AddMinutes(-1);
        await _db.Clients.Where(c => c.Id == id && (c.LastUsedUtc == null || c.LastUsedUtc < limit))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedUtc, DateTime.UtcNow), ct);
    }

    /// <summary>
    /// <c>PUT /api/v1/clients/{id}</c> of the engine API: creates the client (201, with its key) or changes it (200; a key only with <paramref name="renewSecret"/>).
    /// A client that another caller manages (or that was made by hand) stays as it is: 409.
    /// </summary>
    public async Task<ClientUpsert> UpsertApiAsync(string id, string? displayName, string? managedBy, IReadOnlyList<string>? allowed, long? budget, bool renewSecret, CancellationToken ct = default)
    {
        if (!IsValidId(id))
        {
            return new ClientUpsert(400, null, null, false, "The id must be 2 to 64 characters of a-z, 0-9 and -.");
        }

        var name = string.IsNullOrWhiteSpace(displayName) ? id : displayName.Trim();
        var mark = string.IsNullOrWhiteSpace(managedBy) ? null : managedBy.Trim();
        var cleaned = allowed?.Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var existing = await _db.Clients.FirstOrDefaultAsync(c => c.ApiId == id, ct);
        if (existing is null)
        {
            var input = new ClientInput(id, name, cleaned, budget, null, true, false);
            var (client, key, errors) = await CreateAsync(input, mark, ct);
            return client is null
                ? new ClientUpsert(400, null, null, false, string.Join(" ", errors.Values))
                : new ClientUpsert(201, client, key, true, null);
        }

        if (!string.Equals(existing.ManagedBy, mark, StringComparison.Ordinal))
        {
            return new ClientUpsert(409, null, null, false, existing.ManagedBy is null
                ? $"The client '{id}' was made in MatAi itself; it is not changed."
                : $"The client '{id}' is managed by '{existing.ManagedBy}'.");
        }

        var change = new ClientInput(id, name, cleaned, budget, existing.RequestsPerMinute, existing.Enabled, existing.LogPrompts);
        if (Validate(change) is { Count: > 0 } invalid)
        {
            return new ClientUpsert(400, null, null, false, string.Join(" ", invalid.Values));
        }

        existing.DisplayName = name;
        existing.AllowedModels = cleaned is null ? null : string.Join(' ', cleaned);
        existing.MonthlyTokenBudget = budget;
        string? renewed = null;
        if (renewSecret)
        {
            renewed = ClientKeys.New();
            existing.KeyHash = ClientKeys.Hash(renewed);
            existing.KeyHint = ClientKeys.Hint(renewed);
        }

        await _db.SaveChangesAsync(ct);
        return new ClientUpsert(200, existing, renewed, false, null);
    }

    /// <summary><c>DELETE /api/v1/clients/{id}?managedBy=</c>: 204, 404 when there is none, 409 when another caller manages it.</summary>
    public async Task<(int Status, string? Error)> DeleteApiAsync(string id, string? managedBy, CancellationToken ct = default)
    {
        var client = await _db.Clients.Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.ApiId == id, ct);
        if (client is null)
        {
            return (404, $"There is no client '{id}'.");
        }

        var mark = string.IsNullOrWhiteSpace(managedBy) ? null : managedBy.Trim();
        if (client.ManagedBy is null || !string.Equals(client.ManagedBy, mark, StringComparison.Ordinal))
        {
            return (409, client.ManagedBy is null ? $"The client '{id}' was made in MatAi itself; it stays." : $"The client '{id}' is managed by '{client.ManagedBy}'; it stays.");
        }

        _db.ClientModelLimits.RemoveRange(client.ModelLimits);
        _db.Clients.Remove(client);
        await _db.SaveChangesAsync(ct);
        return (204, null);
    }

    private static void Apply(Client client, ClientInput input)
    {
        client.DisplayName = input.DisplayName.Trim();
        client.AllowedModels = input.AllowedModels is null ? null : string.Join(' ', input.AllowedModels.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
        client.MonthlyTokenBudget = input.MonthlyTokenBudget;
        client.RequestsPerMinute = input.RequestsPerMinute;
        client.Enabled = input.Enabled;
        client.LogPrompts = input.LogPrompts;
        client.Instructions = string.IsNullOrWhiteSpace(input.Instructions) ? null : input.Instructions.Trim();
        client.Tags = PolicyService.NormalizeTags(input.Tags);
    }

    // ------------------------------------------------------------------ the bindings of ai.openai (docs/ARCHITECTURE.md "Bindings")

    /// <summary>The marks of a broker that are one owner: MatOS was called MatOS, and a client made under the earlier name is still its own.</summary>
    public static bool SameOwner(string? a, string? b)
        => string.Equals(a, b, StringComparison.Ordinal)
           || (a is "matos" or "mattiverse" && b is "matos" or "mattiverse");

    /// <summary>The clients of the bindings: every client that a broker or the Connections area made (<see cref="Client.ManagedBy"/> set).</summary>
    public Task<List<Client>> ListBindingsAsync(CancellationToken ct = default)
        => _db.Clients.AsNoTracking().Where(c => c.ManagedBy != null).OrderBy(c => c.ApiId).ToListAsync(ct);

    /// <summary>
    /// Makes or updates the client of a binding. A new client may use every virtual model and has no limit (the administrator narrows it in MatAi); its key is in the
    /// answer. An existing one keeps its models, limits, tags and instructions, takes the consumer's name and gets a new key only with <paramref name="renew"/>.
    /// A client made in MatAi itself, or managed by someone else, is not taken over: the error says why.
    /// </summary>
    public async Task<(ClientBinding? Binding, string? Error)> BindClientAsync(string consumer, string? name, string managedBy, bool renew, CancellationToken ct = default)
    {
        if (!IsValidId(consumer))
        {
            return (null, "The id of the app must be 2 to 64 characters of a-z, 0-9 and -.");
        }

        var display = string.IsNullOrWhiteSpace(name) ? consumer : name.Trim();
        display = display.Length > 200 ? display[..200] : display;
        var existing = await _db.Clients.FirstOrDefaultAsync(c => c.ApiId == consumer, ct);
        if (existing is null)
        {
            var (client, key, errors) = await CreateAsync(new ClientInput(consumer, display, null, null, null, true, false), managedBy, ct);
            return client is null ? (null, string.Join(" ", errors.Values)) : (new ClientBinding(client, key, true), null);
        }

        if (existing.ManagedBy is null)
        {
            return (null, $"MatAi has a client '{consumer}' that was made by hand; remove it or give it another id first.");
        }

        if (!SameOwner(existing.ManagedBy, managedBy))
        {
            return (null, $"The client '{consumer}' is managed by '{existing.ManagedBy}'.");
        }

        existing.DisplayName = display;
        existing.ManagedBy = managedBy;
        string? renewed = null;
        if (renew)
        {
            renewed = ClientKeys.New();
            existing.KeyHash = ClientKeys.Hash(renewed);
            existing.KeyHint = ClientKeys.Hint(renewed);
        }

        await _db.SaveChangesAsync(ct);
        return (new ClientBinding(existing, renewed, false), null);
    }

    /// <summary>Removes the client of a binding: only one that a broker or the Connections area made, and only of <paramref name="managedBy"/> (null: any of them).</summary>
    public async Task<Client?> UnbindClientAsync(string consumer, string? managedBy, CancellationToken ct = default)
    {
        var client = await _db.Clients.Include(c => c.ModelLimits).FirstOrDefaultAsync(c => c.ApiId == consumer, ct);
        if (client?.ManagedBy is null || (managedBy is not null && !SameOwner(client.ManagedBy, managedBy)))
        {
            return null;
        }

        _db.ClientModelLimits.RemoveRange(client.ModelLimits);
        _db.Clients.Remove(client);
        await _db.SaveChangesAsync(ct);
        return client;
    }
}
