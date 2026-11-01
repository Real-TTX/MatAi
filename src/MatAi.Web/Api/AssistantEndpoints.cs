using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Assistants;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;

namespace MatAi.Web.Api;

/// <summary>
/// What a visitor of a public assistant calls (anonymous, from the assistant's own page <c>/a/{slug}</c>, also inside the widget's frame):
/// <c>GET /a/{slug}/api/challenge</c> and <c>POST /a/{slug}/api/solve</c> (the simple question, when the assistant asks one), and <c>POST /a/{slug}/api/chat</c>
/// (the conversation so far, kept in the visitor's browser; the answer as server-sent events). Only MatAi's own pages may call it (the <c>Origin</c>); the limits
/// per visitor, the length of a question, the number of turns and the monthly budget apply. Nothing is kept beyond what the assistant's settings say.
/// </summary>
public static class AssistantEndpoints
{
    public const string VisitorCookie = "matai_visitor";
    public const string PassHeader = "X-MatAi-Pass";

    public sealed record SolveBody(string? Token, string? Answer);

    public static void MapAssistantApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/a/{slug}/api").AllowAnonymous().DisableAntiforgery().RequireRateLimiting(Infrastructure.RateLimits.Public);

        api.MapGet("/challenge", async (string slug, HttpContext http, AssistantService assistants, SystemConfigService config, CancellationToken ct) =>
        {
            var assistant = await AvailableAsync(slug, assistants, config, ct);
            if (assistant is null)
            {
                return NotAvailable();
            }

            var challenge = assistants.NewChallenge(assistant);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { question = challenge.Question, token = challenge.Token });
        });

        api.MapPost("/solve", async (string slug, HttpContext http, AssistantService assistants, SystemConfigService config, CancellationToken ct) =>
        {
            var assistant = await AvailableAsync(slug, assistants, config, ct);
            if (assistant is null)
            {
                return NotAvailable();
            }

            if (!SameOrigin(http))
            {
                return Results.Json(new { error = "Not from this site." }, statusCode: StatusCodes.Status403Forbidden);
            }

            SolveBody? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<SolveBody>(http.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
            }
            catch (JsonException)
            {
                body = null;
            }

            var pass = assistants.Solve(assistant, body?.Token, body?.Answer);
            return pass is null
                ? Results.Json(new { error = "That is not right. Try the new question." }, statusCode: StatusCodes.Status400BadRequest)
                : Results.Json(new { pass });
        });

        api.MapPost("/chat", async (string slug, HttpContext http, AssistantService assistants, SystemConfigService config, GatewayService gateway, CancellationToken ct) =>
        {
            var assistant = await AvailableAsync(slug, assistants, config, ct);
            if (assistant is null)
            {
                return NotAvailable();
            }

            if (!SameOrigin(http))
            {
                return Results.Json(new { error = "Not from this site." }, statusCode: StatusCodes.Status403Forbidden);
            }

            if (assistant.RequireChallenge && !assistants.IsPass(assistant, http.Request.Headers[PassHeader].ToString()))
            {
                return Results.Json(new { error = "Answer the question first.", challenge = true }, statusCode: StatusCodes.Status403Forbidden);
            }

            JsonNode? body;
            try
            {
                body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                body = null;
            }

            var (messages, question, invalid) = AssistantService.VisitorMessages(assistant, body);
            if (messages is null)
            {
                return Results.Json(new { error = invalid }, statusCode: StatusCodes.Status400BadRequest);
            }

            var visitor = new Visitor(http.Connection.RemoteIpAddress?.ToString() ?? "unknown", VisitorId(http));
            var request = new JsonObject { ["model"] = assistant.VirtualModel, ["messages"] = messages };
            var (call, error) = await gateway.PrepareChatAsync(GatewayCaller.ForAssistant(assistant), request, AssistantService.VisitorLimits(assistant, visitor), ct);
            if (call is null)
            {
                if (error!.RetryAfterSeconds is { } retry)
                {
                    http.Response.Headers.RetryAfter = retry.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                // A visitor sees why in plain words, never the inner workings (budgets, models).
                var message = error.Status switch
                {
                    429 when error.Code == "insufficient_quota" => "The assistant has answered enough questions for this month. Please try again next month.",
                    429 => "That was a lot of questions at once. Please wait a moment.",
                    _ => "The assistant is not available right now.",
                };
                return Results.Json(new { error = message }, statusCode: error.Status == 429 ? 429 : 503);
            }

            var sse = new Sse(http.Response);
            var outcome = await gateway.StreamAsync(
                call,
                () => sse.StartAsync(),
                chunk => chunk["choices"]?[0]?["delta"]?["content"] is JsonValue piece && piece.TryGetValue<string>(out var text) && text.Length > 0
                    ? sse.WriteAsync(new JsonObject { ["type"] = "delta", ["text"] = text })
                    : Task.CompletedTask,
                ct);

            if (outcome.Error is null && outcome.Text.Length > 0)
            {
                await assistants.KeepAsync(assistant, visitor, question!, outcome.Text);
            }

            await sse.WriteAsync(outcome.Error is null
                ? new JsonObject { ["type"] = "done" }
                : new JsonObject { ["type"] = "error", ["message"] = "The assistant could not answer. Please try again later." });
            return Results.Empty;
        });
    }

    /// <summary>The assistant of the address when visitors may use it (it is public and the assistants are on), else null.</summary>
    public static async Task<Assistant?> AvailableAsync(string slug, AssistantService assistants, SystemConfigService config, CancellationToken ct)
    {
        if (!AssistantService.IsValidSlug(slug) || !(await config.GetAsync(ct)).AssistantsEnabled)
        {
            return null;
        }

        var assistant = await assistants.FindBySlugAsync(slug, ct);
        return assistant is { Public: true } ? assistant : null;
    }

    /// <summary>The visitor's random id (a cookie of the assistant pages); a new visitor gets one.</summary>
    public static string? VisitorId(HttpContext http)
    {
        var id = http.Request.Cookies[VisitorCookie];
        if (id is { Length: 32 } && id.All(char.IsAsciiHexDigit))
        {
            return id;
        }

        id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        http.Response.Cookies.Append(VisitorCookie, id, new CookieOptions
        {
            HttpOnly = true,
            Path = "/a",
            MaxAge = TimeSpan.FromDays(30),
            IsEssential = true,
            // Inside the widget's frame on another site the cookie is a third-party one: it needs None and Secure (a browser that blocks it still has the address limit).
            SameSite = http.Request.IsHttps ? SameSiteMode.None : SameSiteMode.Lax,
            Secure = http.Request.IsHttps,
        });
        return null;
    }

    /// <summary>A browser sends <c>Origin</c> with every POST of a script: it must be MatAi's own address (the page or the widget's frame).</summary>
    private static bool SameOrigin(HttpContext http)
    {
        var origin = http.Request.Headers.Origin.ToString();
        return string.IsNullOrEmpty(origin)
               || string.Equals(origin, $"{http.Request.Scheme}://{http.Request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    private static IResult NotAvailable() => Results.Json(new { error = "This assistant is not available." }, statusCode: StatusCodes.Status404NotFound);
}
