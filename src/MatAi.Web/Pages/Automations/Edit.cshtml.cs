using System.ComponentModel.DataAnnotations;
using System.Globalization;
using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Configuration;
using MatAi.Core.Connectors.Events;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Automations;

/// <summary>
/// Create or change an automation: its agent and task, when it runs (a schedule in a time zone, a mail in a mailbox, a WhatsApp message, its webhook), its token
/// budget. <c>?template=audit</c> fills in the weekly security audit. The webhook's token is made here and shown once, on the page of the POST. An automation of
/// messages shows its last messages and whether its mailbox answers.
/// </summary>
public class EditModel : PageModel
{
    private readonly AutomationService _automations;
    private readonly AgentService _agents;
    private readonly SystemConfigService _config;
    private readonly ActivityService _activity;
    private readonly UserService _users;
    private readonly CredentialService _credentials;
    private readonly ConnectorEventService _events;

    public EditModel(AutomationService automations, AgentService agents, SystemConfigService config, ActivityService activity, UserService users, CredentialService credentials,
        ConnectorEventService events)
    {
        _credentials = credentials;
        _events = events;
        _automations = automations;
        _agents = agents;
        _config = config;
        _activity = activity;
        _users = users;
    }

    /// <summary>Can MatAi mail (MatSMTP is connected), and where the mail goes.</summary>
    public bool CanMail => _automations.CanMail;

