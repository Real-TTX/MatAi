using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Clients;

/// <summary>
/// Create or change a client: its id, name, the virtual models it may use, its limits, its limits per virtual model and prompt logging. A new key is shown on the
/// page of the POST itself (never in a cookie or TempData) and only then; the database keeps its hash.
/// </summary>
public class EditModel : PageModel
{
    private readonly ClientService _clients;
    private readonly VirtualModelService _models;
    private readonly ActivityService _activity;
    private readonly SystemConfigService _config;

    public EditModel(ClientService clients, VirtualModelService models, ActivityService activity, SystemConfigService config)
    {
        _clients = clients;
        _models = models;
        _activity = activity;
        _config = config;
    }

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public Client? Current { get; private set; }

    public IReadOnlyList<string> ModelNames { get; private set; } = [];

    /// <summary>Every virtual model with its state (a target that gives no answer is marked).</summary>
    public IReadOnlyList<ModelChoice> ModelChoices { get; private set; } = [];

    /// <summary>The key made by this POST (create or renew): shown once.</summary>
    public string? NewKey { get; private set; }

    /// <summary>The OpenAI-compatible address for the snippet (the public one when it is set).</summary>
    public string PublicBase { get; private set; } = string.Empty;

    public class LimitRow
    {
        public string Model { get; set; } = string.Empty;

        public long? MonthlyTokenBudget { get; set; }

        public int? RequestsPerMinute { get; set; }

        public int? MaxOutputTokens { get; set; }
    }

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter an id.")]
        [StringLength(64)]
        public string ApiId { get; set; } = string.Empty;

        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(200)]
        public string DisplayName { get; set; } = string.Empty;

        public bool AllModels { get; set; } = true;

        public List<string> AllowedModels { get; set; } = [];

        public long? MonthlyTokenBudget { get; set; }

        public int? RequestsPerMinute { get; set; }

        public bool Enabled { get; set; } = true;

        public bool LogPrompts { get; set; }

        [StringLength(20000)]
        public string? Instructions { get; set; }

        [StringLength(1000)]
        public string? Tags { get; set; }

        public List<LimitRow> Limits { get; set; } = [];
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (Id is null)
        {
            Input.Limits = ModelNames.Select(n => new LimitRow { Model = n }).ToList();
            return Page();
        }

        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            ApiId = Current.ApiId,
            DisplayName = Current.DisplayName,
            AllModels = Current.AllowedList is null,
            AllowedModels = Current.AllowedList?.ToList() ?? [],
            MonthlyTokenBudget = Current.MonthlyTokenBudget,
            RequestsPerMinute = Current.RequestsPerMinute,
            Enabled = Current.Enabled,
            LogPrompts = Current.LogPrompts,
            Instructions = Current.Instructions,
            Tags = Current.Tags,
            Limits = ModelNames.Select(n =>
            {
                var limit = Current.ModelLimits.FirstOrDefault(l => string.Equals(l.VirtualModel, n, StringComparison.OrdinalIgnoreCase));
                return new LimitRow { Model = n, MonthlyTokenBudget = limit?.MonthlyTokenBudget, RequestsPerMinute = limit?.RequestsPerMinute, MaxOutputTokens = limit?.MaxOutputTokens };
            }).ToList(),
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

        var input = new ClientInput(Input.ApiId.Trim(), Input.DisplayName, Input.AllModels ? null : Input.AllowedModels, Input.MonthlyTokenBudget, Input.RequestsPerMinute, Input.Enabled, Input.LogPrompts, Input.Instructions, Input.Tags);
        var limits = Input.Limits.Select(l => new PairLimitInput(l.Model, l.MonthlyTokenBudget, l.RequestsPerMinute, l.MaxOutputTokens)).ToList();
        IReadOnlyDictionary<string, string> errors;
        long id;
        if (Id is null)
        {
            var (client, key, createErrors) = await _clients.CreateAsync(input, ct: HttpContext.RequestAborted);
            errors = createErrors;
            if (client is null)
            {
                AddErrors(errors);
                return Page();
            }

            id = client.Id;
            NewKey = key;
        }
        else
        {
            errors = await _clients.UpdateAsync(Id.Value, input, HttpContext.RequestAborted);
            if (errors.Count > 0)
            {
                AddErrors(errors);
                return Page();
            }

            id = Id.Value;
        }

        errors = await _clients.SetPairLimitsAsync(id, limits, HttpContext.RequestAborted);
        AddErrors(errors);
        await _activity.WriteAsync(Id is null ? ActivityKind.ClientKeyIssued : ActivityKind.ClientChanged, User.GetUsername(), $"Client {input.ApiId} {(Id is null ? "created with a key" : "changed")}", ct: HttpContext.RequestAborted);
        if (NewKey is not null)
        {
            Id = id;
            Current = await _clients.FindAsync(id, HttpContext.RequestAborted);
            return Page();
        }

        if (errors.Count > 0)
        {
            return Page();
        }

        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostRenewAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        NewKey = await _clients.RenewKeyAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ClientKeyIssued, User.GetUsername(), $"Client {Current.ApiId}: new key", ct: HttpContext.RequestAborted);
        Current = await _clients.FindAsync(Current.Id, HttpContext.RequestAborted);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _clients.DeleteAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.ClientChanged, User.GetUsername(), $"Client {Current.ApiId} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.DisplayName} deleted; its key no longer works.";
        return RedirectToPage("/Clients/Index");
    }

    private async Task PrepareAsync()
    {
        ModelChoices = await _models.ChoicesAsync(ct: HttpContext.RequestAborted);
        ModelNames = ModelChoices.Select(m => m.Name).ToList();
        if (Id is not null)
        {
            Current = await _clients.FindAsync(Id.Value, HttpContext.RequestAborted);
        }

        var publicUrl = (await _config.GetAsync(HttpContext.RequestAborted)).PublicUrl;
        PublicBase = (publicUrl ?? $"{Request.Scheme}://{Request.Host}{Request.PathBase}").TrimEnd('/') + "/v1";
    }

    private void AddErrors(IReadOnlyDictionary<string, string> errors)
    {
        foreach (var (key, message) in errors)
        {
            ModelState.AddModelError(key.Length == 0 ? string.Empty : "Input." + key, message);
        }
    }
}
