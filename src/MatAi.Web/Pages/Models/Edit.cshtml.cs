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

    public IReadOnlyList<Profile> Profiles { get; private set; } = [];

    public class RouteRow
    {
        public long ProfileId { get; set; }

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

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadProfilesAsync();
        if (Id is null)
        {
            Input.Routes.Add(new RouteRow { ProfileId = Profiles.FirstOrDefault()?.Id ?? 0 });
            return Page();
        }

        var model = await _models.FindAsync(Id.Value, HttpContext.RequestAborted);
        if (model is null)
        {
            return NotFound();
        }

        CurrentName = model.Name;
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
            Input.Routes.Add(new RouteRow { ProfileId = Profiles.FirstOrDefault()?.Id ?? 0 });
        }

        return Page();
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

        // An empty row (no model typed) is left out: the form always shows one.
        var routes = Input.Routes.Where(r => !string.IsNullOrWhiteSpace(r.Model)).Select(r => new RouteInput(r.ProfileId, r.Model!)).ToList();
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
        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage(new { id = model.Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is null || await _models.FindAsync(Id.Value, HttpContext.RequestAborted) is not { } model)
        {
            return NotFound();
        }

        await _models.DeleteAsync(model.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ModelChanged, User.GetUsername(), $"{model.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{model.Name} deleted. Apps that use it get model_not_found.";
        return RedirectToPage("/Models/Index");
    }

    private async Task LoadProfilesAsync() => Profiles = await _profiles.ListAsync(HttpContext.RequestAborted);
}
