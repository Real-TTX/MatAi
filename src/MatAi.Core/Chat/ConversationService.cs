using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Chat;

/// <summary>
/// The conversations of the chat: each belongs to one person (every method takes the user, so nobody reads another's), with its messages, a title and the virtual
/// model it uses. Deleting is real (the content is gone).
/// </summary>
public sealed class ConversationService
{
    /// <summary>The most images of a question and the largest one (as a data URL).</summary>
    public const int MaxImages = 4;
    public const int MaxImageChars = 6_000_000;

    /// <summary>The longest question.</summary>
    public const int MaxMessageChars = 32_000;

    /// <summary>The most earlier messages that are sent along with a question.</summary>
    public const int MaxHistory = 40;

    private readonly MatAiDbContext _db;

    public ConversationService(MatAiDbContext db)
    {
        _db = db;
    }

    public Task<List<Conversation>> ListAsync(long userId, CancellationToken ct = default)
        => _db.Conversations.AsNoTracking().Where(c => c.UserId == userId && c.AutomationId == null).OrderByDescending(c => c.LastMessageUtc).ToListAsync(ct);

    public Task<int> CountAsync(CancellationToken ct = default) => _db.Conversations.CountAsync(ct);

    public Task<Conversation?> GetAsync(long userId, long id, CancellationToken ct = default)
        => _db.Conversations.AsNoTracking().Include(c => c.Messages.OrderBy(m => m.Id)).FirstOrDefaultAsync(c => c.Id == id && c.UserId == userId, ct);

    public async Task<Conversation> CreateAsync(long userId, string model, string firstQuestion, CancellationToken ct = default, long? agentId = null)
    {
        var conversation = new Conversation { UserId = userId, VirtualModel = model, Title = TitleOf(firstQuestion), LastMessageUtc = DateTime.UtcNow, AgentId = agentId };
        _db.Conversations.Add(conversation);
        await _db.SaveChangesAsync(ct);
        return conversation;
    }

    /// <summary>A title from the first question: its first line, at most 60 characters.</summary>
    public static string TitleOf(string question)
    {
        var line = question.Trim().Split('\n', 2)[0].Trim();
        if (line.Length == 0)
        {
            return "Image";
        }

        return line.Length <= 60 ? line : line[..57].TrimEnd() + "…";
    }

    public async Task<bool> RenameAsync(long userId, long id, string title, CancellationToken ct = default)
    {
        title = title.Trim();
        if (title.Length is 0 or > 200)
        {
            return false;
        }

        return await _db.Conversations.Where(c => c.Id == id && c.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(c => c.Title, title), ct) > 0;
    }

    /// <summary>Pins the conversation to the top of the person's list, or takes the pin off. False when it is not theirs.</summary>
    public async Task<bool> PinAsync(long userId, long id, bool pinned, CancellationToken ct = default)
    {
        var mine = _db.Conversations.Where(c => c.Id == id && c.UserId == userId && c.AutomationId == null);
        if (!pinned)
        {
            return await mine.ExecuteUpdateAsync(s => s.SetProperty(c => c.PinnedUtc, (DateTime?)null), ct) > 0;
        }

        // Pinned again, it keeps its place among the pinned ones.
        DateTime? now = DateTime.UtcNow;
        return await mine.ExecuteUpdateAsync(s => s.SetProperty(c => c.PinnedUtc, c => c.PinnedUtc ?? now), ct) > 0;
    }

    /// <summary>The person's last conversations (the newest first, pinned or not), for the widget of the home screen of MatOS.</summary>
    public Task<List<Conversation>> RecentAsync(long userId, int count, CancellationToken ct = default)
        => _db.Conversations.AsNoTracking().Where(c => c.UserId == userId && c.AutomationId == null).OrderByDescending(c => c.LastMessageUtc).Take(count).ToListAsync(ct);

    /// <summary>
    /// Edit and resend: takes away the person's last question and everything after it (the answer, an agent's steps), so that the changed question is asked in its
    /// place. Returns the question that was taken away, or null when there is none (an empty conversation) or the conversation is not the person's.
    /// </summary>
    public async Task<ChatMessage?> RemoveLastQuestionAsync(long userId, long id, CancellationToken ct = default)
    {
        var conversation = await GetAsync(userId, id, ct);
        var question = conversation?.Messages.LastOrDefault(m => m.Role == "user");
        if (question is null)
        {
            return null;
        }

        await _db.ChatMessages.Where(m => m.ConversationId == id && m.Id >= question.Id).ExecuteDeleteAsync(ct);
        return question;
    }

