using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Settings;

/// <summary>The settings, checked by <see cref="SystemConfigService"/> like <c>PUT /api/configure</c>: name, public address, chat and assistants, retention, timeout.</summary>
public class IndexModel : PageModel
{
    private readonly SystemConfigService _config;
    private readonly ActivityService _activity;
    private readonly VirtualModelService _models;
    private readonly MatPlatformSettings _platform;

    public IndexModel(SystemConfigService config, ActivityService activity, VirtualModelService models, MatPlatformSettings platform)
    {
        _config = config;
        _activity = activity;
        _models = models;
        _platform = platform;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The chat virtual models with their state, for the model of new conversations.</summary>
    public IReadOnlyList<ModelChoice> ModelChoices { get; private set; } = [];

    public bool IdentityEnabled => _platform.IdentityEnabled;

    public string? IdentityAuthority => _platform.Authority;

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(80)]
        public string InstanceName { get; set; } = "MatAi";

        [StringLength(200)]
        public string? PublicUrl { get; set; }

        public bool ChatEnabled { get; set; }

        public bool AssistantsEnabled { get; set; }

        public string DefaultChatModel { get; set; } = "default";

        [StringLength(20000)]
        public string? BaseInstructions { get; set; }

        public int PromptLogDays { get; set; }

        public int UsageRetentionMonths { get; set; }

        public int RequestTimeoutSeconds { get; set; }

        public int SessionLifetimeDays { get; set; }
    }

    public async Task OnGetAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ModelKind.Chat, HttpContext.RequestAborted);
        var c = await _config.GetAsync(HttpContext.RequestAborted);
        Input = new InputModel
        {
            InstanceName = c.InstanceName,
            PublicUrl = c.PublicUrl,
            ChatEnabled = c.ChatEnabled,
            AssistantsEnabled = c.AssistantsEnabled,
            DefaultChatModel = c.DefaultChatModel,
            BaseInstructions = c.BaseInstructions,
            PromptLogDays = c.PromptLogDays,
            UsageRetentionMonths = c.UsageRetentionMonths,
            RequestTimeoutSeconds = c.RequestTimeoutSeconds,
            SessionLifetimeDays = c.SessionLifetimeDays,
        };
    }

    public async Task<IActionResult> OnPostAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ModelKind.Chat, HttpContext.RequestAborted);
        if (!ModelState.IsValid)
        {
            return Page();
        }

        var before = await _config.GetAsync(HttpContext.RequestAborted);
        var c = await _config.GetAsync(HttpContext.RequestAborted);
        c.InstanceName = Input.InstanceName;
        c.PublicUrl = Input.PublicUrl;
        c.ChatEnabled = Input.ChatEnabled;
        c.AssistantsEnabled = Input.AssistantsEnabled;
        c.DefaultChatModel = Input.DefaultChatModel;
        c.BaseInstructions = Input.BaseInstructions;
        c.PromptLogDays = Input.PromptLogDays;
        c.UsageRetentionMonths = Input.UsageRetentionMonths;
        c.RequestTimeoutSeconds = Input.RequestTimeoutSeconds;
        c.SessionLifetimeDays = Input.SessionLifetimeDays;
        var errors = await _config.SaveAsync(c, ModelChoices.Select(m => m.Name).ToList(), HttpContext.RequestAborted);
        if (errors.Count > 0)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError("Input." + char.ToUpperInvariant(key[0]) + key[1..], message);
            }

            return Page();
        }

        if (SystemConfigService.Changes(before, c) is { Count: > 0 } changed)
        {
            await _activity.WriteAsync(ActivityKind.SettingsChanged, User.GetUsername(), string.Join(", ", changed), ct: HttpContext.RequestAborted);
        }

        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage();
    }
}
