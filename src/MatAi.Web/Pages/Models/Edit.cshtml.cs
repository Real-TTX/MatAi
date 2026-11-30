using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Models;

/// <summary>Create or change a virtual model: its name, its route with the fallbacks in order, its base instructions, limits and parameters.</summary>
public class EditModel : PageModel
{
    private readonly VirtualModelService _models;
    private readonly ProfileService _profiles;
    private readonly ActivityService _activity;

    public EditModel(VirtualModelService models, ProfileService profiles, ActivityService activity)
    {
        _models = models;
        _profiles = profiles;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public string? CurrentName { get; private set; }

    /// <summary>Why the saved model gives no answer (no route, no usable profile) or a route of it fails (a model the account does not offer); null when neither.</summary>
    public string? Problem { get; private set; }

    /// <summary>The heading of <see cref="Problem"/>.</summary>
    public string ProblemTitle { get; private set; } = "No answer yet.";

    public IReadOnlyList<Profile> Profiles { get; private set; } = [];

    public class RouteRow
    {
        /// <summary>Null: "Choose a profile …" (an untouched row).</summary>
        public long? ProfileId { get; set; }

        [StringLength(200)]
        public string? Model { get; set; }
    }

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(64)]
        public string Name { get; set; } = string.Empty;

        [StringLength(500)]
        public string? Description { get; set; }

        public ModelKind Kind { get; set; } = ModelKind.Chat;

        public bool Vision { get; set; }

        public bool Enabled { get; set; } = true;

        public ChatAccess ChatAccess { get; set; } = ChatAccess.Everyone;

        [StringLength(20000)]
        public string? BaseInstructions { get; set; }

        public long? MonthlyTokenBudget { get; set; }

        public int? RequestsPerMinute { get; set; }

        public int? MaxOutputTokens { get; set; }

        public double? Temperature { get; set; }

        public double? TopP { get; set; }

        public double? PresencePenalty { get; set; }

        public double? FrequencyPenalty { get; set; }

        public bool ParametersLocked { get; set; }

