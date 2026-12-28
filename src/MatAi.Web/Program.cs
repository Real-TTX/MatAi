using System.Net;
using MatAi.Core;
using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Api;
using MatAi.Web.Platform;
using MatPlatform;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;

// "docker HEALTHCHECK": the image has no curl, so the app checks itself and exits with 0 (healthy) or 1.
if (args.Contains("--healthcheck"))
{
    return await HealthCheck.RunAsync();
}

// The reader of a file from outside: this program once more, small and on its own (FileReader starts it).
if (args is [MatAi.Core.Files.FileReader.Command, ..])
{
    return MatAi.Core.Files.FileReader.Run(args);
}

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Configuration, the data folder
// ---------------------------------------------------------------------------
builder.Services.Configure<MatAiOptions>(builder.Configuration.GetSection(MatAiOptions.SectionName));
var configuredDataPath = builder.Configuration[$"{MatAiOptions.SectionName}:DataPath"];
var dataPath = !string.IsNullOrWhiteSpace(configuredDataPath) ? configuredDataPath : Path.Combine(builder.Environment.ContentRootPath, "App_Data");
var appPaths = new AppPaths(dataPath);
appPaths.EnsureCreated();
builder.Services.AddSingleton(appPaths);

// The keys of Data Protection live on the volume: cookies, the provider keys of the profiles and the TOTP secrets survive a restart.
builder.Services.AddDataProtection()
    .SetApplicationName("MatAi")
    .PersistKeysToFileSystem(new DirectoryInfo(appPaths.KeysPath));

builder.Services.AddDbContext<MatAiDbContext>(options => options.UseSqlite(appPaths.SqliteConnectionString));
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUserAccessor, HttpCurrentUserAccessor>();
builder.Services.AddSingleton<SetupState>();
builder.Services.AddSingleton<MatAi.Web.Support.Toolkit>();

// The mail through MatSMTP (the binding mail.smtp: MATSMTP_*, MatOS sets them) and the public address MatOS gives (MAT_PUBLIC_URL), for the links in the mail.
var smtp = MatSmtpSettings.From(builder.Configuration);
if (smtp.IsConfigured)
{
    builder.Services.AddSingleton(new MatAi.Core.Mail.MailServer(smtp.Host!, smtp.Port, smtp.Username, smtp.Password, smtp.FromAddress ?? "matai@" + smtp.Host,
        smtp.UseTls ? MatAi.Core.Mail.MailSecurity.Tls : smtp.UseStartTls ? MatAi.Core.Mail.MailSecurity.StartTls : MatAi.Core.Mail.MailSecurity.None));
}

builder.Services.AddSingleton(PublicAddress.From(builder.Configuration[MatPlatformSettings.PublicUrlVariable]));

// Where a ChatGPT account signs in and calls: OpenAI's addresses; the tests and the browser check point MatAi at a stand-in (MatAi__ChatGpt__Issuer, ...).
builder.Services.AddSingleton(MatAi.Core.Providers.ChatGpt.ChatGptEndpoints.From(builder.Configuration["MatAi:ChatGpt:Issuer"],
    builder.Configuration["MatAi:ChatGpt:BackendBase"], builder.Configuration["MatAi:ChatGpt:MinPollSeconds"]));
builder.Services.AddMatAiCore();
builder.Services.AddMatAiRateLimits(builder.Configuration);
builder.Services.AddAntiforgery(options => options.HeaderName = "RequestVerificationToken");

// The engine API for MatOS (/api/v1): its own key MATAI_API_KEY.
var engineApi = EngineApiOptions.From(builder.Configuration);
builder.Services.AddSingleton(engineApi);

// X-Forwarded-* only from a proxy that is known (the address decides the limits of the sign-in and of the public assistants): MatAi__TrustedProxies
// (addresses or networks, separated by commas), else loopback and the private networks a Docker proxy sits in.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    var trusted = builder.Configuration[$"{MatAiOptions.SectionName}:TrustedProxies"];
    var networks = string.IsNullOrWhiteSpace(trusted) ? ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"] : trusted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var network in networks)
    {
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network.Contains('/') ? network : network + (IPAddress.Parse(network).AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "/128" : "/32")));
    }
});

// ---------------------------------------------------------------------------
// The Mat platform contract (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions (MatPlatform, a copy in MatPlatform/;
// AiPlatform describes MatAi and supplies the values), and the optional sign-in through MatIdentity (MATIDENTITY_*). The key of the platform endpoints is
// MAT_API_KEY; without it the engine key MATAI_API_KEY serves there too.
// ---------------------------------------------------------------------------
if (string.IsNullOrWhiteSpace(builder.Configuration[MatPlatformSettings.ApiKeyVariable]) && engineApi.Key is { } engineKey)
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [MatPlatformSettings.ApiKeyVariable] = engineKey });
}

// Contract 2: MatAi provides ai.openai (a binding is a client of the gateway, AiBindings) and ai.tools (an MCP server of the vault, AiToolBindings) and consumes identity.oidc; the bindings MatAi consumes by hand live in the
// data folder. The Connections area (/Connections) is for the administrators; MatAi's pages are English, so is MatPlatform's part of them.
var platform = builder.AddMatPlatform<AiPlatform>(AiPlatform.Describe, o =>
{
    o.DataDirectory = appPaths.DataPath;
    o.ConnectionsAccess = async http => (await http.AuthenticateAsync(AuthConstants.CookieScheme)).Principal?.IsInRole(nameof(UserRole.Admin)) == true;
    o.UiLanguage = _ => "en";
});
builder.Services.AddScoped<IMatBindingHandler, AiBindings>();
builder.Services.AddScoped<IMatBindingHandler, AiToolBindings>();

