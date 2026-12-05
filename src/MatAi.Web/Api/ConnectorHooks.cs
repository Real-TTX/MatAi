using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Connectors;
using MatAi.Core.Connectors.Events;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Entities;

namespace MatAi.Web.Api;

/// <summary>
/// The webhook of a WhatsApp number of the vault (<c>/hooks/whatsapp/{id}</c>, the address entered at Meta): <c>GET</c> is Meta's check (the verify token of the
/// number, then the challenge back), <c>POST</c> a delivery signed with the app secret (<c>X-Hub-Signature-256</c>). The messages become events of the automations
/// that listen to the number; the answer is always <c>200</c> once the signature is right (Meta repeats a delivery that fails), <c>403</c> otherwise.
/// </summary>
public static class ConnectorHooks
{
    /// <summary>The largest delivery taken.</summary>
    public const int MaxBody = 1024 * 1024;

    public static void MapConnectorHooks(this IEndpointRouteBuilder app)
    {
        app.MapGet("/hooks/whatsapp/{id:long}", async (HttpContext http, long id, CredentialService credentials, CancellationToken ct) =>
        {
            var number = await credentials.UnlockConnectorAsync(id, CredentialKind.WhatsApp, ct);
            var expected = number is null ? null : ConnectorSettings.Of(number.Credential)["verifyToken"];
            var given = http.Request.Query["hub.verify_token"].ToString();
            if (expected is null || http.Request.Query["hub.mode"] != "subscribe"
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given)))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            return Results.Text(http.Request.Query["hub.challenge"].ToString(), "text/plain");
        })
        .AllowAnonymous()
        .RequireRateLimiting(Infrastructure.RateLimits.Public);

        app.MapPost("/hooks/whatsapp/{id:long}", async (HttpContext http, long id, CredentialService credentials, ConnectorEventService events, ILogger<ConnectorEventService> logger,
            CancellationToken ct) =>
        {
            var number = await credentials.UnlockConnectorAsync(id, CredentialKind.WhatsApp, ct);
            if (number is null)
            {
                return Results.NotFound();
            }

            var body = await ReadAsync(http.Request.Body, ct);
            if (body is null)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }

            if (!WhatsAppWebhook.IsSigned(body, http.Request.Headers["X-Hub-Signature-256"].ToString(), number.Secret2))
            {
                logger.LogWarning("A delivery to the WhatsApp webhook of {Credential} was not signed with its app secret", number.Credential.Name);
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            JsonNode? payload;
            try
            {
                payload = JsonNode.Parse(body);
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest();
            }

            await events.AcceptWhatsAppAsync(number.Credential, WhatsAppWebhook.Messages(payload), ct);
            return Results.Ok();
        })
        .AllowAnonymous()
        .DisableAntiforgery()
        .RequireRateLimiting(Infrastructure.RateLimits.Public);
    }

    /// <summary>The body as bytes (the signature is over them); null when it is larger than <see cref="MaxBody"/>.</summary>
    private static async Task<byte[]?> ReadAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBody)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
