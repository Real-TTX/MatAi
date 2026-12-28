using MatAi.Core.Activity;
using MatAi.Core.Agents;
using MatAi.Core.Assistants;
using MatAi.Core.Automations;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Connectors;
using MatAi.Core.Connectors.Browser;
using MatAi.Core.Connectors.Events;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Data;
using MatAi.Core.Files;
using MatAi.Core.Gateway;
using MatAi.Core.Mail;
using MatAi.Core.Maintenance;
using MatAi.Core.Providers;
using MatAi.Core.Providers.ChatGpt;
using MatAi.Core.Security;
using MatAi.Core.Users;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatAi.Core;

/// <summary>
/// Registers the services of MatAi. The host adds what needs its configuration: the <c>MatAiDbContext</c> (connection string), Data Protection, the options,
/// <c>AppPaths</c> and <c>ICurrentUserAccessor</c>.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMatAiCore(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<JsonConfigStore>();
        services.AddSingleton<SystemConfigService>();
        services.AddSingleton<RateCounter>();

        // The providers: one named client without its own timeout (the gateway cancels per attempt; a stream may run long).
        services.AddHttpClient(ProviderHttp.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<OpenAiAdapter>();
        services.AddSingleton<AnthropicAdapter>();

        // A ChatGPT account (the device sign-in and the Codex backend): its own client, the login states per profile, the renewal on its own. The host may
        // register other ChatGptEndpoints (a test's stand-in) before or after this.
        services.AddHttpClient(ChatGptAccounts.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.TryAddSingleton(ChatGptEndpoints.Default);
        services.AddSingleton<ChatGptAccounts>();
        services.AddSingleton<IChatGptAccountSource>(sp => sp.GetRequiredService<ChatGptAccounts>());
        services.AddSingleton<ChatGptAdapter>();
        services.AddHostedService<ChatGptRefreshWorker>();
        services.AddSingleton<GeminiAdapter>();
        services.AddSingleton<ProviderRegistry>();

        // The tools of the agents: a client that never follows a redirect (a token must not go to another address), SSH and MCP.
        services.AddHttpClient(HttpToolRunner.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<ISshRunner, SshNetRunner>();
        services.TryAddSingleton<IMcpConnector, McpConnector>();
        services.AddSingleton<HttpToolRunner>();

        // The connectors of the vault (docs/ARCHITECTURE.md "Connectors"): a mailbox (IMAP and SMTP), WhatsApp (Meta's Cloud API), the web (pages and a SearXNG),
        // a headless Chrome. The web tools connect only where their policy allows (SafeWebHandler checks the address it connects to); the tests put in fakes.
        services.AddHttpClient(SafeWebHandler.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(SafeWebHandler.Create);
        services.AddHttpClient(WhatsAppClient.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.TryAddSingleton<IMailboxClient, MailboxClient>();
        services.TryAddSingleton<IWhatsAppClient, WhatsAppClient>();
        services.TryAddSingleton<IWebReader, WebReader>();
        services.TryAddSingleton<IBrowserDriver, CdpBrowserDriver>();
        services.AddSingleton<IConnector, MailConnector>();
        services.AddSingleton<IConnector, WhatsAppConnector>();
        services.AddSingleton<IConnector, WebConnector>();
        services.AddSingleton<IConnector, BrowserConnector>();
        services.AddSingleton<ConnectorRegistry>();
        services.AddSingleton<ConnectorSignal>();
        services.AddScoped<IConnectorReplier, ConnectorReplier>();
        services.TryAddScoped<IAutomationAttachments, NoAutomationAttachments>();
        services.AddScoped<ConnectorEventService>();
        services.AddHostedService<ConnectorWorker>();

        // The mail (the reports of the automations) through MatSMTP: the host registers a MailServer when MATSMTP_* is set; without one nothing is sent.
        services.TryAddSingleton(new PublicAddress(null));
        services.TryAddSingleton<IMailSender>(sp => new SmtpMailSender(sp.GetService<MailServer>(), sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SmtpMailSender>>()));

        services.AddScoped<DatabaseService>();
        services.AddScoped<UserService>();
        services.AddScoped<SessionService>();
        services.AddScoped<ActivityService>();
        services.AddScoped<ProfileService>();
        services.AddScoped<VirtualModelService>();
        services.AddScoped<ClientService>();
        services.AddScoped<PolicyService>();
        services.AddScoped<UsageService>();
        services.AddScoped<LimitService>();
        services.AddScoped<GatewayService>();
        services.AddScoped<ChatFileService>();
        services.AddScoped<ConversationService>();
        services.AddScoped<ConversationContext>();
        services.AddScoped<AssistantService>();
        services.AddScoped<CredentialService>();
        services.AddScoped<AgentService>();
        services.AddScoped<AgentRunner>();
        services.AddScoped<ToolRunService>();
        services.AddScoped<AutomationService>();
        services.AddSingleton<AutomationQueue>();
        services.AddHostedService<AutomationWorker>();
        services.AddHostedService<MaintenanceWorker>();
        services.AddSingleton<UsageWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<UsageWriter>());
        return services;
    }
}
