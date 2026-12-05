using System.ComponentModel.DataAnnotations;
using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Configuration;
using MatAi.Core.Connectors;
using MatAi.Core.Entities;
using MatAi.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatAi.Web.Pages.Credentials;

/// <summary>
/// Create or change a credential of the vault. The secret goes one way: it is encrypted on save and never put into the page again (an empty field keeps it);
/// an SSH key pair is made here on request and its public key shown to copy. The pinned host key of a server can be forgotten. A connector (mailbox, WhatsApp,
/// web, browser) brings its own fields (<see cref="IConnector.Fields"/>, drawn by the page) and a Test button; a WhatsApp number shows its webhook.
/// </summary>
public class EditModel : PageModel
{
    private readonly CredentialService _credentials;
    private readonly AgentService _agents;
    private readonly ActivityService _activity;
    private readonly SystemConfigService _config;

    public EditModel(CredentialService credentials, AgentService agents, ActivityService activity, SystemConfigService config)
    {
        _credentials = credentials;
        _agents = agents;
        _activity = activity;
        _config = config;
    }

    /// <summary>The connectors, for the select of kinds and their fields.</summary>
    public ConnectorRegistry Connectors => _credentials.Connectors;

    /// <summary>The address of MatAi as Meta reaches it (the webhook of a WhatsApp number).</summary>
    public string PublicBase { get; private set; } = string.Empty;

    [BindProperty(SupportsGet = true, Name = "id")]
    public long? Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id is not null;

    public Credential? Current { get; private set; }

    /// <summary>The agents the credential is granted to.</summary>
    public IReadOnlyList<Agent> Agents { get; private set; } = [];

    public class InputModel
    {
        public CredentialKind Kind { get; set; } = CredentialKind.SshKey;

        [Required(ErrorMessage = "Please enter a name.")]
        [StringLength(64)]
        public string Name { get; set; } = string.Empty;

        [StringLength(500)]
        public string? Note { get; set; }

        [StringLength(255)]
        public string? Host { get; set; }

        public int? Port { get; set; }

        [StringLength(128)]
        public string? Username { get; set; }

        /// <summary>SSH key: keep, generate or paste.</summary>
        public string KeyMode { get; set; } = "generate";

        public string? PrivateKey { get; set; }

        public string? Passphrase { get; set; }

        public string? Password { get; set; }

        [StringLength(500)]
        public string? BaseUrl { get; set; }

        [StringLength(100)]
        public string? HeaderName { get; set; }

        [StringLength(40)]
        public string? Scheme { get; set; } = "Bearer";

        public string? Token { get; set; }

        /// <summary>A connector's fields by their keys (its secrets among them, never filled in by the page).</summary>
        public Dictionary<string, string?> Settings { get; set; } = [];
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
            Kind = Current.Kind,
            Name = Current.Name,
            Note = Current.Note,
            Host = Current.Host,
            Port = Current.Port,
            Username = Current.Username,
            KeyMode = "keep",
            BaseUrl = Current.BaseUrl,
            HeaderName = Current.HeaderName,
            Scheme = Current.Scheme,
            Settings = ConnectorSettings.Of(Current).Values.ToDictionary(v => v.Key, v => (string?)v.Value),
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

        var kind = Current?.Kind ?? Input.Kind;
        var connector = Connectors.For(kind);
        var secret = kind switch
        {
            CredentialKind.SshKey => Input.KeyMode == "paste" ? Input.PrivateKey : null,
            CredentialKind.SshPassword => Input.Password,
            _ when connector is not null => null,
            _ => Input.Token,
        };
        var input = new CredentialInput(Input.Name, kind, Input.Host, Input.Port, Input.Username, Input.BaseUrl, Input.HeaderName, Input.Scheme ?? string.Empty, secret,
            Input.Passphrase, kind == CredentialKind.SshKey && Input.KeyMode == "generate", Input.Note, connector is null ? null : Input.Settings);
        var (credential, errors) = await _credentials.SaveAsync(Id, input, HttpContext.RequestAborted);
        if (credential is null)
        {
            foreach (var (key, message) in errors)
            {
                var field = key switch
                {
                    "Secret" => kind switch { CredentialKind.SshKey => "PrivateKey", CredentialKind.SshPassword => "Password", _ => "Token" },
                    _ when connector?.Fields.Any(f => f.Key == key) == true => $"Settings[{key}]",
                    _ => key,
                };
                ModelState.AddModelError(field.Length == 0 ? string.Empty : "Input." + field, message);
            }

            // A secret never goes back into the page.
            Input.PrivateKey = Input.Passphrase = Input.Password = Input.Token = null;
            foreach (var field in connector?.Fields.Where(f => f.Type == ConnectorFieldType.Secret) ?? [])
            {
                Input.Settings.Remove(field.Key);
            }

            return Page();
        }

