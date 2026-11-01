using System.Text.Json;
using System.Text.Json.Serialization;
using MatAi.Core;
using MatAi.Core.Activity;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Security;

namespace MatAi.Web.Api;

/// <summary>The key of the engine API: <c>MATAI_API_KEY</c>; null = the API answers 503.</summary>
public sealed record EngineApiOptions(string? Key)
{
    public const string KeyVariable = "MATAI_API_KEY";

    public static EngineApiOptions From(IConfiguration configuration)
        => new(string.IsNullOrWhiteSpace(configuration[KeyVariable]) ? null : configuration[KeyVariable]!.Trim());
}

/// <summary>
/// The engine API of MatAi for Mattiverse (<c>/api/v1</c>, the dialect of Mattiverse's docs/ENGINES.md): the status (where the OpenAI-compatible API is), the clients
/// of the apps (their keys, which virtual models they may use, their budget) and the one setting of a headless install. The header <c>X-Api-Key</c> is compared in
/// constant time with <c>MATAI_API_KEY</c>; without a configured key every call answers 503, a wrong or missing key 401, always <c>{"error": "..."}</c>. The cookie
/// of a session counts for nothing here. A key of a client is in an answer only when it was made now (created, or <c>renewSecret</c>).
/// </summary>
public static class EngineApi
{
    public const int ApiVersion = 1;
    public const string HeaderName = "X-Api-Key";

    /// <summary>camelCase, nulls written ("lastUsedUtc": null); the key of <see cref="ClientSaved"/> is left out when there is none.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>A client as the list shows it: never a key.</summary>
    public sealed record ClientView(
        string Id,
        string DisplayName,
        string? ManagedBy,
        IReadOnlyList<string>? AllowedAliases,
        long? MonthlyTokenBudget,
        long TokensThisMonth,
        DateTimeOffset? LastUsedUtc);

    /// <summary>The answer of <c>PUT /clients/{id}</c>: the key only when it was made now.</summary>
    public sealed record ClientSaved(string Id, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key, bool Created);

    public sealed record ClientBody(string? DisplayName, string? ManagedBy, List<string>? AllowedAliases, long? MonthlyTokenBudget, bool? RenewSecret);

    public sealed record SettingsBody(bool? SetupCompleted);

    public sealed record SettingsView(bool SetupCompleted);

    public static RouteGroupBuilder MapEngineApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/v1").AllowAnonymous().DisableAntiforgery().AddEndpointFilter(RequireKeyAsync).RequireRateLimiting(Infrastructure.RateLimits.Api);

        api.MapGet("/status", () => Results.Json(new
        {
            ok = true,
            app = Support.Ui.App.Id,
            version = AppVersion.Current,
            apiVersion = ApiVersion,
            openAiPath = "/v1",
        }, Json));

        api.MapGet("/clients", async (ClientService clients, UsageService usage, CancellationToken ct) =>
        {
            var tokens = await usage.TokensThisMonthByClientAsync(ct);
            return Results.Json((await clients.ListAsync(ct)).Select(c => View(c, tokens.GetValueOrDefault(c.Id))), Json);
        });

        api.MapPut("/clients/{id}", async (string id, HttpContext http, ClientService clients, ActivityService activity, CancellationToken ct) =>
        {
            if (await ReadAsync<ClientBody>(http, ct) is not { } body)
            {
                return Error(400, "The body must be JSON: {\"displayName\", \"managedBy\", \"allowedAliases\", \"monthlyTokenBudget\", \"renewSecret\"}.");
            }

            if (body.MonthlyTokenBudget is < 0)
            {
                return Error(400, "monthlyTokenBudget must be null or 0 and more.");
            }

            var result = await clients.UpsertApiAsync(id, body.DisplayName, body.ManagedBy, body.AllowedAliases, body.MonthlyTokenBudget, body.RenewSecret == true, ct);
            if (result.Client is null)
            {
                return Error(result.Status, result.Error ?? "The client cannot be saved.");
            }

            var what = result.Created ? "created" : result.Key is null ? "changed" : "changed, new key";
            await activity.WriteAsync(result.Key is null ? ActivityKind.ClientChanged : ActivityKind.ClientKeyIssued, Caller(body.ManagedBy), $"Client {id} {what} through the engine API", ct: ct);
            return Results.Json(new ClientSaved(result.Client.ApiId, result.Key, result.Created), Json, statusCode: result.Status);
        });

        api.MapDelete("/clients/{id}", async (string id, string? managedBy, ClientService clients, ActivityService activity, CancellationToken ct) =>
        {
            var (status, error) = await clients.DeleteApiAsync(id, managedBy, ct);
            if (error is not null)
            {
                return Error(status, error);
            }

            await activity.WriteAsync(ActivityKind.ClientChanged, Caller(managedBy), $"Client {id} deleted through the engine API", ct: ct);
            return Results.NoContent();
        });

        api.MapGet("/settings", async (HttpContext http, Infrastructure.SetupState setup, CancellationToken ct)
            => Results.Json(new SettingsView(await setup.IsDoneAsync(http.RequestServices, ct)), Json));

        api.MapPut("/settings", async (HttpContext http, Infrastructure.SetupState setup, SystemConfigService config, ActivityService activity, CancellationToken ct) =>
        {
            if (await ReadAsync<SettingsBody>(http, ct) is not { } body)
            {
                return Error(400, "The body must be JSON: {\"setupCompleted\": true}.");
            }

            if (body.SetupCompleted is { } completed)
            {
                await config.SetSetupCompletedAsync(completed, ct);
                setup.Reset();
                await activity.WriteAsync(ActivityKind.SettingsChanged, Caller(null), $"setupCompleted = {completed} through the engine API", ct: ct);
            }

            return Results.Json(new SettingsView(await setup.IsDoneAsync(http.RequestServices, ct)), Json);
        });

        return api;
    }

    private static ClientView View(Client client, long tokens) => new(
        client.ApiId,
        client.DisplayName,
        client.ManagedBy,
        client.AllowedList,
        client.MonthlyTokenBudget,
        tokens,
        client.LastUsedUtc is { } used ? new DateTimeOffset(DateTime.SpecifyKind(used, DateTimeKind.Utc)) : null);

    private static string Caller(string? managedBy) => "API" + (string.IsNullOrWhiteSpace(managedBy) ? string.Empty : $" ({managedBy})");

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, Json, statusCode: status);

    private static async Task<T?> ReadAsync<T>(HttpContext http, CancellationToken ct)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, Json, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>503 without a key, 401 for a wrong or missing one; the key is compared in constant time.</summary>
    private static async ValueTask<object?> RequireKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var key = http.RequestServices.GetRequiredService<EngineApiOptions>().Key;
        if (key is null)
        {
            return Error(503, $"The engine API is off: set {EngineApiOptions.KeyVariable}.");
        }

        if (!ClientKeys.FixedTimeEquals(http.Request.Headers[HeaderName].ToString(), key))
        {
            return Error(401, $"Send the key of the engine API as {HeaderName}.");
        }

        return await next(context);
    }
}