    public async Task<bool> SetModelAsync(long userId, long id, string model, CancellationToken ct = default)
        => await _db.Conversations.Where(c => c.Id == id && c.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(c => c.VirtualModel, model), ct) > 0;

    public async Task<bool> DeleteAsync(long userId, long id, CancellationToken ct = default)
    {
        if (!await _db.Conversations.AnyAsync(c => c.Id == id && c.UserId == userId, ct))
        {
            return false;
        }

        await _db.ChatMessages.Where(m => m.ConversationId == id).ExecuteDeleteAsync(ct);
        await _db.Conversations.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
        return true;
    }

    public async Task<ChatMessage> AddMessageAsync(long conversationId, string role, string content, IReadOnlyList<string>? images = null, string? model = null, bool incomplete = false, string? toolCalls = null, string? toolCallId = null, long? toolRunId = null)
    {
        var message = new ChatMessage
        {
            ConversationId = conversationId,
            Role = role,
            Content = content,
            Images = images is { Count: > 0 } ? JsonSerializer.Serialize(images) : null,
            VirtualModel = model,
            Incomplete = incomplete,
            ToolCalls = toolCalls,
            ToolCallId = toolCallId,
            ToolRunId = toolRunId,
        };
        _db.ChatMessages.Add(message);
        await _db.Conversations.Where(c => c.Id == conversationId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastMessageUtc, DateTime.UtcNow), CancellationToken.None);
        // The answer is kept even when the person left the page.
        await _db.SaveChangesAsync(CancellationToken.None);
        return message;
    }

    /// <summary>Removes the last answer (Regenerate): the question before it is asked again. False when the conversation does not end with an answer.</summary>
    public async Task<bool> RemoveLastAnswerAsync(long userId, long id, CancellationToken ct = default)
    {
        var conversation = await GetAsync(userId, id, ct);
        var last = conversation?.Messages.LastOrDefault();
        if (last is null || last.Role != "assistant")
        {
            return false;
        }

        await _db.ChatMessages.Where(m => m.Id == last.Id).ExecuteDeleteAsync(ct);
        return true;
    }

    /// <summary>The images of a message (data URLs).</summary>
    public static IReadOnlyList<string> ImagesOf(ChatMessage message)
        => string.IsNullOrEmpty(message.Images) ? [] : JsonSerializer.Deserialize<List<string>>(message.Images) ?? [];

    /// <summary>Whether a text is an image as a data URL MatAi takes (PNG, JPEG, GIF, WebP, not too large).</summary>
    public static bool IsImage(string? dataUrl)
        => dataUrl is { Length: > 30 and <= MaxImageChars }
           && (dataUrl.StartsWith("data:image/png;base64,", StringComparison.Ordinal) || dataUrl.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
               || dataUrl.StartsWith("data:image/gif;base64,", StringComparison.Ordinal) || dataUrl.StartsWith("data:image/webp;base64,", StringComparison.Ordinal));

    /// <summary>OpenAI's request for the conversation as it is now: the last <see cref="MaxHistory"/> messages, the images of a question as image parts.</summary>
    public static JsonObject RequestOf(Conversation conversation, string model)
    {
        var messages = new JsonArray();
        var recent = conversation.Messages.OrderBy(m => m.Id).TakeLast(MaxHistory).ToList();
        // The cut never starts in the middle of an agent's step (a tool result without the call it answers).
        while (recent.Count > 0 && recent[0].Role != "user")
        {
            recent.RemoveAt(0);
        }

        foreach (var message in recent)
        {
            if (message.Role == "tool")
            {
                messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = message.ToolCallId, ["content"] = message.Content });
                continue;
            }

            if (message.Role == "assistant" && message.ToolCalls is { } calls)
            {
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = message.Content.Length > 0 ? message.Content : null, ["tool_calls"] = JsonNode.Parse(calls) });
                continue;
            }

            var images = ImagesOf(message);
            if (message.Role == "user" && images.Count > 0)
            {
                var parts = new JsonArray();
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    parts.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });
                }

                foreach (var image in images)
                {
                    parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = image } });
                }

                messages.Add(new JsonObject { ["role"] = "user", ["content"] = parts });
            }
            else if (!string.IsNullOrEmpty(message.Content))
            {
                messages.Add(new JsonObject { ["role"] = message.Role == "assistant" ? "assistant" : "user", ["content"] = message.Content });
            }
        }

        return new JsonObject { ["model"] = model, ["messages"] = messages };
    }
}
