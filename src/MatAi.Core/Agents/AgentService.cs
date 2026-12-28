using System.Text.RegularExpressions;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Agents;

/// <summary>What a person enters for an agent; <see cref="CredentialIds"/> are its grants (it may use those and no others).</summary>
public sealed record AgentInput(
    string Name,
    string? Description,
    string VirtualModel,
    string? Instructions,
    bool Enabled,
    ChatAccess Access,
    string? AllowedCommands,
    bool AskAlways,
    int MaxSteps,
    int TimeoutSeconds,
    int OutputLimit,
    IReadOnlyList<long> CredentialIds,
    bool Files = true);

/// <summary>
/// The agents: their settings and their grants. A grant is the only way a credential reaches an agent (least privilege); saving replaces the grants as a whole.
/// Who may talk to an agent in the chat is its <see cref="Agent.Access"/>.
/// </summary>
public sealed partial class AgentService
{
    public const int MaxStepsLimit = 20;
    public const int MaxTimeoutSeconds = 600;
    public const int MaxOutputLimit = 100_000;

    private readonly MatAiDbContext _db;

    public AgentService(MatAiDbContext db)
    {
        _db = db;
    }

    public Task<List<Agent>> ListAsync(CancellationToken ct = default)
        => _db.Agents.AsNoTracking().Include(a => a.Credentials).ThenInclude(g => g.Credential).OrderBy(a => a.Name).ToListAsync(ct);

    public Task<Agent?> FindAsync(long id, CancellationToken ct = default)
        => _db.Agents.AsNoTracking().Include(a => a.Credentials).ThenInclude(g => g.Credential).FirstOrDefaultAsync(a => a.Id == id, ct);

    /// <summary>The agents a person of <paramref name="role"/> may talk to: switched on, and open to the role.</summary>
    public async Task<List<Agent>> ForChatAsync(UserRole role, CancellationToken ct = default)
        => (await _db.Agents.AsNoTracking().Where(a => a.Enabled).OrderBy(a => a.Name).ToListAsync(ct)).Where(a => MayTalk(a, role)).ToList();

    /// <summary>Whether a person of the role may talk to the agent.</summary>
    public static bool MayTalk(Agent agent, UserRole role)
        => agent.Enabled && (agent.Access == ChatAccess.Everyone || (agent.Access == ChatAccess.Admins && role == UserRole.Admin));

    public async Task<List<(string Field, string Message)>> ValidateAsync(long? id, AgentInput input, CancellationToken ct = default)
    {
        var errors = new List<(string, string)>();
        var name = input.Name?.Trim() ?? string.Empty;
        if (!NamePattern().IsMatch(name))
        {
            errors.Add(("Name", "Use 1 to 64 small letters, digits and -, starting with a letter or digit."));
        }
        else if (await _db.Agents.AnyAsync(a => a.Name == name && a.Id != (id ?? 0), ct))
        {
            errors.Add(("Name", "Another agent has this name."));
        }

        var model = await _db.VirtualModels.AsNoTracking().FirstOrDefaultAsync(m => m.Name == input.VirtualModel, ct);
        if (model is null || model.Kind != ModelKind.Chat)
        {
            errors.Add(("VirtualModel", "Choose a virtual model for chat."));
        }

        if (input.Description is { Length: > 500 })
        {
            errors.Add(("Description", "Keep the description to 500 characters."));
        }

        if (input.Instructions is { Length: > 20_000 })
        {
            errors.Add(("Instructions", "Keep the instructions to 20,000 characters."));
        }

        if (input.AllowedCommands is { Length: > 4000 } || (input.AllowedCommands ?? string.Empty).Split('\n').Any(l => l.Trim().Length > 500))
        {
            errors.Add(("AllowedCommands", "Keep the list to 4,000 characters and a line to 500."));
        }

        if (input.MaxSteps is < 1 or > MaxStepsLimit)
        {
            errors.Add(("MaxSteps", $"From 1 to {MaxStepsLimit} steps."));
        }

        if (input.TimeoutSeconds is < 5 or > MaxTimeoutSeconds)
        {
            errors.Add(("TimeoutSeconds", $"From 5 to {MaxTimeoutSeconds} seconds."));
        }

        if (input.OutputLimit is < 1000 or > MaxOutputLimit)
        {
            errors.Add(("OutputLimit", $"From 1,000 to {MaxOutputLimit:N0} characters."));
        }

        var ids = input.CredentialIds.Distinct().ToList();
        if (ids.Count > 0 && await _db.Credentials.CountAsync(c => ids.Contains(c.Id), ct) != ids.Count)
        {
            errors.Add(("CredentialIds", "A chosen credential no longer exists."));
        }

        return errors;
    }

    public async Task<(Agent? Agent, List<(string Field, string Message)> Errors)> SaveAsync(long? id, AgentInput input, CancellationToken ct = default)
    {
        var agent = id is null ? null : await _db.Agents.Include(a => a.Credentials).FirstOrDefaultAsync(a => a.Id == id, ct);
        if (id is not null && agent is null)
        {
            return (null, [(string.Empty, "The agent no longer exists.")]);
        }

        var errors = await ValidateAsync(id, input, ct);
        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var creating = agent is null;
        agent ??= new Agent();
        agent.Name = input.Name.Trim();
        agent.Description = Blank(input.Description);
        agent.VirtualModel = input.VirtualModel;
        agent.Instructions = Blank(input.Instructions);
        agent.Enabled = input.Enabled;
        agent.Access = input.Access;
        agent.AllowedCommands = Blank(string.Join('\n', (input.AllowedCommands ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)));
        agent.AskAlways = input.AskAlways;
        agent.Files = input.Files;
        agent.MaxSteps = input.MaxSteps;
        agent.TimeoutSeconds = input.TimeoutSeconds;
        agent.OutputLimit = input.OutputLimit;
        if (creating)
        {
            _db.Agents.Add(agent);
            await _db.SaveChangesAsync(ct);
        }

        var wanted = input.CredentialIds.Distinct().ToHashSet();
        await _db.AgentCredentials.IgnoreQueryFilters().Where(g => g.AgentId == agent.Id && !wanted.Contains(g.CredentialId)).ExecuteDeleteAsync(ct);
        var have = await _db.AgentCredentials.IgnoreQueryFilters().Where(g => g.AgentId == agent.Id).Select(g => g.CredentialId).ToListAsync(ct);
        foreach (var credentialId in wanted.Except(have))
        {
            _db.AgentCredentials.Add(new AgentCredential { AgentId = agent.Id, CredentialId = credentialId });
        }

        await _db.SaveChangesAsync(ct);
        return (agent, []);
    }

    /// <summary>Deletes an agent and its grants; its conversations stay (they say the agent is gone) and so does the log.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var agent = await _db.Agents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null)
        {
            return false;
        }

        await _db.AgentCredentials.IgnoreQueryFilters().Where(g => g.AgentId == id).ExecuteDeleteAsync(ct);
        _db.Agents.Remove(agent);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex NamePattern();
}