builder.Services.AddAuthentication(AuthConstants.CookieScheme)
    .AddCookie(AuthConstants.CookieScheme, options =>
    {
        options.Cookie.Name = "matai.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/AccessDenied";
        // The session in the database decides how long a sign-in lasts; the cookie only has to outlive it.
        options.ExpireTimeSpan = TimeSpan.FromDays(SystemConfigService.MaxSessionDays);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = SessionValidation.ValidateAsync;
        // An API call of a signed-out script (and a picture of the chat) gets 401, not the sign-in page.
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/chat/api") || context.Request.Path.StartsWithSegments("/chat/files"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddCookie(SignInFlow.TwoFactorScheme, options =>
    {
        options.Cookie.Name = "matai.2fa";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
        options.SlidingExpiration = false;
    })
    // Sign-in through MatIdentity, only when MATIDENTITY_AUTHORITY is set (nothing changes without it).
    .AddMatIdentitySignIn<AiIdentityUsers>(platform, options =>
    {
        options.CookieScheme = AuthConstants.CookieScheme;
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthConstants.AdminPolicy, policy => policy.AddAuthenticationSchemes(AuthConstants.CookieScheme).RequireRole(nameof(UserRole.Admin)))
    // Backstop: any endpoint without an explicit policy still requires a signed-in person.
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder(AuthConstants.CookieScheme).RequireAuthenticatedUser().Build());

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Setup");
    options.Conventions.AllowAnonymousToPage("/Account/Login");
    options.Conventions.AllowAnonymousToPage("/Account/TwoFactor");
    options.Conventions.AllowAnonymousToPage("/Account/Logout");
    options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
    options.Conventions.AllowAnonymousToPage("/Error");
    options.Conventions.AllowAnonymousToPage("/StatusCode");
    options.Conventions.AllowAnonymousToFolder("/Public");
    // The start page is AI Chat, as in ChatGPT; the overview of the gateway is the administrators' /Overview.
    options.Conventions.AddPageRoute("/Chat/Index", string.Empty);
    foreach (var folder in new[] { "/Overview", "/Profiles", "/Models", "/Policies", "/Clients", "/Usage", "/Prices", "/Assistants", "/Agents", "/Automations", "/Credentials", "/Users", "/Activity", "/Connections", "/Settings" })
    {
        options.Conventions.AuthorizeFolder(folder, AuthConstants.AdminPolicy);
    }
})
.AddMvcOptions(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true);

var app = builder.Build();

// ---------------------------------------------------------------------------
// HTTP pipeline
// ---------------------------------------------------------------------------
app.UseForwardedHeaders();

// Numbers in forms and in the query string are always written the invariant way ("0.7"), whatever the culture of the machine.
var invariant = new[] { System.Globalization.CultureInfo.InvariantCulture };
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture(System.Globalization.CultureInfo.InvariantCulture),
    SupportedCultures = invariant,
    SupportedUICultures = invariant,
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

app.UseMiddleware<SecurityHeadersMiddleware>();
var staticContentTypes = new FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".webmanifest"] = "application/manifest+json";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticContentTypes,
    OnPrepareResponse = context =>
    {
        // Other sites load the widget: it may be read from anywhere, and a new version arrives within the hour.
        if (context.File.Name == "widget.js")
        {
            context.Context.Response.Headers.AccessControlAllowOrigin = "*";
            context.Context.Response.Headers.CacheControl = "public, max-age=3600";
        }
    },
});
app.UseStatusCodePagesWithReExecute("/StatusCode/{0}");
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<SetupGuardMiddleware>();
app.UseMiddleware<PasswordChangeGuardMiddleware>();
app.UseAuthorization();
app.MapRazorPages();

app.MapOpenAiApi();
app.MapEngineApi();
app.MapChatApi();
app.MapAssistantApi();
app.MapAutomationHooks();
app.MapConnectorHooks();
app.MapMatPlatform();

// The theme of the toolkit's button, kept with the account.
app.MapPost("/account/theme", async (HttpContext http, IAntiforgery antiforgery, UserService users, CancellationToken ct) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(http);
    }
    catch (AntiforgeryValidationException)
    {
        return Results.BadRequest();
    }

    var theme = http.Request.Form["theme"].ToString();
    if (http.User.GetUserId() is not { } id || theme is not ("system" or "light" or "dark"))
    {
        return Results.BadRequest();
    }

    var user = await users.SetThemeAsync(id, theme, ct);
    if (user is null)
    {
        return Results.NotFound();
    }

    await SignInFlow.RenewCookieAsync(http, user);
    return Results.NoContent();
}).RequireAuthorization().DisableAntiforgery();

await DbBootstrapper.InitializeAsync(app.Services, app.Configuration, app.Logger);

app.Run();
return 0;

/// <summary>The entry point, visible to the tests (WebApplicationFactory).</summary>
public partial class Program;
