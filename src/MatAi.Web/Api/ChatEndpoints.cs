using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Web.Support;
using Microsoft.AspNetCore.Antiforgery;

namespace MatAi.Web.Api;

/// <summary>
/// What the chat page's script calls (signed in, with the anti-forgery token of the page): <c>POST /chat/api/send</c> asks a question (a new conversation when
/// there is none yet) and <c>POST /chat/api/regenerate</c> asks the last question again. Both answer as server-sent events:
/// <c>{"type":"start","conversationId","title"}</c>, <c>{"type":"delta","text"}</c> per piece, then <c>{"type":"done","messageId"}</c> or <c>{"type":"error","message"}</c>.
/// Stop is the browser closing the request: what was written so far is saved, marked as stopped.
/// A conversation with an agent (<c>agentId</c> with its first question) is the agent's turn instead (<see cref="AgentRunner"/>): <c>{"type":"text"}</c> for what it
/// says, <c>{"type":"tool","run"}</c> as a tool call runs and ends, <c>{"type":"approval","run"}</c> when one waits; <c>POST /chat/api/decide</c> approves or denies it
/// and the turn goes on in the same events.
/// <c>POST /chat/api/edit</c> changes the last question and asks it again (the same events as send); <c>rename</c>, <c>pin</c> and <c>delete</c> change the list at the
/// side and answer JSON. Every call reaches only the person's own conversations.
/// </summary>
public static class ChatEndpoints
{
    public sealed record SendBody(long? ConversationId, string? Model, string? Content, List<string>? Images, long? AgentId = null);

    public sealed record DecideBody(long RunId, bool Approve);

    public sealed record RegenerateBody(long ConversationId, string? Model);

    public sealed record RenameBody(long ConversationId, string? Title);

    public sealed record PinBody(long ConversationId, bool Pinned);

    public sealed record ConversationBody(long ConversationId);

    public static void MapChatApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/chat/api").RequireAuthorization().DisableAntiforgery().AddEndpointFilter(ValidateAntiforgeryAsync);

        api.MapPost("/send", async (HttpContext http, ConversationService conversations, VirtualModelService models, GatewayService gateway, SystemConfigService config, AgentService agents, AgentRunner runner, CancellationToken ct) =>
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

            Conversation? existing = null;
            if (body?.ConversationId is { } known)
            {
                existing = await conversations.GetAsync(userId, known, ct);
                if (existing is null)
                {
                    return Results.NotFound();
                }
            }

            // An agent is chosen with the first question; the conversation stays its.
            if ((existing is null ? body?.AgentId : existing.AgentId) is { } agentId)
            {
                return await AgentTurnAsync(http, conversations, agents, runner, existing, agentId, content, images.Count, userId, ct);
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
            if (existing is not null)
            {
                conversation = existing;
                if (conversation.VirtualModel != model.Name)
                {
                    await conversations.SetModelAsync(userId, conversation.Id, model.Name, ct);
                }
            }
            else
            {
                conversation = await conversations.CreateAsync(userId, model.Name, content, ct);
            }

            await conversations.AddMessageAsync(conversation.Id, "user", content, images);
            return await AnswerAsync(http, conversations, gateway, userId, conversation.Id, model.Name, ct);
        });

        MapAgentDecisions(api);

        api.MapPost("/regenerate", async (HttpContext http, ConversationService conversations, VirtualModelService models, GatewayService gateway, SystemConfigService config, CancellationToken ct) =>
        {
            var body = await ReadAsync<RegenerateBody>(http, ct);
            if (!(await config.GetAsync(ct)).ChatEnabled)
            {
                return Problem("The chat is switched off.");
            }

            var userId = http.User.GetUserId()!.Value;
            var conversation = body is null ? null : await conversations.GetAsync(userId, body.ConversationId, ct);
            if (conversation is null)
            {
                return Results.NotFound();
            }

            if (conversation.AgentId is not null)
            {
                return Problem("An agent's answer is not asked again: its tools may have changed things. Write what you want instead.");
            }

            var model = await AllowedModelAsync(http, models, body!.Model ?? conversation.VirtualModel, ct);
            if (model is null)
            {
                return Problem("You may not use this model.");
            }

            await conversations.RemoveLastAnswerAsync(userId, conversation.Id, ct);
            return await AnswerAsync(http, conversations, gateway, userId, conversation.Id, model.Name, ct);
        });

        // Edit and resend: the last question changed, asked in its place (its images stay); its answer and what came after are gone.
        api.MapPost("/edit", async (HttpContext http, ConversationService conversations, VirtualModelService models, GatewayService gateway, SystemConfigService config, CancellationToken ct) =>
        {
            var body = await ReadAsync<SendBody>(http, ct);
            if (!(await config.GetAsync(ct)).ChatEnabled)
            {
                return Problem("The chat is switched off.");
            }

            var userId = http.User.GetUserId()!.Value;
            var conversation = body?.ConversationId is { } id ? await conversations.GetAsync(userId, id, ct) : null;
            if (conversation is null)
            {
                return Results.NotFound();
            }

            if (conversation.AgentId is not null)
            {
                return Problem("An agent's question is not asked again: its tools may have changed things. Write what you want instead.");
            }

            var content = body!.Content?.Trim() ?? string.Empty;
            if (content.Length > ConversationService.MaxMessageChars)
            {
                return Problem($"Please write at most {ConversationService.MaxMessageChars} characters.");
            }

            var model = await AllowedModelAsync(http, models, body.Model ?? conversation.VirtualModel, ct);
            if (model is null)
            {
                return Problem("You may not use this model.");
            }

            var before = conversation.Messages.LastOrDefault(m => m.Role == "user");
            if (before is null)
            {
                return Problem("There is no question to change.");
            }

            var images = ConversationService.ImagesOf(before);
            if (content.Length == 0 && images.Count == 0)
            {
                return Problem("Write a question.");
            }

            if (images.Count > 0 && !model.Vision)
            {
                return Problem($"The model '{model.Name}' does not read images. Choose a model for images.");
            }

            await conversations.RemoveLastQuestionAsync(userId, conversation.Id, ct);
            if (conversation.VirtualModel != model.Name)
            {
                await conversations.SetModelAsync(userId, conversation.Id, model.Name, ct);
            }

            await conversations.AddMessageAsync(conversation.Id, "user", content, images);
            return await AnswerAsync(http, conversations, gateway, userId, conversation.Id, model.Name, ct);
        });

