using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Providers;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Gateway;

/// <summary>A route of the form: the profile and the model there.</summary>
public sealed record RouteInput(long ProfileId, string Model);

/// <summary>What the form of a virtual model sends.</summary>
public sealed record VirtualModelInput(
    string Name,
    string? Description,
    ModelKind Kind,
    bool Vision,
    bool Enabled,
    string? BaseInstructions,
    long? MonthlyTokenBudget,
    int? RequestsPerMinute,
    int? MaxOutputTokens,
    double? Temperature,
    double? TopP,
    double? PresencePenalty,
    double? FrequencyPenalty,
    bool ParametersLocked,
    ChatAccess ChatAccess,
    IReadOnlyList<RouteInput> Routes);

/// <summary>
/// A virtual model as the selects of the pages offer it (agents, assistants, the settings, the policies, the clients): its name and whether a request would get
/// an answer (<see cref="Usable"/>: on, and a route through a profile that is on and, for a ChatGPT account, connected). <see cref="Label"/> says what is missing.
/// </summary>
public sealed record ModelChoice(string Name, ModelKind Kind, bool Enabled, int Routes, bool Usable)
{
    /// <summary>Why a request would not get an answer; null when it would.</summary>
    public string? Problem => !Enabled ? "off" : Routes == 0 ? "no route yet" : !Usable ? "its profiles are off or not connected" : null;

    public string Label => Problem is null ? Name : $"{Name} ({Problem})";
}

/// <summary>The virtual models: their routes (primary and fallbacks in order), base instructions, limits and parameters.</summary>
public sealed class VirtualModelService
{
    public const int MaxRoutes = 6;

    public const string NoEmbeddings = "A ChatGPT account has no embeddings: route the embedding model to a profile with an API key.";

    private readonly MatAiDbContext _db;
    private readonly SystemConfigService _config;

    public VirtualModelService(MatAiDbContext db, SystemConfigService config)
    {
        _db = db;
        _config = config;
    }

    public Task<List<VirtualModel>> ListAsync(CancellationToken ct = default)
        => _db.VirtualModels.AsNoTracking().Include(m => m.Routes.OrderBy(r => r.Position)).ThenInclude(r => r.Profile).OrderBy(m => m.Name).ToListAsync(ct);

    public Task<VirtualModel?> FindAsync(long id, CancellationToken ct = default)
        => _db.VirtualModels.AsNoTracking().Include(m => m.Routes.OrderBy(r => r.Position)).ThenInclude(r => r.Profile).FirstOrDefaultAsync(m => m.Id == id, ct);

    /// <summary>The virtual model of a name (any case) with its routes and their profiles, or null.</summary>
    public Task<VirtualModel?> FindByNameAsync(string name, CancellationToken ct = default)
    {
        var lower = name.ToLower();
        return _db.VirtualModels.AsNoTracking().Include(m => m.Routes.OrderBy(r => r.Position)).ThenInclude(r => r.Profile)
            .FirstOrDefaultAsync(m => m.Name.ToLower() == lower, ct);
    }

    /// <summary>The names of every virtual model.</summary>
    public Task<List<string>> NamesAsync(CancellationToken ct = default) => _db.VirtualModels.OrderBy(m => m.Name).Select(m => m.Name).ToListAsync(ct);

    /// <summary>A request for the model gets an answer: it is on and one of its routes goes through a profile that is on (and connected, for an account).</summary>
    public static bool IsUsable(VirtualModel model) => model.Enabled && model.Routes.Any(r => r.Profile is { } p && ProfileService.IsUsable(p));

    /// <summary>Every virtual model (of one kind, when given) for a select, by name, with its state.</summary>
    public async Task<List<ModelChoice>> ChoicesAsync(ModelKind? kind = null, CancellationToken ct = default)
        => (await ListAsync(ct)).Where(m => kind is null || m.Kind == kind)
            .Select(m => new ModelChoice(m.Name, m.Kind, m.Enabled, m.Routes.Count, IsUsable(m))).ToList();