        var made = input.Generate ? " (a new key pair)" : string.Empty;
        await _activity.WriteAsync(ActivityKind.CredentialChanged, User.GetUsername(), $"Credential {credential.Name} {(Id is null ? "created" : "changed")}{made}", ct: HttpContext.RequestAborted);
        if (credential.Kind == CredentialKind.SshKey && (input.Generate || Id is null))
        {
            TempData["StatusMessage"] = "Saved. Copy the public key into the server's authorized_keys.";
            return RedirectToPage("/Credentials/Edit", new { id = credential.Id });
        }

        if (credential.IsConnector)
        {
            TempData["StatusMessage"] = credential.Kind == CredentialKind.WhatsApp && Id is null
                ? "Saved. Enter the webhook below at Meta, then test the number."
                : "Saved. Test it with the button below.";
            return RedirectToPage("/Credentials/Edit", new { id = credential.Id });
        }

        TempData["StatusMessage"] = "Saved.";
        return RedirectToPage("/Credentials/Index");
    }

    /// <summary>Tests a connector with what is stored (it signs in, connects, asks Meta …) and says what it found.</summary>
    public async Task<IActionResult> OnPostTestAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        var test = await _credentials.TestAsync(Current.Id, HttpContext.RequestAborted);
        TempData["StatusMessage"] = test?.Message ?? "This credential has no test.";
        if (test is not { Ok: true })
        {
            TempData["IsError"] = true;
        }

        return RedirectToPage("/Credentials/Edit", new { id = Current.Id });
    }

    public async Task<IActionResult> OnPostForgetHostKeyAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        await _credentials.ForgetHostKeyAsync(Current.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.CredentialChanged, User.GetUsername(), $"Host key of {Current.Name} forgotten", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = "The host key is forgotten. The next connection pins the key the server shows.";
        return RedirectToPage("/Credentials/Edit", new { id = Current.Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        await PrepareAsync();
        if (Current is null)
        {
            return NotFound();
        }

        if (!await _credentials.DeleteAsync(Current.Id, HttpContext.RequestAborted))
        {
            TempData["StatusMessage"] = $"{Current.Name} belongs to a binding: it goes when the binding is removed (in the Connections area or by {Current.ManagedBy}).";
            TempData["IsError"] = true;
            return RedirectToPage("/Credentials/Edit", new { id = Current.Id });
        }

        await _activity.WriteAsync(ActivityKind.CredentialChanged, User.GetUsername(), $"Credential {Current.Name} deleted", ct: HttpContext.RequestAborted);
        TempData["StatusMessage"] = $"{Current.Name} deleted.";
        return RedirectToPage("/Credentials/Index");
    }

    private async Task PrepareAsync()
    {
        var publicUrl = (await _config.GetAsync(HttpContext.RequestAborted)).PublicUrl;
        PublicBase = (publicUrl ?? $"{Request.Scheme}://{Request.Host}{Request.PathBase}").TrimEnd('/');
        if (Id is not null)
        {
            Current = await _credentials.FindAsync(Id.Value, HttpContext.RequestAborted);
            if (Current is not null)
            {
                Agents = (await _agents.ListAsync(HttpContext.RequestAborted)).Where(a => a.Credentials.Any(g => g.CredentialId == Current.Id)).ToList();
            }
        }
    }
}

/// <summary>What the partial of a connector's fields needs: the connector, the values to show, and whether its secrets are stored already.</summary>
public sealed record ConnectorForm(IConnector Connector, IReadOnlyDictionary<string, string?> Values, bool HasSecret, bool HasSecret2);