        api.MapPost("/rename", async (HttpContext http, ConversationService conversations, CancellationToken ct) =>
        {
            var body = await ReadAsync<RenameBody>(http, ct);
            var title = body?.Title?.Trim() ?? string.Empty;
            if (title.Length is 0 or > 200)
            {
                return Problem("Please enter a title of at most 200 characters.");
            }

            return body is not null && await conversations.RenameAsync(http.User.GetUserId()!.Value, body.ConversationId, title, ct)
                ? Results.Json(new { title })
                : Results.NotFound();
        });

        api.MapPost("/pin", async (HttpContext http, ConversationService conversations, CancellationToken ct) =>
        {
            var body = await ReadAsync<PinBody>(http, ct);
            return body is not null && await conversations.PinAsync(http.User.GetUserId()!.Value, body.ConversationId, body.Pinned, ct)
                ? Results.Json(new { pinned = body.Pinned })
                : Results.NotFound();
        });

        api.MapPost("/delete", async (HttpContext http, ConversationService conversations, CancellationToken ct) =>
        {
            var body = await ReadAsync<ConversationBody>(http, ct);
            return body is not null && await conversations.DeleteAsync(http.User.GetUserId()!.Value, body.ConversationId, ct)
                ? Results.NoContent()
                : Results.NotFound();
        });
    }

    /// <summary>A person's decision about a tool call that waits (theirs only), then the rest of the agent's turn, as events.</summary>
    private static void MapAgentDecisions(RouteGroupBuilder api)
    {
        api.MapPost("/decide", async (HttpContext http, ConversationService conversations, ToolRunService runs, AgentService agents, AgentRunner runner, CancellationToken ct) =>
        {
            var body = await ReadAsync<DecideBody>(http, ct);
            var userId = http.User.GetUserId()!.Value;
            var run = body is null ? null : await runs.FindAsync(body.RunId, ct);
            if (run?.ConversationId is not { } conversationId || run.UserId != userId || await conversations.GetAsync(userId, conversationId, ct) is null)
            {
                return Results.NotFound();
            }

            if (run.Status != ToolRunStatus.Waiting)
            {
                return Problem("This step was decided already.");
            }

            var agent = await agents.FindAsync(run.AgentId, ct);
            if (agent is null || !AgentService.MayTalk(agent, http.User.GetRole()))
            {
                return Problem("This agent is not available to you any more.");
            }

            var sse = new Sse(http.Response);
            await sse.WriteAsync(new JsonObject { ["type"] = "start", ["conversationId"] = conversationId, ["agent"] = agent.Name });
            var (ok, error) = await runner.DecideAsync(agent, new AgentPerson(userId, http.User.GetUsername() ?? "?"), run, body!.Approve, ev => sse.WriteAsync(ForPage(ev)), ct);
            if (!ok)
            {
                await sse.WriteAsync(new JsonObject { ["type"] = "error", ["message"] = error });
            }

            return Results.Empty;
        });
    }

    /// <summary>The person's question to an agent and the agent's turn, as events.</summary>
    private static async Task<IResult> AgentTurnAsync(HttpContext http, ConversationService conversations, AgentService agents, AgentRunner runner, Conversation? existing, long agentId, string content, int images, long userId, CancellationToken ct)
    {
        var agent = await agents.FindAsync(agentId, ct);
        if (agent is null || !AgentService.MayTalk(agent, http.User.GetRole()))
        {
            return Problem(existing is null ? "This agent is not available to you." : "The agent of this conversation is not available any more.");
        }

        if (images > 0)
        {
            return Problem("An agent reads text only.");
        }

        if (content.Length == 0)
        {
            return Problem("Write a question.");
        }

        var conversation = existing ?? await conversations.CreateAsync(userId, agent.VirtualModel, content, ct, agent.Id);
        await runner.DropOpenCallsAsync(conversation.Id, ct);
        await conversations.AddMessageAsync(conversation.Id, "user", content);
        var sse = new Sse(http.Response);
        await sse.WriteAsync(new JsonObject { ["type"] = "start", ["conversationId"] = conversation.Id, ["title"] = conversation.Title, ["model"] = agent.VirtualModel, ["agent"] = agent.Name });
        await runner.RunAsync(agent, new AgentPerson(userId, http.User.GetUsername() ?? "?"), conversation.Id, ev => sse.WriteAsync(ForPage(ev)), ct);
        return Results.Empty;
    }

    /// <summary>An event of the agent with what the page needs to draw a run (its tone, its icon).</summary>
    private static JsonObject ForPage(JsonObject ev)
    {
        if (ev["run"] is JsonObject run)
        {
            RunView.Json(run);
        }

        return ev;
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
            chunk => MatAi.Core.Providers.ProviderHttp.DeltaText(chunk) is { Length: > 0 } text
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