    /// <summary>What a new agent, assistant or setting starts with: <paramref name="preferred"/> when it answers, else the first that answers, else the preferred.</summary>
    public static string PickDefault(IReadOnlyList<ModelChoice> choices, string preferred = "default")
    {
        bool Named(ModelChoice c) => string.Equals(c.Name, preferred, StringComparison.OrdinalIgnoreCase);
        return choices.FirstOrDefault(c => c.Usable && Named(c))?.Name
               ?? choices.FirstOrDefault(c => c.Usable)?.Name
               ?? choices.FirstOrDefault(Named)?.Name
               ?? choices.FirstOrDefault()?.Name
               ?? preferred;
    }

    /// <summary>The chat models a person may pick: enabled, with a route that can answer, and open to their role.</summary>
    public async Task<List<VirtualModel>> ChatModelsForAsync(UserRole role, CancellationToken ct = default)
    {
        var models = await ListAsync(ct);
        return models.Where(m => m.Kind == ModelKind.Chat && IsUsable(m)
                                 && (m.ChatAccess == ChatAccess.Everyone || (m.ChatAccess == ChatAccess.Admins && role == UserRole.Admin)))
            .ToList();
    }

    public static Dictionary<string, string> Validate(VirtualModelInput input)
    {
        var errors = new Dictionary<string, string>();
        if (!ModelNames.IsValid(input.Name?.Trim()))
        {
            errors["Name"] = "Use 1 to 64 letters, digits and . _ : - (a letter or digit first).";
        }

        Positive(errors, "MonthlyTokenBudget", input.MonthlyTokenBudget);
        Positive(errors, "RequestsPerMinute", input.RequestsPerMinute);
        Positive(errors, "MaxOutputTokens", input.MaxOutputTokens);
        Between(errors, "Temperature", input.Temperature, 0, 2);
        Between(errors, "TopP", input.TopP, 0, 1);
        Between(errors, "PresencePenalty", input.PresencePenalty, -2, 2);
        Between(errors, "FrequencyPenalty", input.FrequencyPenalty, -2, 2);
        if (input.BaseInstructions is { Length: > 20000 })
        {
            errors["BaseInstructions"] = "Use at most 20000 characters.";
        }

        if (input.Routes.Count > MaxRoutes)
        {
            errors["Routes"] = $"At most {MaxRoutes} routes.";
        }

        if (input.Routes.Any(r => string.IsNullOrWhiteSpace(r.Model) || r.Model.Trim().Length > 200))
        {
            errors["Routes"] = "Every route needs the name of the model at the provider.";
        }

        return errors;
    }

