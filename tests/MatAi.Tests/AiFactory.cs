using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Api;
using MatAi.Web.Infrastructure;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MatAi.Tests;

/// <summary>
/// The whole site in memory on its own empty data folder, in Development (so the account <c>admin@example.com</c> / <c>Start12345</c> exists), with the engine key
/// <see cref="EngineKey"/> and the platform key <see cref="PlatformKey"/>. The providers are <see cref="FakeProvider"/>: nothing leaves the machine. The tests run one
/// after another (the program reads its settings from the environment while it starts); the folder is removed at the end.
/// </summary>
public class AiFactory : WebApplicationFactory<Program>
{
    public const string EngineKey = "engine-key-0123456789abcdef";
    public const string PlatformApiKey = "platform-key-0123456789abcdef";

    /// <summary>The key MatIdentity signs with in the tests (made here, no network): it is in the keys of the fixed OpenID configuration.</summary>
    public static readonly SigningCredentials IdentityKey = new(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256);

    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "matai-tests-" + Guid.NewGuid().ToString("N")[..10]);

    /// <summary>OpenAI for the ChatGPT accounts of this site (the sign-in and the Codex backend).</summary>
    public FakeChatGpt ChatGpt { get; } = new();

    /// <summary><c>MATAI_API_KEY</c>; null: the engine API is off.</summary>
    protected virtual string? ApiKey => EngineKey;

    /// <summary><c>MAT_API_KEY</c>; null: the engine key serves the platform endpoints too.</summary>
    protected virtual string? PlatformKey => PlatformApiKey;

    /// <summary><c>MATAI_ADMIN_PASSWORD</c>: a headless install.</summary>
    protected virtual string? AdminPassword => null;

    /// <summary><c>MATIDENTITY_AUTHORITY</c>: the sign-in through MatIdentity (one that does not need to run).</summary>
    protected virtual string? Authority => null;

    protected virtual string Environment => "Development";

    protected override IHost CreateHost(IHostBuilder builder)
    {
        Directory.CreateDirectory(DataDir);
        // Every factory sets every variable (also to nothing): the environment is shared by the factories that run one after the other.
        System.Environment.SetEnvironmentVariable("MatAi__DataPath", DataDir);
        System.Environment.SetEnvironmentVariable(EngineApiOptions.KeyVariable, ApiKey);
        System.Environment.SetEnvironmentVariable(MatPlatformSettings.ApiKeyVariable, PlatformKey);
        System.Environment.SetEnvironmentVariable(DbBootstrapper.AdminPasswordVariable, AdminPassword);
        System.Environment.SetEnvironmentVariable(MatPlatformSettings.AuthorityVariable, Authority);
        System.Environment.SetEnvironmentVariable(MatPlatformSettings.ClientIdVariable, null);
        System.Environment.SetEnvironmentVariable(MatPlatformSettings.ClientSecretVariable, Authority is null ? null : "test-secret");
        System.Environment.SetEnvironmentVariable(MatPlatformSettings.InternalUrlVariable, null);
        // All requests of the tests come from one address: the limits per address would stop them.
        System.Environment.SetEnvironmentVariable("MatAi__RateLimits__SignIn", "100000");
        System.Environment.SetEnvironmentVariable("MatAi__RateLimits__Api", "100000");
        System.Environment.SetEnvironmentVariable("MatAi__RateLimits__Public", "100000");
        System.Environment.SetEnvironmentVariable("MatAi__RateLimits__Upload", "100000");
        return base.CreateHost(builder);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        // The tools of the agents and the mail reach no server: SSH, MCP and the mail are fakes that record what they were asked.
        builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Agents.ISshRunner>(FakeSsh.Instance));
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Agents.IMcpConnector>(FakeMcp.Instance));
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Mail.IMailSender>(FakeMail.Instance));
            // The connectors reach no mailbox, no Meta, no web and no browser: fakes that record what they were asked.
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Connectors.Mail.IMailboxClient>(FakeMailbox.Instance));
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Connectors.WhatsApp.IWhatsAppClient>(FakeWhatsApp.Instance));
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Connectors.Web.IWebReader>(FakeWeb.Instance));
            services.Replace(ServiceDescriptor.Singleton<MatAi.Core.Connectors.Browser.IBrowserDriver>(FakeBrowser.Instance));

            // A ChatGPT account signs in at and calls the fake OpenAI (never a real account); a code is asked for every second.
            services.Replace(ServiceDescriptor.Singleton(new MatAi.Core.Providers.ChatGpt.ChatGptEndpoints(FakeChatGpt.Issuer, FakeChatGpt.Backend, 1)));
            services.AddHttpClient(MatAi.Core.Providers.ChatGpt.ChatGptAccounts.ClientName).ConfigurePrimaryHttpMessageHandler(() => ChatGpt);
        });
        if (Authority is not { } authority)
        {
            return;
        }

        // A fixed OpenID configuration: no MatIdentity has to run.
        var configuration = new OpenIdConnectConfiguration
        {
            Issuer = authority,
            AuthorizationEndpoint = authority + "/connect/authorize",
            TokenEndpoint = authority + "/connect/token",
            EndSessionEndpoint = authority + "/connect/logout",
        };
        configuration.SigningKeys.Add(IdentityKey.Key);
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, options =>
            {
                options.Configuration = configuration;
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
            services.PostConfigure<JwtBearerOptions>(MatApiAccess.BearerScheme, options =>
            {
                options.Configuration = configuration;
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
        });
    }

    /// <summary>A client that keeps cookies and does not follow redirects (the tests look at each step).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>A client with the engine key in <c>X-Api-Key</c>.</summary>
    public HttpClient Engine(string? key = EngineKey)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (key is not null)
        {
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
        }

        return client;
    }

    /// <summary>A client of the OpenAI-compatible API with <c>Authorization: Bearer</c>.</summary>
    public HttpClient OpenAi(string? key)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (key is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return client;
    }

    /// <summary>Signs a person in through the form (with its anti-forgery token) and returns where the form sends the browser.</summary>
    public static async Task<string> SignInAsync(HttpClient browser, string username = DevAccount.Username, string password = DevAccount.Password)
    {
        var response = await PostFormAsync(browser, "/Account/Login?local=1", new Dictionary<string, string> { ["Input.Username"] = username, ["Input.Password"] = password });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    /// <summary>A browser signed in as the development account (an administrator).</summary>
    public async Task<HttpClient> AdminAsync()
    {
        var browser = Browser();
        await SignInAsync(browser);
        return browser;
    }

    /// <summary>Opens <paramref name="page"/> (for its anti-forgery token) and posts <paramref name="fields"/> to <paramref name="action"/> (default: the page itself).</summary>
    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient browser, string page, Dictionary<string, string> fields, string? action = null)
    {
        var token = await TokenAsync(browser, page);
        fields["__RequestVerificationToken"] = token;
        return await browser.PostAsync(action ?? page, new FormUrlEncodedContent(fields));
    }

    /// <summary>The anti-forgery token of a page.</summary>
    public static async Task<string> TokenAsync(HttpClient browser, string page)
    {
        var form = await browser.GetStringAsync(page);
        var token = Regex.Match(form, @"name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)""").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(token), "The page has no form: " + page);
        return token;
    }

    /// <summary>Runs <paramref name="work"/> with the services of a new scope.</summary>
    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    public Task WithScopeAsync(Func<IServiceProvider, Task> work) => WithScopeAsync<bool>(async sp => { await work(sp); return true; });

    /// <summary>A profile that points to the fake provider (<paramref name="mode"/>: openai, anthropic, gemini, down, limited, bad, broken).</summary>
    public async Task<Profile> ProfileAsync(string tag, string mode, ProviderKind kind = ProviderKind.OpenAiCompatible, string? key = "sk-test-secret-key")
    {
        var fake = await FakeProvider.InstanceAsync();
        var baseUrl = kind switch
        {
            ProviderKind.Anthropic or ProviderKind.Gemini or ProviderKind.AzureOpenAi => fake.Url(tag, mode),
            _ => fake.Url(tag, mode, "/v1"),
        };
        return await WithScopeAsync(async sp =>
        {
            var (profile, errors) = await sp.GetRequiredService<ProfileService>().SaveAsync(null, new ProfileInput($"{tag}-{mode}-{Guid.NewGuid():N}"[..40], kind, baseUrl, key, null, null, true));
            Assert.True(profile is not null, string.Join(", ", errors.Values));
            return profile!;
        });
    }

    /// <summary>A virtual model with the given routes (profile, real model) and settings.</summary>
    public Task<VirtualModel> ModelAsync(string name, IEnumerable<(Profile Profile, string Model)> routes, Func<VirtualModelInput, VirtualModelInput>? change = null, ModelKind kind = ModelKind.Chat)
        => WithScopeAsync(async sp =>
        {
            var input = new VirtualModelInput(name, null, kind, false, true, null, null, null, null, null, null, null, null, false, ChatAccess.Everyone,
                routes.Select(r => new RouteInput(r.Profile.Id, r.Model)).ToList());
            var (model, errors) = await sp.GetRequiredService<VirtualModelService>().SaveAsync(null, change?.Invoke(input) ?? input);
            Assert.True(model is not null, string.Join(", ", errors.Values));
            return model!;
        });

    /// <summary>A client and its key.</summary>
    public Task<(Client Client, string Key)> ClientAsync(string id, IReadOnlyList<string>? allowed = null, long? budget = null, int? perMinute = null, bool logPrompts = false)
        => WithScopeAsync(async sp =>
        {
            var (client, key, errors) = await sp.GetRequiredService<ClientService>().CreateAsync(new ClientInput(id, id, allowed, budget, perMinute, true, logPrompts));
            Assert.True(client is not null, string.Join(", ", errors.Values));
            return (client!, key!);
        });

    /// <summary>A unique tag for the requests and names of one test.</summary>
    public static string Tag() => "t" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>The data of the events of a server-sent stream (<c>data: ...</c>), [DONE] included.</summary>
    public static List<string> Events(string stream)
        => stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim()).Where(e => e.StartsWith("data: ", StringComparison.Ordinal)).Select(e => e[6..]).ToList();

    /// <summary>The JSON objects of a server-sent stream (without [DONE]).</summary>
    public static List<JsonObject> Objects(string stream) => Events(stream).Where(e => e != "[DONE]").Select(e => (JsonObject)JsonNode.Parse(e)!).ToList();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            Directory.Delete(DataDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // SQLite may still hold the file for a moment; the temp folder is cleaned by the system later.
        }
    }
}

/// <summary>The site without a key for the engine API.</summary>
public sealed class NoKeyFactory : AiFactory
{
    protected override string? ApiKey => null;

    protected override string? PlatformKey => null;
}

/// <summary>A headless install: <c>MATAI_ADMIN_PASSWORD</c>, in Production (no development account).</summary>
public sealed class SeededFactory : AiFactory
{
    public const string Password = "Seeded-Password-2026";

    protected override string? AdminPassword => Password;

    protected override string Environment => "Production";
}

/// <summary>The site with the sign-in through MatIdentity.</summary>
public sealed class IdentityFactory : AiFactory
{
    public const string IdentityAuthority = "http://identity.test";

    protected override string? Authority => IdentityAuthority;
}

/// <summary>The tests against the site run one after another (they share environment variables).</summary>
[CollectionDefinition(Name)]
public sealed class SiteCollection : ICollectionFixture<AiFactory>
{
    public const string Name = "site";
}

/// <summary>A fresh MatAi of its own: the standard models without a route, nothing else (for the first steps, which change the standard models).</summary>
public sealed class FreshFactory : AiFactory
{
}
