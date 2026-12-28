using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Agents;

/// <summary>Create or change an agent: its model and instructions, the credentials it may use (its grants), what runs without asking, its limits.</summary>
public class EditModel : PageModel
{
    private readonly AgentService _agents;
    private readonly CredentialService _credentials;
    private readonly VirtualModelService _models;
    private readonly ActivityService _activity;

    public EditModel(AgentService agents, CredentialService credentials, VirtualModelService models, ActivityService activity)
    {
        _agents = agents;
        _credentials = credentials;
        _models = models;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public Agent? Current { get; private set; }

    /// <summary>The chat virtual models with their state (what a model lacks is in its label).</summary>
    public IReadOnlyList<ModelChoice> ModelChoices { get; private set; } = [];

    public IReadOnlyList<Credential> Credentials { get; private set; } = [];

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(64)]
        public string Name { get; set; } = string.Empty;

        [StringLength(500)]
        public string? Description { get; set; }

        [Required(ErrorMessage = "Please choose a model.")]
        public string VirtualModel { get; set; } = string.Empty;

        public string? Instructions { get; set; }

        public bool Enabled { get; set; } = true;

        public ChatAccess Access { get; set; } = ChatAccess.Admins;

        public string? AllowedCommands { get; set; }

        public bool AskAlways { get; set; }

        public bool Files { get; set; } = true;

        public int MaxSteps { get; set; } = 8;

        public int TimeoutSeconds { get; set; } = 30;

        public int OutputLimit { get; set; } = 16_000;

        public List<long> CredentialIds { get; set; } = [];
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (Id is null)
        {
            // default when it answers, else the first model that does: a new agent never starts on a model without a route.
            Input.VirtualModel = ModelChoices.Count == 0 ? string.Empty : VirtualModelService.PickDefault(ModelChoices);
            return Page();
        }

        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Name = Current.Name,
            Description = Current.Description,
            VirtualModel = Current.VirtualModel,
            Instructions = Current.Instructions,
            Enabled = Current.Enabled,
            Access = Current.Access,
            AllowedCommands = Current.AllowedCommands,
            AskAlways = Current.AskAlways,
            Files = Current.Files,
            MaxSteps = Current.MaxSteps,
            TimeoutSeconds = Current.TimeoutSeconds,
            OutputLimit = Current.OutputLimit,
            CredentialIds = Current.Credentials.Select(g => g.CredentialId).ToList(),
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

        var input = new AgentInput(Input.Name, Input.Description, Input.VirtualModel, Input.Instructions, Input.Enabled,
            Input.Access == ChatAccess.Everyone ? ChatAccess.Everyone : ChatAccess.Admins, Input.AllowedCommands, Input.AskAlways,
            Input.MaxSteps, Input.TimeoutSeconds, Input.OutputLimit, Input.CredentialIds, Input.Files);
        var (agent, errors) = await _agents.SaveAsync(Id, input, HttpContext.RequestAborted);
        if (agent is null)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
            }

            return Page();
        }

        var granted = Credentials.Where(c => Input.CredentialIds.Contains(c.Id)).Select(c => c.Name).ToList();
        if (agent.Files)
        {
            granted.Insert(0, "files");
        }

        await _activity.WriteAsync(ActivityKind.AgentChanged, User.GetUsername(),
            $"Agent {agent.Name} {(Id is null ? "created" : "changed")}; may use {(granted.Count == 0 ? "nothing" : string.Join(", ", granted))}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage("/Agents/Index");
    }

    /// <summary>Adds the read-only commands of a security audit to the list in the form (nothing is saved yet; the person looks and saves).</summary>
    public async Task<IActionResult> OnPostAuditCommandsAsync()
    {
        await PrepareAsync();
        var have = (Input.AllowedCommands ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        have.AddRange(MatAi.Core.Automations.AutomationTemplates.AuditCommands.Where(c => !have.Contains(c)));
        ModelState.Clear();
        Input.AllowedCommands = string.Join('\n', have);
        TempData["StatusMessage"] = "The commands of an audit are in the list. Save to keep them.";
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _agents.DeleteAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.AgentChanged, User.GetUsername(), $"Agent {Current.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.Name} deleted.";
        return RedirectToPage("/Agents/Index");
    }

    private async Task PrepareAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ModelKind.Chat, HttpContext.RequestAborted);
        Credentials = await _credentials.ListAsync(HttpContext.RequestAborted);
        if (Id is not null)
        {
            Current = await _agents.FindAsync(Id.Value, HttpContext.RequestAborted);
        }
    }
}
