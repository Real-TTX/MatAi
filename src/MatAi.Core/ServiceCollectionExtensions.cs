using MatAi.Core.Activity;
using MatAi.Core.Assistants;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Gateway;
using MatAi.Core.Maintenance;
using MatAi.Core.Providers;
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
        services.AddSingleton<GeminiAdapter>();
        services.AddSingleton<ProviderRegistry>();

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
        services.AddScoped<ConversationService>();
        services.AddScoped<AssistantService>();
        services.AddHostedService<MaintenanceWorker>();
        services.AddSingleton<UsageWriter>();
        services.AddHostedService(sp => sp.GetRequiredService<UsageWriter>());
        return services;
    }
}