    public string? MailRoute => _automations.MailRoute;

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty(SupportsGet = true, Name = "template")]
    public string? Template { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public Automation? Current { get; private set; }

    public IReadOnlyList<Agent> AgentOptions { get; private set; } = [];

    /// <summary>The mailboxes and WhatsApp numbers of the vault, the sources of the triggers.</summary>
    public IReadOnlyList<Credential> Mailboxes { get; private set; } = [];

    public IReadOnlyList<Credential> WhatsAppNumbers { get; private set; } = [];

    /// <summary>The last messages of an automation of messages (its page).</summary>
    public IReadOnlyList<ConnectorEvent> Events { get; private set; } = [];

    public string Target(Credential credential) => _credentials.Target(credential);

    /// <summary>The time zones of the system, the server's own first.</summary>
    public IReadOnlyList<string> Zones { get; private set; } = [];

    /// <summary>The address of MatAi as the webhook's callers reach it.</summary>
    public string PublicBase { get; private set; } = string.Empty;

    /// <summary>A token made by this request (shown once).</summary>
    public string? NewToken { get; private set; }

    public class InputModel
    {
        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(64)]
        public string Name { get; set; } = string.Empty;

        [Required(ErrorMessage = "Please choose an agent.")]
        public long? AgentId { get; set; }

        [Required(ErrorMessage = "Please write the task.")]
        public string Task { get; set; } = string.Empty;

        public bool Enabled { get; set; } = true;

        public AutomationTrigger Trigger { get; set; } = AutomationTrigger.Manual;

        public int? EveryMinutes { get; set; } = 60;

        /// <summary>The time of day as HH:mm.</summary>
        public string? AtTime { get; set; } = "06:00";

        public DayOfWeek? OnDay { get; set; } = DayOfWeek.Monday;

        public string? TimeZone { get; set; }

        public bool WebhookEnabled { get; set; }

        public int TokenBudget { get; set; } = 50_000;

        public AutomationMail MailWhen { get; set; } = AutomationMail.Off;

        [StringLength(2600)]
        public string? MailTo { get; set; }

        public long? MailboxId { get; set; }

        public long? WhatsAppId { get; set; }

        [StringLength(200)]
        public string? SourceFolder { get; set; }

        [StringLength(2000)]
        public string? SourceFrom { get; set; }

        [StringLength(200)]
        public string? SourceMatch { get; set; }

        public bool ReplyToSender { get; set; }

        public bool ThreadPerSender { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await PrepareAsync();
        if (Id is null)
        {
            Input.TimeZone = Zones.FirstOrDefault();
            if (Template == "audit")
            {
                var audit = AutomationTemplates.Audit(AgentOptions.FirstOrDefault()?.Id ?? 0, Input.TimeZone ?? "UTC");
                Input = From(audit);
                Input.AgentId = AgentOptions.FirstOrDefault()?.Id;
            }

            // A new automation mails its report to the person who makes it, once MatAi can mail.
            if (CanMail && await _users.FindAsync(User.GetUserId() ?? 0, HttpContext.RequestAborted) is { Email: { Length: > 0 } email } && MatAi.Core.Mail.MailAddresses.IsAddress(email))
            {
                Input.MailWhen = AutomationMail.EveryRun;
                Input.MailTo = email;
            }

            return Page();
        }

        if (Current is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Name = Current.Name,
            AgentId = Current.AgentId,
            Task = Current.Task,
            Enabled = Current.Enabled,
            Trigger = Current.Trigger,
            EveryMinutes = Current.EveryMinutes ?? 60,
            AtTime = AutomationSchedule.Clock(Current.AtMinute ?? 360),
            OnDay = Current.OnDay ?? DayOfWeek.Monday,
            TimeZone = Current.TimeZone,
            WebhookEnabled = Current.WebhookEnabled,
            TokenBudget = Current.TokenBudget,
            MailWhen = Current.MailWhen,
            MailTo = Current.MailTo,
            MailboxId = Current.Trigger == AutomationTrigger.Mail ? Current.SourceCredentialId : null,
            WhatsAppId = Current.Trigger == AutomationTrigger.WhatsApp ? Current.SourceCredentialId : null,
            SourceFolder = Current.SourceFolder,
            SourceFrom = Current.SourceFrom,
            SourceMatch = Current.SourceMatch,
            ReplyToSender = Current.ReplyToSender,
            ThreadPerSender = Current.ThreadPerSender,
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

        int? atMinute = TimeSpan.TryParseExact(Input.AtTime ?? string.Empty, @"hh\:mm", CultureInfo.InvariantCulture, out var at) ? (int)at.TotalMinutes : null;
        if (Input.Trigger is AutomationTrigger.Daily or AutomationTrigger.Weekly && atMinute is null)
        {
            ModelState.AddModelError("Input.AtTime", "Enter a time of day.");
        }

        if (!ModelState.IsValid)
        {
            return Page();
        }

        var input = new AutomationInput(Input.Name, Input.AgentId ?? 0, Input.Task, Input.Enabled, Input.Trigger, Input.EveryMinutes, atMinute, Input.OnDay,
            Input.TimeZone, Input.WebhookEnabled, Input.TokenBudget, Input.MailTo, Input.MailWhen,
            Input.Trigger == AutomationTrigger.Mail ? Input.MailboxId : Input.Trigger == AutomationTrigger.WhatsApp ? Input.WhatsAppId : null,
            Input.SourceFolder, Input.SourceFrom, Input.SourceMatch, Input.ReplyToSender, Input.ThreadPerSender);
        var (automation, errors) = await _automations.SaveAsync(Id, input, User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (automation is null)
        {
            foreach (var (key, message) in errors)
            {
                var field = key == "SourceCredentialId" ? (Input.Trigger == AutomationTrigger.Mail ? "MailboxId" : "WhatsAppId") : key;
                ModelState.AddModelError(field.Length == 0 ? string.Empty : "Input." + field, message);
            }

            return Page();
        }

        await _activity.WriteAsync(ActivityKind.AutomationChanged, User.GetUsername(), $"Automation {automation.Name} {(Id is null ? "created" : "changed")}: {AutomationSchedule.Describe(automation)}", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = automation.WebhookEnabled && automation.WebhookTokenHash is null ? "Saved. Make the token of its webhook below." : "Saved.";
        return automation.WebhookEnabled && automation.WebhookTokenHash is null
            ? RedirectToPage("/Automations/Edit", new { id = automation.Id })
            : RedirectToPage("/Automations/Index");
    }

    public async Task<IActionResult> OnPostNewTokenAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        NewToken = await _automations.NewWebhookTokenAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.AutomationChanged, User.GetUsername(), $"Webhook token of {Current.Name} made", ct: HttpContext.RequestAborted);
        await PrepareAsync();
        ModelState.Clear();
        await OnGetAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _automations.DeleteAsync(Current.Id, User.GetUserId()!.Value, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.AutomationChanged, User.GetUsername(), $"Automation {Current.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.Name} deleted.";
        return RedirectToPage("/Automations/Index");
    }

    private static InputModel From(AutomationInput input) => new()
    {
        Name = input.Name,
        AgentId = input.AgentId,
        Task = input.Task,
        Enabled = input.Enabled,
        Trigger = input.Trigger,
        EveryMinutes = input.EveryMinutes ?? 60,
        AtTime = AutomationSchedule.Clock(input.AtMinute),
        OnDay = input.OnDay,
        TimeZone = input.TimeZone,
        WebhookEnabled = input.WebhookEnabled,
        TokenBudget = input.TokenBudget,
        MailWhen = input.MailWhen,
        MailTo = input.MailTo,
    };

    private async Task PrepareAsync()
    {
        AgentOptions = await _agents.ListAsync(HttpContext.RequestAborted);
        var vault = await _credentials.ListAsync(HttpContext.RequestAborted);
        Mailboxes = vault.Where(c => c.Kind == CredentialKind.Mailbox).ToList();
        WhatsAppNumbers = vault.Where(c => c.Kind == CredentialKind.WhatsApp).ToList();
        var local = TimeZoneInfo.Local.Id;
        Zones = [local, .. TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).Where(z => z != local).Order(StringComparer.Ordinal)];
        if (Id is not null)
        {
            Current = await _automations.FindAsync(Id.Value, HttpContext.RequestAborted);
            if (Current is { IsEventDriven: true })
            {
                Events = await _events.OfAutomationAsync(Current.Id, 10, HttpContext.RequestAborted);
            }
        }

        var publicUrl = (await _config.GetAsync(HttpContext.RequestAborted)).PublicUrl;
        PublicBase = (publicUrl ?? $"{Request.Scheme}://{Request.Host}{Request.PathBase}").TrimEnd('/');
    }
}
