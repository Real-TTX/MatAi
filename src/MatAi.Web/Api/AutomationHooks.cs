using System.Text;
using System.Text.Json;
using MatAi.Core.Automations;
using MatAi.Core.Entities;

namespace MatAi.Web.Api;

/// <summary>
/// The webhook of an automation: <c>POST /hooks/automations/{id}</c> with its token (<c>Authorization: Bearer mah-…</c> or <c>X-MatAi-Token</c>) starts a run; a
/// message from another app is such a call. The body is the run's input: text, or JSON (<c>{"input": "…"}</c> gives that text, any other JSON goes along as it is),
/// at most 16,000 characters. Answers <c>202</c> with the run's id, <c>401</c> for a wrong token, <c>404</c> for an automation that does not exist or takes no
/// webhook, <c>409</c> while a run of it is open. Limited per address like the public assistants.
/// </summary>
public static class AutomationHooks
{
    public static void MapAutomationHooks(this IEndpointRouteBuilder app)
    {
        app.MapPost("/hooks/automations/{id:long}", async (HttpContext http, long id, AutomationService automations, CancellationToken ct) =>
        {
            var token = http.Request.Headers.Authorization.ToString() is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth["Bearer ".Length..].Trim()
                : http.Request.Headers["X-MatAi-Token"].ToString();
            var known = await automations.FindAsync(id, ct);
            if (known is not { WebhookEnabled: true, Enabled: true })
            {
                return Results.Json(new { error = "There is no automation with a webhook here." }, statusCode: StatusCodes.Status404NotFound);
            }

            if (await automations.ForWebhookAsync(id, token, ct) is null)
            {
                return Results.Json(new { error = "The token is wrong." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var input = await ReadInputAsync(http, ct);
            var (run, error) = await automations.StartAsync(id, AutomationStart.Webhook, input, ct: ct);
            return run is null
                ? Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict)
                : Results.Json(new { run = run.Id, status = "queued" }, statusCode: StatusCodes.Status202Accepted);
        })
        .AllowAnonymous()
        .DisableAntiforgery()
        .RequireRateLimiting(Infrastructure.RateLimits.Public);
    }

    /// <summary>The body as text (cut at the limit); from a JSON object its <c>input</c> when that is a text.</summary>
    private static async Task<string?> ReadInputAsync(HttpContext http, CancellationToken ct)
    {
        var buffer = new char[AutomationService.MaxInput + 1];
        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await reader.ReadAsync(buffer.AsMemory(read), ct)) > 0)
        {
            read += n;
        }

        var text = new string(buffer, 0, Math.Min(read, AutomationService.MaxInput)).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text.StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(text);
                if (json.RootElement.TryGetProperty("input", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }
            catch (JsonException)
            {
                // Not JSON after all: the text goes along.
            }
        }

        return text;
    }
}
