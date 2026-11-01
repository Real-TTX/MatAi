using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Users;

namespace MatAi.Web.Infrastructure;

/// <summary>
/// At start: removes a migration lock left behind by a stopped process, applies the migrations, makes the standard virtual models and the example prices on a fresh
/// database, seeds the administrator <c>admin</c> from <c>MATAI_ADMIN_PASSWORD</c> (a headless install by Mattiverse: no forced change, the setup is done) and the
/// account of a Development start.
/// </summary>
public static class DbBootstrapper
{
    public const string AdminPasswordVariable = "MATAI_ADMIN_PASSWORD";

    public static async Task InitializeAsync(IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;

        var database = provider.GetRequiredService<DatabaseService>();
        if (await database.ReleaseStaleMigrationLockAsync())
        {
            logger.LogWarning("Removed a migration lock left behind by a process that was stopped while it migrated the database.");
        }

        await database.MigrateAsync();
        await database.UseWriteAheadLogAsync();
        await provider.GetRequiredService<VirtualModelService>().EnsureStandardAsync();
        await provider.GetRequiredService<UsageService>().SeedPricesAsync();

        var users = provider.GetRequiredService<UserService>();
        var config = provider.GetRequiredService<SystemConfigService>();
        var adminPassword = configuration[AdminPasswordVariable];
        if (!string.IsNullOrEmpty(adminPassword))
        {
            if (UserService.CheckPassword(adminPassword, "admin") is { } problem)
            {
                logger.LogWarning("{Variable} is ignored: {Problem}", AdminPasswordVariable, problem);
            }
            else if (await users.CountAsync() == 0)
            {
                await users.CreateAsync("admin", "Administrator", null, adminPassword, UserRole.Admin, mustChangePassword: false);
                await config.SetSetupCompletedAsync(true);
                logger.LogWarning("Seeded the administrator 'admin' from {Variable}.", AdminPasswordVariable);
            }
        }

        // Local/dev only (never in Production): a ready-to-use account, so testing never touches the real administrator.
        if (provider.GetRequiredService<IHostEnvironment>().IsDevelopment() && !await users.UsernameExistsAsync(DevAccount.Username))
        {
            await users.CreateAsync(DevAccount.Username, "Admin", DevAccount.Username, DevAccount.Password, UserRole.Admin, mustChangePassword: false);
            logger.LogWarning("Seeded the local test account '{Username}' (Development only).", DevAccount.Username);
        }
    }
}

/// <summary>The ready-to-use account of a Development start (never in Production): its user name is also its e-mail address.</summary>
public static class DevAccount
{
    public const string Username = "admin@example.com";
    public const string Password = "Start12345";
}
