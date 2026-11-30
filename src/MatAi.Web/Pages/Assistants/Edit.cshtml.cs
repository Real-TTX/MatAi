using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Assistants;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Assistants;

/// <summary>Create or change a public assistant; an existing one shows its address and the snippet of the widget.</summary>
public class EditModel : PageModel
{
    private readonly AssistantService _assistants;
    private readonly VirtualModelService _models;
    private readonly ActivityService _activity;
    private readonly SystemConfigService _config;

    public EditModel(AssistantService assistants, VirtualModelService models, ActivityService activity, SystemConfigService config)
    {
        _assistants = assistants;
        _models = models;
        _activity = activity;
        _config = config;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public Assistant? Current { get; private set; }

    /// <summary>The chat virtual models with their state (what a model lacks is in its label).</summary>
    public IReadOnlyList<ModelChoice> ModelChoices { get; private set; } = [];

    /// <summary>The address visitors reach MatAi at (the public address of the settings, else this request's).</summary>
    public string BaseUrl { get; private set; } = string.Empty;

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter an address.")]
        [StringLength(64)]
        public string Slug { get; set; } = string.Empty;

        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(100)]
        public string Name { get; set; } = string.Empty;

        [StringLength(20000)]
        public string? SystemPrompt { get; set; }

        public string VirtualModel { get; set; } = "default";

        [StringLength(1000)]
        public string? WelcomeText { get; set; }

        public bool Public { get; set; }

        [StringLength(2000)]
        public string? AllowedOrigins { get; set; }

        public long MonthlyTokenBudget { get; set; } = 200_000;

        public int VisitorRequestsPerMinute { get; set; } = 6;

        public int VisitorRequestsPerDay { get; set; } = 100;

        public int MaxInputChars { get; set; } = 1000;

        public int MaxTurns { get; set; } = 12;

        public bool RequireChallenge { get; set; }

        public int KeepTranscriptDays { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (Id is null)
        {
            Input.VirtualModel = VirtualModelService.PickDefault(ModelChoices);
            return Page();
        }

        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Slug = Current.Slug,
            Name = Current.Name,
            SystemPrompt = Current.SystemPrompt,
            VirtualModel = Current.VirtualModel,
            WelcomeText = Current.WelcomeText,
            Public = Current.Public,
            AllowedOrigins = Current.AllowedOrigins,
            MonthlyTokenBudget = Current.MonthlyTokenBudget,
            VisitorRequestsPerMinute = Current.VisitorRequestsPerMinute,
            VisitorRequestsPerDay = Current.VisitorRequestsPerDay,
            MaxInputChars = Current.MaxInputChars,
            MaxTurns = Current.MaxTurns,
            RequireChallenge = Current.RequireChallenge,
            KeepTranscriptDays = Current.KeepTranscriptDays,
        };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await PrepareAsync();
        if (Id is not null && Current is null)
        {
            return NotFound();
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var input = new AssistantInput(Input.Slug, Input.Name, Input.SystemPrompt, Input.VirtualModel, Input.WelcomeText, Input.Public, Input.AllowedOrigins, Input.MonthlyTokenBudget,
            Input.VisitorRequestsPerMinute, Input.VisitorRequestsPerDay, Input.MaxInputChars, Input.MaxTurns, Input.RequireChallenge, Input.KeepTranscriptDays);
        var (assistant, errors) = await _assistants.SaveAsync(Id, input, HttpContext.RequestAborted);
        if (assistant is null)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
            }

            return Page();
        }

        await _activity.WriteAsync(ActivityKind.AssistantChanged, User.GetUsername(), $"{assistant.Name} {(Id is null ? "created" : "changed")}{(assistant.Public ? ", public" : string.Empty)}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage(new { id = assistant.Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _assistants.DeleteAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.AssistantChanged, User.GetUsername(), $"{Current.Name} deleted with its transcripts", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.Name} deleted.";
        return RedirectToPage("/Assistants/Index");
    }

    private async Task PrepareAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ModelKind.Chat, HttpContext.RequestAborted);
        if (Id is not null)
        {
            Current = await _assistants.FindAsync(Id.Value, HttpContext.RequestAborted);
        }

        var publicUrl = (await _config.GetAsync(HttpContext.RequestAborted)).PublicUrl;
        BaseUrl = (publicUrl ?? $"{Request.Scheme}://{Request.Host}{Request.PathBase}").TrimEnd('/');
    }
}
