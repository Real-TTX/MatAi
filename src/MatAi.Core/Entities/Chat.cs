namespace MatAi.Core.Entities;

/// <summary>A conversation of a signed-in person in the chat of MatAi.</summary>
public class Conversation : AuditableEntity
{
    public long UserId { get; set; }

    public string Title { get; set; } = string.Empty;

    public string VirtualModel { get; set; } = string.Empty;

    /// <summary>The agent the person talks to in this conversation (its tools, its instructions, its model); null for a plain chat.</summary>
    public long? AgentId { get; set; }

    /// <summary>The automation whose run this is (its transcript); the chat does not list it.</summary>
    public long? AutomationId { get; set; }

    /// <summary>An automation that keeps one conversation per sender: the sender (a mail address, a WhatsApp number) whose conversation this is.</summary>
    public string? ThreadKey { get; set; }

    public DateTime LastMessageUtc { get; set; }

    /// <summary>When the person pinned it to the top of their list; null when it is not pinned.</summary>
    public DateTime? PinnedUtc { get; set; }

    public List<ChatMessage> Messages { get; set; } = [];
}

/// <summary>A message of a conversation: the person's question (with images, as data URLs) or the answer.</summary>
public class ChatMessage : AuditableEntity
{
    public long ConversationId { get; set; }

    public Conversation? Conversation { get; set; }

    /// <summary>user, assistant or tool (the result of a tool call of an agent).</summary>
    public string Role { get; set; } = "user";

    public string Content { get; set; } = string.Empty;

    /// <summary>The images of a question, as a JSON array of data URLs.</summary>
    public string? Images { get; set; }

    /// <summary>The virtual model that answered.</summary>
    public string? VirtualModel { get; set; }

    /// <summary>The answer was stopped or failed part-way.</summary>
    public bool Incomplete { get; set; }

    /// <summary>An answer of an agent that calls tools: OpenAI's <c>tool_calls</c> as JSON.</summary>
    public string? ToolCalls { get; set; }

    /// <summary>A tool result: the id of the call it answers.</summary>
    public string? ToolCallId { get; set; }

    /// <summary>A tool result: the run in the log (<see cref="ToolRun"/>).</summary>
    public long? ToolRunId { get; set; }
}

/// <summary>
/// A public assistant: a chat for anonymous visitors (opt-in) on its own page <c>/a/{slug}</c> and as a widget on other sites. It has a system prompt, a virtual model,
/// a monthly budget and limits per visitor. What a visitor writes is kept only when <see cref="KeepTranscriptDays"/> says so.
/// </summary>
public class Assistant : AuditableEntity
{
    public string Slug { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? SystemPrompt { get; set; }

    public string VirtualModel { get; set; } = "default";

    public string? WelcomeText { get; set; }

    /// <summary>Visitors can use it. Off: the page and the widget say it is not available.</summary>
    public bool Public { get; set; }

    /// <summary>Sites that may embed it (one origin per line, https://www.example.com).</summary>
    public string? AllowedOrigins { get; set; }

    public long MonthlyTokenBudget { get; set; } = 200_000;

    public int VisitorRequestsPerMinute { get; set; } = 6;

    public int VisitorRequestsPerDay { get; set; } = 100;

    public int MaxInputChars { get; set; } = 1000;

    /// <summary>The most messages of a conversation that are sent along (older ones are left out).</summary>
    public int MaxTurns { get; set; } = 12;

    /// <summary>A visitor answers a simple question once before the first message.</summary>
    public bool RequireChallenge { get; set; }

    /// <summary>0: nothing of a conversation is kept (only the token counts). Above 0: the questions and answers for that many days.</summary>
    public int KeepTranscriptDays { get; set; }

    /// <summary>The origins of <see cref="AllowedOrigins"/>.</summary>
    public IReadOnlyList<string> Origins => (AllowedOrigins ?? string.Empty).Split(['\n', '\r', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>A question and its answer of a visitor, kept only when the assistant keeps transcripts.</summary>
public class AssistantTranscript : AuditableEntity
{
    public long AssistantId { get; set; }

    /// <summary>A short hash of the visitor's cookie (groups the questions of one visitor; never the address).</summary>
    public string Visitor { get; set; } = string.Empty;

    public string Question { get; set; } = string.Empty;

    public string Answer { get; set; } = string.Empty;
}