        public List<RouteRow> Routes { get; set; } = [];
    }

    /// <summary>A new model may start with a route (the link "Add a virtual model with this profile" of a profile's page): its profile and model.</summary>
    [BindProperty(SupportsGet = true, Name = "profile")]
    public long? StartProfile { get; set; }

    [BindProperty(SupportsGet = true, Name = "model")]
    public string? StartModel { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadProfilesAsync();
        if (Id is null)
        {
            // An untouched row chooses no profile: it cannot look like a route that is not there.
            var start = Profiles.FirstOrDefault(p => p.Id == StartProfile);
            Input.Routes.Add(new RouteRow { ProfileId = start?.Id, Model = start is null ? null : StartModel?.Trim() });
            return Page();
        }

        var model = await _models.FindAsync(Id.Value, HttpContext.RequestAborted);
        if (model is null)
        {
            return NotFound();
        }

        CurrentName = model.Name;
        Problem = !model.Enabled ? null
            : model.Routes.Count == 0 ? "It has no route yet: apps that ask for it get model_not_configured, and the chat does not offer it. Choose a profile and one of its models below."
            : !VirtualModelService.IsUsable(model) ? "No profile of its routes is on and connected: it gives no answer until one is."
            : await UnofferedAsync(model);
        if (Problem is not null && model.Routes.Count > 0 && VirtualModelService.IsUsable(model))
        {
            ProblemTitle = "A route fails.";
        }
        Input = new InputModel
        {
            Name = model.Name,
            Description = model.Description,
            Kind = model.Kind,
            Vision = model.Vision,
            Enabled = model.Enabled,
            ChatAccess = model.ChatAccess,
            BaseInstructions = model.BaseInstructions,
            MonthlyTokenBudget = model.MonthlyTokenBudget,
            RequestsPerMinute = model.RequestsPerMinute,
            MaxOutputTokens = model.MaxOutputTokens,
            Temperature = model.Temperature,
            TopP = model.TopP,
            PresencePenalty = model.PresencePenalty,
            FrequencyPenalty = model.FrequencyPenalty,
            ParametersLocked = model.ParametersLocked,
            Routes = model.Routes.OrderBy(r => r.Position).Select(r => new RouteRow { ProfileId = r.ProfileId, Model = r.Model }).ToList(),
        };
        if (Input.Routes.Count == 0)
        {
            Input.Routes.Add(new RouteRow());
        }

        return Page();
    }

    /// <summary>
    /// The routes through a connected ChatGPT account that name a model the account does not offer (an old route to gpt-4o-mini: the Codex backend refuses it
    /// with 400 on every request), as the warning of the page; null when there is none. Only accounts: their list is kept by the account and cheap, a key's
    /// provider would be asked on every page load (the route form warns about those once it has their list).
    /// </summary>
    private async Task<string?> UnofferedAsync(VirtualModel model)
    {
        var problems = new List<string>();
        foreach (var route in model.Routes.Where(r => r.Profile is { } p && ProfileService.IsUsable(p) && MatAi.Core.Providers.ProviderDefaults.IsAccount(p.Kind)))
        {
            var offered = await _profiles.ModelsAsync(route.ProfileId, HttpContext.RequestAborted);
            if (offered is { Models.Count: > 0 } && !offered.Models.Contains(route.Model, StringComparer.Ordinal))
            {
                problems.Add($"{route.Model} through {route.Profile!.Name} ({(offered.Suggested ? "not one of the Codex CLI's models" : "the account does not offer it")})");
            }
        }

        return problems.Count == 0 ? null
            : $"A route names a model the ChatGPT account does not offer: {string.Join("; ", problems)}. Requests through it fail; choose one of the account's models below.";
    }

    /// <summary>
    /// The models of a profile for the route form (JSON for its script): the provider's list, kept a while, suited to the kind of the virtual model, or MatAi's
    /// suggestions for a ChatGPT account that lists none. <c>preferred</c> is the model the form may choose by itself (null: the person chooses), <c>note</c>
    /// why a provider has no list. Never a key or a token.
    /// </summary>
    public async Task<IActionResult> OnGetProfileModelsAsync(long profile, ModelKind kind = ModelKind.Chat)
    {
        var models = await _profiles.ModelsAsync(profile, HttpContext.RequestAborted);
        if (models is null)
        {
            return NotFound();
        }

        var fitting = ProfileService.ForKind(models.Models, kind);
        var preferred = models.Preferred is { } p && fitting.Contains(p, StringComparer.Ordinal) ? p : null;
        return new JsonResult(new { models = fitting, suggested = models.Suggested, error = models.Error, preferred, note = models.Note });
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadProfilesAsync();
        if (Id is not null)
        {
            CurrentName = (await _models.FindAsync(Id.Value, HttpContext.RequestAborted))?.Name;
            if (CurrentName is null)
            {
                return NotFound();
            }
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        // Only an untouched row (no profile chosen, no model typed) is left out: the form always shows one. A row with a profile and no model is an error, never
        // a route that silently disappears.
        var routes = Input.Routes.Where(r => r.ProfileId is > 0 || !string.IsNullOrWhiteSpace(r.Model))
            .Select(r => new RouteInput(r.ProfileId ?? 0, r.Model?.Trim() ?? string.Empty)).ToList();
        var input = new VirtualModelInput(Input.Name, Input.Description, Input.Kind, Input.Vision, Input.Enabled, Input.BaseInstructions, Input.MonthlyTokenBudget, Input.RequestsPerMinute,
            Input.MaxOutputTokens, Input.Temperature, Input.TopP, Input.PresencePenalty, Input.FrequencyPenalty, Input.ParametersLocked, Input.ChatAccess, routes);
        var (model, errors) = await _models.SaveAsync(Id, input, HttpContext.RequestAborted);
        if (model is null)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
            }

            if (Input.Routes.Count == 0)
            {
                Input.Routes.Add(new RouteRow());
            }

            return Page();
        }

        await _activity.WriteAsync(ActivityKind.ModelChanged, User.GetUsername(), $"{model.Name} {(Id is null ? "created" : "changed")} ({routes.Count} route(s))", ct: HttpContext.RequestAborted);
        var usable = routes.Any(r => Profiles.FirstOrDefault(p => p.Id == r.ProfileId) is { } p && ProfileService.IsUsable(p));
        TempData["StatusMessage"] = routes.Count == 0 ? "Saved, but it has no route yet: apps that ask for it get model_not_configured and the chat does not offer it."
            : !usable ? "Saved, but no profile of its routes is on and connected yet: it answers once one is."
            : "Saved.";
        return RedirectToPage(new { id = model.Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is null || await _models.FindAsync(Id.Value, HttpContext.RequestAborted) is not { } model)
        {
            return NotFound();
        }

        if (await _models.DeleteAsync(model.Id, HttpContext.RequestAborted) is { } error)
        {
            TempData["StatusMessage"] = error;
            TempData["IsError"] = true;
            return RedirectToPage(new { id = model.Id });
        }

        await _activity.WriteAsync(ActivityKind.ModelChanged, User.GetUsername(), $"{model.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{model.Name} deleted. Apps that use it get model_not_found.";
        return RedirectToPage("/Models/Index");
    }

    private async Task LoadProfilesAsync() => Profiles = await _profiles.ListAsync(HttpContext.RequestAborted);
}
