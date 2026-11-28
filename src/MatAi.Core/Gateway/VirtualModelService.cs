using MatAi.Core.Data;
using MatAi.Core.Entities;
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

/// <summary>The virtual models: their routes (primary and fallbacks in order), base instructions, limits and parameters.</summary>
public sealed class VirtualModelService
{
    public const int MaxRoutes = 6;

    private readonly MatAiDbContext _db;

    public VirtualModelService(MatAiDbContext db)
    {
        _db = db;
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

    /// <summary>The chat models a person may pick: enabled, with a route, and open to their role.</summary>
    public async Task<List<VirtualModel>> ChatModelsForAsync(UserRole role, CancellationToken ct = default)
    {
        var models = await ListAsync(ct);
        return models.Where(m => m.Enabled && m.Kind == ModelKind.Chat && m.Routes.Count > 0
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

        var profiles = await _db.Profiles.Select(p => p.Id).ToListAsync(ct);
        if (input.Routes.Any(r => !profiles.Contains(r.ProfileId)))
        {
            errors["Routes"] = "Choose a profile for every route.";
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
            // The name is what clients, pairs and assistants know it by: a new name follows everywhere.
            await RenameReferencesAsync(renamed, name, ct);
        }

        return (model, new Dictionary<string, string>());
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        var model = await _db.VirtualModels.Include(m => m.Routes).FirstOrDefaultAsync(m => m.Id == id, ct);
        if (model is not null)
        {
            _db.ModelRoutes.RemoveRange(model.Routes);
            _db.VirtualModels.Remove(model);
            await _db.SaveChangesAsync(ct);
        }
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
        await _db.RoutingPolicies.Where(p => p.RequestedModel == from).ExecuteUpdateAsync(s => s.SetProperty(p => p.RequestedModel, to), ct);
        await _db.RoutingPolicies.Where(p => p.TargetModel == from).ExecuteUpdateAsync(s => s.SetProperty(p => p.TargetModel, to), ct);
        foreach (var client in await _db.Clients.Where(c => c.AllowedModels != null).ToListAsync(ct))
        {
            var list = client.AllowedList!.Select(n => string.Equals(n, from, StringComparison.OrdinalIgnoreCase) ? to : n).ToList();
            client.AllowedModels = string.Join(' ', list);
        }

        await _db.SaveChangesAsync(ct);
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
