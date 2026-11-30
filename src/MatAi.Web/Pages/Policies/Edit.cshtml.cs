using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Policies;

/// <summary>Create or change a routing policy: when it matches (an app, a tag, a virtual model) and what it does (send to another virtual model, or refuse).</summary>
public class EditModel : PageModel
{
    private readonly PolicyService _policies;
    private readonly ClientService _clients;
    private readonly VirtualModelService _models;
    private readonly ActivityService _activity;

    public EditModel(PolicyService policies, ClientService clients, VirtualModelService models, ActivityService activity)
    {
        _policies = policies;
        _clients = clients;
        _models = models;
        _activity = activity;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public RoutingPolicy? Current { get; private set; }

    public IReadOnlyList<string> ModelNames { get; private set; } = [];

    /// <summary>Every virtual model with its state (a target that gives no answer is marked).</summary>
    public IReadOnlyList<ModelChoice> ModelChoices { get; private set; } = [];

    public IReadOnlyList<Client> Clients { get; private set; } = [];

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(100)]
        public string Name { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public string? ClientApiId { get; set; }

        [StringLength(64)]
        public string? Tag { get; set; }

        public string? RequestedModel { get; set; }

        public PolicyAction Action { get; set; } = PolicyAction.Route;

        public string? TargetModel { get; set; }

        [StringLength(500)]
        public string? Note { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (Id is null)
        {
            return Page();
        }

        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Name = Current.Name,
            Enabled = Current.Enabled,
            ClientApiId = Current.ClientApiId,
            Tag = Current.Tag,
            RequestedModel = Current.RequestedModel,
            Action = Current.Action,
            TargetModel = Current.TargetModel,
            Note = Current.Note,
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

        var input = new PolicyInput(Input.Name, Input.Enabled, Input.ClientApiId, Input.Tag, Input.RequestedModel, Input.Action, Input.TargetModel, Input.Note);
        var (policy, errors) = await _policies.SaveAsync(Id, input, HttpContext.RequestAborted);
        if (policy is null)
        {
            foreach (var (key, message) in errors)
            {
                ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
            }

            return Page();
        }

        await _activity.WriteAsync(ActivityKind.PolicyChanged, User.GetUsername(), $"Routing policy {policy.Name} {(Id is null ? "created" : "changed")}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage("/Policies/Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _policies.DeleteAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.PolicyChanged, User.GetUsername(), $"Routing policy {Current.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.Name} deleted.";
        return RedirectToPage("/Policies/Index");
    }

    private async Task PrepareAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ct: HttpContext.RequestAborted);
        ModelNames = ModelChoices.Select(m => m.Name).ToList();
        Clients = await _clients.ListAsync(HttpContext.RequestAborted);
        if (Id is not null)
        {
            Current = await _policies.FindAsync(Id.Value, HttpContext.RequestAborted);
        }
    }
}
