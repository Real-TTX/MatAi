using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Security;
using MatAi.Core.Users;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using QRCoder;

namespace MatAi.Web.Pages.Account;

/// <summary>
/// The optional second step of the own account: an authenticator app (TOTP). Setting it up shows a QR code; the new secret travels only in a field protected
/// with Data Protection (never in plain text in the page's state) and is saved when a code of the app fits. Switching it off needs the password.
/// </summary>
public class SecurityModel : PageModel
{
    private readonly UserService _users;
    private readonly ActivityService _activity;
    private readonly SystemConfigService _config;
    private readonly IDataProtector _protector;

    public SecurityModel(UserService users, ActivityService activity, SystemConfigService config, IDataProtectionProvider protection)
    {
        _users = users;
        _activity = activity;
        _config = config;
        _protector = protection.CreateProtector("MatAi.Account.TotpSetup.v1");
    }

    public User? Me { get; private set; }

    /// <summary>The secret being set up, shown in groups for typing; the QR code of it.</summary>
    public string? SetupSecret { get; private set; }

    public string? SetupQr { get; private set; }

    [BindProperty]
    public string? ProtectedSecret { get; set; }

    [BindProperty]
    public string? Code { get; set; }

    [BindProperty]
    public string? CurrentPassword { get; set; }

    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Me = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        return Me is null ? NotFound() : Page();
    }

    public async Task<IActionResult> OnPostStartAsync()
    {
        Me = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (Me is null)
        {
            return NotFound();
        }

        await ShowSetupAsync(Totp.NewSecret());
        return Page();
    }

    public async Task<IActionResult> OnPostEnableAsync()
    {
        Me = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (Me is null)
        {
            return NotFound();
        }

        string secret;
        try
        {
            secret = _protector.Unprotect(ProtectedSecret ?? string.Empty);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return RedirectToPage();
        }

        if (!await _users.EnableTwoFactorAsync(Me.Id, secret, Code ?? string.Empty, HttpContext.RequestAborted))
        {
            ErrorMessage = "The code does not fit. Check the time of the phone and enter the newest code.";
            await ShowSetupAsync(secret);
            return Page();
        }

        await _activity.WriteAsync(ActivityKind.TwoFactorChanged, Me.Username, "Authenticator app on", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
        TempData["StatusMessage"] = "The second step is on.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostDisableAsync()
    {
        Me = await _users.FindAsync(User.GetUserId()!.Value, HttpContext.RequestAborted);
        if (Me is null)
        {
            return NotFound();
        }

        if (Me.PasswordHash is not null && !await _users.VerifyPasswordAsync(Me.Id, CurrentPassword ?? string.Empty, HttpContext.RequestAborted))
        {
            ErrorMessage = "The password is not right.";
            return Page();
        }

        await _users.DisableTwoFactorAsync(Me.Id, HttpContext.RequestAborted);
        await _activity.WriteAsync(ActivityKind.TwoFactorChanged, Me.Username, "Authenticator app off", HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted);
        TempData["StatusMessage"] = "The second step is off.";
        return RedirectToPage();
    }

    /// <summary>The secret in groups of four, easier to type into an app by hand.</summary>
    public static string Grouped(string secret) => string.Join(' ', secret.Chunk(4).Select(c => new string(c)));

    private async Task ShowSetupAsync(string secret)
    {
        SetupSecret = secret;
        ProtectedSecret = _protector.Protect(secret);
        var issuer = (await _config.GetAsync(HttpContext.RequestAborted)).InstanceName;
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(Totp.KeyUri(issuer, Me!.Username, secret), QRCodeGenerator.ECCLevel.M);
        var svg = new SvgQRCode(data).GetGraphic(6);
        SetupQr = "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg));
    }
}
