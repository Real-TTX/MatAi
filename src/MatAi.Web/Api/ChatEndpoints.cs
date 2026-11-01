using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.Antiforgery;

namespace MatAi.Web.Api;

/// <summary>
/// What the chat page's script calls (signed in, with the anti-forgery token of the page): <c>POST /chat/api/send</c> asks a question (a new conversation when
/// there is none yet) and <c>POST /chat/api/regenerate</c> asks the last question again. Both answer as server-sent events:
/// <c>{"type":"start","conversationId","title"}</c>, <c>{"type":"delta","text"}</c> per piece, then <c>{"type":"done","messageId"}</c> or <c>{"type":"error","message"}</c>.
/// Stop is the browser closing the request: what was written so far is saved, marked as stopped.
/// </summary>
public static class ChatEndpoints
{
    public sealed record SendBody(long? ConversationId, string? Model, string? Content, List<string>? Images);

    public sealed record RegenerateBody(long ConversationId, string? Model);

    public static void MapChatApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/chat/api").RequireAuthorization().DisableAntiforgery().AddEndpointFilter(ValidateAntiforgeryAsync);

        api.MapPost("/send", async (HttpContext http, ConversationService conversations, VirtualModelService models, GatewayService gateway, SystemConfigService config, CancellationToken ct) =>
        {
            var body = await ReadAsync<SendBody>(http, ct);
            var userId = http.User.GetUserId()!.Value;
            if (!(await config.GetAsync(ct)).ChatEnabled)
            {
                return Problem("The chat is switched off.");
            }

            var content = body?.Content?.Trim() ?? string.Empty;
            var images = body?.Images ?? [];
            if (content.Length == 0 && images.Count == 0)
            {
                return Problem("Write a question.");
            }

            if (content.Length > ConversationService.MaxMessageChars)
            {
                return Problem($"Please write at most {ConversationService.MaxMessageChars} characters.");
            }

            if (images.Count > ConversationService.MaxImages || images.Any(i => !ConversationService.IsImage(i)))
            {
                return Problem($"Attach at most {ConversationService.MaxImages} images (PNG, JPEG, GIF or WebP, each up to 4 MB).");
            }

            var model = await AllowedModelAsync(http, models, body?.Model, ct);
            if (model is null)
            {
                return Problem("You may not use this model.");
            }

            if (images.Count > 0 && !model.Vision)
            {
                return Problem($"The model '{model.Name}' does not read images. Choose a model for images.");
            }

            Conversation? conversation;
            if (body?.ConversationId is { } id)
            {
                conversation = await conversations.GetAsync(userId, id, ct);
                if (conversation is null)
                {
                    return Results.NotFound();
                }

                if (conversation.VirtualModel != model.Name)
                {
                    await conversations.SetModelAsync(userId, id, model.Name, ct);
                }
            }
            else
            {
                conversation = await conversations.CreateAsync(userId, model.Name, content, ct);
            }

            await conversations.AddMessageAsync(conversation.Id, "user", content, images);
            return await AnswerAsync(http, conversations, gateway, userId, conversation.Id, model.Name, ct);
        });

        api.MapPost("/regenerate", async (HttpContext http, ConversationService conversations, VirtualModelService models, GatewayService gateway, CancellationToken ct) =>
        {
            var body = await ReadAsync<RegenerateBody>(http, ct);
            var userId = http.User.GetUserId()!.Value;
            var conversation = body is null ? null : await conversations.GetAsync(userId, body.ConversationId, ct);
            if (conversation is null)
            {
                return Results.NotFound();
            }

            var model = await AllowedModelAsync(http, models, body!.Model ?? conversation.VirtualModel, ct);
            if (model is null)
            {
                return Problem("You may not use this model.");
            }

            await conversations.RemoveLastAnswerAsync(userId, conversation.Id, ct);
            return await AnswerAsync(http, conversations, gateway, userId, conversation.Id, model.Name, ct);
        });
    }

    /// <summary>Streams the answer to the conversation as it is now and saves it (also a stopped or broken one, marked so).</summary>
    private static async Task<IResult> AnswerAsync(HttpContext http, ConversationService conversations, GatewayService gateway, long userId, long conversationId, string model, CancellationToken ct)
    {
        var conversation = (await conversations.GetAsync(userId, conversationId, CancellationToken.None))!;
        var sse = new Sse(http.Response);
        await sse.WriteAsync(new JsonObject { ["type"] = "start", ["conversationId"] = conversation.Id, ["title"] = conversation.Title, ["model"] = model });

        var (call, error) = await gateway.PrepareChatAsync(GatewayCaller.ForUser(userId), ConversationService.RequestOf(conversation, model), ct: ct);
        if (call is null)
        {
            await sse.WriteAsync(new JsonObject { ["type"] = "error", ["message"] = error!.Message });
            return Results.Empty;
        }

        var outcome = await gateway.StreamAsync(
            call,
            () => Task.CompletedTask,
            chunk => chunk["choices"]?[0]?["delta"]?["content"] is JsonValue piece && piece.TryGetValue<string>(out var text) && text.Length > 0
                ? sse.WriteAsync(new JsonObject { ["type"] = "delta", ["text"] = text })
                : Task.CompletedTask,
            ct);

        if (outcome.Text.Length > 0)
        {
            var message = await conversations.AddMessageAsync(conversation.Id, "assistant", outcome.Text, model: model, incomplete: outcome.Cancelled || outcome.Error is not null);
            if (outcome.Error is null)
            {
                await sse.WriteAsync(new JsonObject { ["type"] = "done", ["messageId"] = message.Id });
                return Results.Empty;
            }
        }

        await sse.WriteAsync(outcome.Error is { } failed
            ? new JsonObject { ["type"] = "error", ["message"] = failed.Message }
            : new JsonObject { ["type"] = "done" });
        return Results.Empty;
    }

    private static async Task<VirtualModel?> AllowedModelAsync(HttpContext http, VirtualModelService models, string? name, CancellationToken ct)
    {
        var allowed = await models.ChatModelsForAsync(http.User.GetRole(), ct);
        return allowed.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    private static IResult Problem(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<T?> ReadAsync<T>(HttpContext http, CancellationToken ct)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(http.Request.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The anti-forgery token of the page in the header <c>RequestVerificationToken</c>.</summary>
    private static async ValueTask<object?> ValidateAntiforgeryAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            await context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context.HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return Results.Json(new { error = "The page is too old. Load it again." }, statusCode: StatusCodes.Status400BadRequest);
        }

        return await next(context);
    }
}