    public async Task<(VirtualModel? Model, IReadOnlyDictionary<string, string> Errors)> SaveAsync(long? id, VirtualModelInput input, CancellationToken ct = default)
    {
        var errors = Validate(input);
        var model = id is null ? new VirtualModel() : await _db.VirtualModels.Include(m => m.Routes).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (model is null)
        {
            return (null, new Dictionary<string, string> { [string.Empty] = "The virtual model does not exist." });
        }

        var name = input.Name?.Trim() ?? string.Empty;
        if (errors.Count == 0 && await _db.VirtualModels.AnyAsync(m => m.Name.ToLower() == name.ToLower() && m.Id != model.Id, ct))
        {
            errors["Name"] = "Another virtual model has this name.";
        }

        var profiles = await _db.Profiles.Select(p => new { p.Id, p.Kind }).ToDictionaryAsync(p => p.Id, p => p.Kind, ct);
        if (input.Routes.Any(r => !profiles.ContainsKey(r.ProfileId)))
        {
            errors["Routes"] = "Choose a profile for every route.";
        }
        else if (input.Kind == ModelKind.Embedding && input.Routes.Any(r => ProviderDefaults.IsAccount(profiles[r.ProfileId])))
        {
            // It would save, and every request would fail: say it now.
            errors["Routes"] = NoEmbeddings;
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var renamed = id is not null && !string.Equals(model.Name, name, StringComparison.Ordinal) ? model.Name : null;
        model.Name = name;
        model.Description = Clean(input.Description);
        model.Kind = input.Kind;
        model.Vision = input.Vision && input.Kind == ModelKind.Chat;
        model.Enabled = input.Enabled;
        model.BaseInstructions = string.IsNullOrWhiteSpace(input.BaseInstructions) ? null : input.BaseInstructions.Trim();
        model.MonthlyTokenBudget = input.MonthlyTokenBudget;
        model.RequestsPerMinute = input.RequestsPerMinute;
        model.MaxOutputTokens = input.MaxOutputTokens;
        model.Temperature = input.Temperature;
        model.TopP = input.TopP;
        model.PresencePenalty = input.PresencePenalty;
        model.FrequencyPenalty = input.FrequencyPenalty;
        model.ParametersLocked = input.ParametersLocked;
        model.ChatAccess = input.ChatAccess;

        _db.ModelRoutes.RemoveRange(model.Routes);
        model.Routes = input.Routes.Select((r, i) => new ModelRoute { Position = i, ProfileId = r.ProfileId, Model = r.Model.Trim() }).ToList();
        if (id is null)
        {
            _db.VirtualModels.Add(model);
        }

        await _db.SaveChangesAsync(ct);

        if (renamed is not null)
        {
            // The name is what clients, pairs, assistants, agents, policies, conversations and the settings know it by: a new name follows everywhere.
            await RenameReferencesAsync(renamed, name, ct);
        }

        return (model, new Dictionary<string, string>());
    }

    /// <summary>
    /// What in MatAi names the model and would break without it: agents, assistants, the routing policies that route to it and the model of new conversations
    /// (the apps are outside: they get model_not_found). A policy that only matches the name does not need the model (a policy "old → new" or Deny "old" keeps
    /// working without it: the gateway applies the policies before it looks the model up).
    /// </summary>
    public async Task<List<string>> UsedByAsync(string name, CancellationToken ct = default)
    {
        var lower = name.ToLower();
        var users = new List<string>();
        users.AddRange((await _db.Agents.Where(a => a.VirtualModel.ToLower() == lower).Select(a => a.Name).OrderBy(n => n).ToListAsync(ct)).Select(n => "the agent " + n));
        users.AddRange((await _db.Assistants.Where(a => a.VirtualModel.ToLower() == lower).Select(a => a.Name).OrderBy(n => n).ToListAsync(ct)).Select(n => "the assistant " + n));
        users.AddRange((await _db.RoutingPolicies.Where(p => p.TargetModel != null && p.TargetModel.ToLower() == lower)
            .Select(p => p.Name).OrderBy(n => n).ToListAsync(ct)).Select(n => "the policy " + n));
        if (string.Equals((await _config.GetAsync(ct)).DefaultChatModel, name, StringComparison.OrdinalIgnoreCase))
        {
            users.Add("the model of new conversations (Settings)");
        }

        return users;
    }

    /// <summary>Deletes the model unless something in MatAi still names it; the sentence that says what, otherwise.</summary>
    public async Task<string?> DeleteAsync(long id, CancellationToken ct = default)
    {
        var model = await _db.VirtualModels.Include(m => m.Routes).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (model is null)
        {
            return null;
        }

        var users = await UsedByAsync(model.Name, ct);
        if (users.Count > 0)
        {
            return $"{model.Name} is used by {string.Join(", ", users)}. Choose another model there first.";
        }

        _db.ModelRoutes.RemoveRange(model.Routes);
        _db.VirtualModels.Remove(model);
        await _db.SaveChangesAsync(ct);
        return null;
    }

    /// <summary>
    /// Gives every chat model that is on and has no route yet (a fresh MatAi: default, fast, smart, vision) one route to <paramref name="profileId"/> with
    /// <paramref name="model"/>: the step after connecting a provider. The names it routed, or the error.
    /// </summary>
    public async Task<(IReadOnlyList<string> Routed, string? Error)> RouteUnroutedAsync(long profileId, string? model, CancellationToken ct = default)
    {
        var real = model?.Trim();
        if (string.IsNullOrEmpty(real) || real.Length > 200)
        {
            return ([], "Choose the model at the provider.");
        }

        if (!await _db.Profiles.AnyAsync(p => p.Id == profileId, ct))
        {
            return ([], "The profile does not exist.");
        }

        var open = await _db.VirtualModels.Where(m => m.Enabled && m.Kind == ModelKind.Chat && !m.Routes.Any()).OrderBy(m => m.Name).ToListAsync(ct);
        foreach (var m in open)
        {
            _db.ModelRoutes.Add(new ModelRoute { VirtualModelId = m.Id, Position = 0, ProfileId = profileId, Model = real });
        }

        await _db.SaveChangesAsync(ct);
        return (open.Select(m => m.Name).ToList(), null);
    }

    /// <summary>Makes the standard virtual models (default, fast, smart, vision, embed) when there are none at all: a fresh MatAi shows what is expected.</summary>
    public async Task EnsureStandardAsync(CancellationToken ct = default)
    {
        if (await _db.VirtualModels.IgnoreQueryFilters().AnyAsync(ct))
        {
            return;
        }

        foreach (var name in ModelNames.Standard)
        {
            _db.VirtualModels.Add(new VirtualModel
            {
                Name = name,
                Kind = name == "embed" ? ModelKind.Embedding : ModelKind.Chat,
                Vision = name == "vision",
                ChatAccess = name == "embed" ? ChatAccess.Nobody : ChatAccess.Everyone,
                Description = name switch
                {
                    "default" => "The model an app uses when it does not choose.",
                    "fast" => "Quick and cheap answers.",
                    "smart" => "The strongest model, for hard questions.",
                    "vision" => "Reads images.",
                    _ => "Embeddings (vectors) for search.",
                },
            });
        }

        await _db.SaveChangesAsync(ct);
    }

    private async Task RenameReferencesAsync(string from, string to, CancellationToken ct)
    {
        await _db.ClientModelLimits.Where(l => l.VirtualModel == from).ExecuteUpdateAsync(s => s.SetProperty(l => l.VirtualModel, to), ct);
        await _db.Assistants.Where(a => a.VirtualModel == from).ExecuteUpdateAsync(s => s.SetProperty(a => a.VirtualModel, to), ct);
        await _db.Agents.Where(a => a.VirtualModel == from).ExecuteUpdateAsync(s => s.SetProperty(a => a.VirtualModel, to), ct);
        await _db.Conversations.Where(c => c.VirtualModel == from).ExecuteUpdateAsync(s => s.SetProperty(c => c.VirtualModel, to), ct);
        await _db.RoutingPolicies.Where(p => p.RequestedModel == from).ExecuteUpdateAsync(s => s.SetProperty(p => p.RequestedModel, to), ct);
        await _db.RoutingPolicies.Where(p => p.TargetModel == from).ExecuteUpdateAsync(s => s.SetProperty(p => p.TargetModel, to), ct);
        foreach (var client in await _db.Clients.Where(c => c.AllowedModels != null).ToListAsync(ct))
        {
            var list = client.AllowedList!.Select(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase) ? to : n).ToList();
            client.AllowedModels = string.Join(' ', list);
        }

        await _db.SaveChangesAsync(ct);
        await _config.RenameChatModelAsync(from, to, ct);
    }

    private static void Positive(Dictionary<string, string> errors, string key, long? value)
    {
        if (value is <= 0)
        {
            errors[key] = "Enter a number above 0, or leave it empty for no limit.";
        }
    }

    private static void Between(Dictionary<string, string> errors, string key, double? value, double min, double max)
    {
        if (value is { } v && (v < min || v > max || double.IsNaN(v)))
        {
            errors[key] = $"Enter a value from {min} to {max}, or leave it empty.";
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
