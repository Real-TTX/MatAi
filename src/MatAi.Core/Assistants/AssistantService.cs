using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MatAi.Core.Assistants;

/// <summary>What the form of an assistant sends.</summary>
public sealed record AssistantInput(
    string Slug,
    string Name,
    string? SystemPrompt,
    string VirtualModel,
    string? WelcomeText,
    bool Public,
    string? AllowedOrigins,
    long MonthlyTokenBudget,
    int VisitorRequestsPerMinute,
    int VisitorRequestsPerDay,
    int MaxInputChars,
    int MaxTurns,
    bool RequireChallenge,
    int KeepTranscriptDays);

/// <summary>A visitor of a public assistant: the address and the cookie (each counts on its own), never stored.</summary>
public sealed record Visitor(string Address, string? Cookie)
{
    /// <summary>The short hash of the cookie a transcript groups by (not the cookie, not the address).</summary>
    public string Hash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Cookie ?? Address)))[..16].ToLowerInvariant();
}

/// <summary>A simple question a visitor answers before the first message (when the assistant asks for it).</summary>
public sealed record Challenge(string Question, string Token);

/// <summary>
/// The public assistants: their settings, the check of what a visitor sends (length, number of turns), the limits per visitor (address and cookie, per minute
/// and per day), the optional question before the first message, and the transcripts (only when the assistant keeps them, and only for its days).
/// </summary>
public sealed partial class AssistantService
{
    public const int MaxAnswerChars = 8000;
    private static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PassLifetime = TimeSpan.FromDays(1);

    private readonly MatAiDbContext _db;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _clock;

    public AssistantService(MatAiDbContext db, IDataProtectionProvider protection, TimeProvider clock)
    {
        _db = db;
        _protector = protection.CreateProtector("MatAi.Assistants.Challenge.v1");
        _clock = clock;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex SlugRegex();

    public static bool IsValidSlug(string? slug) => slug is not null && SlugRegex().IsMatch(slug);

    public Task<List<Assistant>> ListAsync(CancellationToken ct = default) => _db.Assistants.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);

    public Task<int> CountPublicAsync(CancellationToken ct = default) => _db.Assistants.CountAsync(a => a.Public, ct);

    public Task<Assistant?> FindAsync(long id, CancellationToken ct = default) => _db.Assistants.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);

    public Task<Assistant?> FindBySlugAsync(string slug, CancellationToken ct = default)
        => _db.Assistants.AsNoTracking().FirstOrDefaultAsync(a => a.Slug == slug.ToLower(), ct);

    public static Dictionary<string, string> Validate(AssistantInput input)
    {
        var errors = new Dictionary<string, string>();
        if (!IsValidSlug(input.Slug?.Trim()))
        {
            errors["Slug"] = "Use 1 to 64 small letters, digits and - (a letter or digit first).";
        }

        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Trim().Length > 100)
        {
            errors["Name"] = "Enter a name of 1 to 100 characters.";
        }

        if (!ModelNames.IsValid(input.VirtualModel?.Trim()))
        {
            errors["VirtualModel"] = "Choose a virtual model.";
        }

        if (input.SystemPrompt is { Length: > 20000 })
        {
            errors["SystemPrompt"] = "Use at most 20000 characters.";
        }

        if (input.WelcomeText is { Length: > 1000 })
        {
            errors["WelcomeText"] = "Use at most 1000 characters.";
        }

        foreach (var origin in (input.AllowedOrigins ?? string.Empty).Split(['\n', '\r', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IsOrigin(origin))
            {
                errors["AllowedOrigins"] = $"'{origin}' is not an origin like https://www.example.com (no path).";
                break;
            }
        }

        Range(errors, "MonthlyTokenBudget", input.MonthlyTokenBudget, 1, 1_000_000_000);
        Range(errors, "VisitorRequestsPerMinute", input.VisitorRequestsPerMinute, 1, 120);
        Range(errors, "VisitorRequestsPerDay", input.VisitorRequestsPerDay, 1, 10_000);
        Range(errors, "MaxInputChars", input.MaxInputChars, 50, 10_000);
        Range(errors, "MaxTurns", input.MaxTurns, 1, 50);
        Range(errors, "KeepTranscriptDays", input.KeepTranscriptDays, 0, 365);
        return errors;
    }

    /// <summary>An origin: http(s), a host, maybe a port, nothing else.</summary>
    public static bool IsOrigin(string value)
        => Uri.TryCreate(value.TrimEnd('/'), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
           && value.TrimEnd('/').Equals(uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

    public async Task<(Assistant? Assistant, IReadOnlyDictionary<string, string> Errors)> SaveAsync(long? id, AssistantInput input, CancellationToken ct = default)
    {
        var errors = Validate(input);
        var assistant = id is null ? new Assistant() : await _db.Assistants.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (assistant is null)
        {
            return (null, new Dictionary<string, string> { [string.Empty] = "The assistant does not exist." });
        }

        var slug = input.Slug?.Trim() ?? string.Empty;
        if (errors.Count == 0 && await _db.Assistants.AnyAsync(a => a.Slug == slug && a.Id != assistant.Id, ct))
        {
            errors["Slug"] = "Another assistant has this address.";
        }

        var modelName = input.VirtualModel?.Trim() ?? string.Empty;
        if (!errors.ContainsKey("VirtualModel"))
        {
            // Stored as the model spells it, so a rename (which follows exact names) finds the assistant.
            var lower = modelName.ToLower();
            var known = await _db.VirtualModels.Where(m => m.Name.ToLower() == lower && m.Kind == ModelKind.Chat).Select(m => m.Name).FirstOrDefaultAsync(ct);
            if (known is null)
            {
                errors["VirtualModel"] = "Choose a virtual model for chat.";
            }
            else
            {
                modelName = known;
            }
        }

        if (errors.Count > 0)
        {
            return (null, errors);
        }

        var shortened = assistant.KeepTranscriptDays > input.KeepTranscriptDays;
        assistant.Slug = slug;
        assistant.Name = input.Name.Trim();
        assistant.SystemPrompt = string.IsNullOrWhiteSpace(input.SystemPrompt) ? null : input.SystemPrompt.Trim();
        assistant.VirtualModel = modelName;
        assistant.WelcomeText = string.IsNullOrWhiteSpace(input.WelcomeText) ? null : input.WelcomeText.Trim();
        assistant.Public = input.Public;
        assistant.AllowedOrigins = string.Join('\n', (input.AllowedOrigins ?? string.Empty).Split(['\n', '\r', ' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(o => o.TrimEnd('/')).Distinct(StringComparer.OrdinalIgnoreCase));
        assistant.AllowedOrigins = assistant.AllowedOrigins.Length == 0 ? null : assistant.AllowedOrigins;
        assistant.MonthlyTokenBudget = input.MonthlyTokenBudget;
        assistant.VisitorRequestsPerMinute = input.VisitorRequestsPerMinute;
        assistant.VisitorRequestsPerDay = input.VisitorRequestsPerDay;
        assistant.MaxInputChars = input.MaxInputChars;
        assistant.MaxTurns = input.MaxTurns;
        assistant.RequireChallenge = input.RequireChallenge;
        assistant.KeepTranscriptDays = input.KeepTranscriptDays;
        if (id is null)
        {
            _db.Assistants.Add(assistant);
        }

        await _db.SaveChangesAsync(ct);
        if (shortened)
        {
            // Fewer days (or none): what is older goes now, not tomorrow.
            await PruneTranscriptsAsync(ct);
        }

        return (assistant, new Dictionary<string, string>());
    }

    public async Task DeleteAsync(long id, CancellationToken ct = default)
    {
        await _db.AssistantTranscripts.Where(t => t.AssistantId == id).ExecuteDeleteAsync(ct);
        var assistant = await _db.Assistants.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (assistant is not null)
        {
            _db.Assistants.Remove(assistant);
            await _db.SaveChangesAsync(ct);
        }
    }

    // ------------------------------------------------------------------ a visitor's request

    /// <summary>
    /// What a visitor sent (<c>{"messages": [{"role": "user"|"assistant", "content": "..."}]}</c>) as the messages the gateway gets: only these two roles, only text,
    /// the last <see cref="Assistant.MaxTurns"/>, the last one a question of at most <see cref="Assistant.MaxInputChars"/> characters. Null and the reason otherwise.
    /// </summary>
    public static (JsonArray? Messages, string? Question, string? Error) VisitorMessages(Assistant assistant, JsonNode? body)
    {
        if (body?["messages"] is not JsonArray incoming || incoming.Count == 0)
        {
            return (null, null, "Send {\"messages\": [...]}.");
        }

        var list = new List<(string Role, string Content)>();
        foreach (var item in incoming.OfType<JsonObject>())
        {
            var role = item["role"] is JsonValue r && r.TryGetValue<string>(out var rs) ? rs : null;
            var content = item["content"] is JsonValue c && c.TryGetValue<string>(out var cs) ? cs : null;
            if (role is not ("user" or "assistant") || content is null)
            {
                return (null, null, "Every message needs the role user or assistant and a text.");
            }

            list.Add((role, content));
        }

        if (list.Count == 0 || list[^1].Role != "user")
        {
            return (null, null, "The last message must be the question.");
        }

        var question = list[^1].Content.Trim();
        if (question.Length == 0)
        {
            return (null, null, "Write a question.");
        }

        if (question.Length > assistant.MaxInputChars)
        {
            return (null, null, $"Please write at most {assistant.MaxInputChars} characters.");
        }

        var messages = new JsonArray();
        foreach (var (role, content) in list.TakeLast(Math.Max(1, assistant.MaxTurns)))
        {
            var limit = role == "user" ? assistant.MaxInputChars : MaxAnswerChars;
            messages.Add(new JsonObject { ["role"] = role, ["content"] = content.Length > limit ? content[..limit] : content });
        }

        return (messages, question, null);
    }

    /// <summary>The limits of a visitor: per minute and per day, for the address and for the cookie each.</summary>
    public static IReadOnlyList<RateLimit> VisitorLimits(Assistant assistant, Visitor visitor)
    {
        var minute = TimeSpan.FromMinutes(1);
        var day = TimeSpan.FromDays(1);
        var limits = new List<RateLimit>
        {
            new($"visitor:{assistant.Id}:ip:{visitor.Address}", assistant.VisitorRequestsPerMinute, minute, $"this visitor ({assistant.VisitorRequestsPerMinute} questions per minute)"),
            new($"visitor:{assistant.Id}:ip:{visitor.Address}", assistant.VisitorRequestsPerDay, day, $"this visitor ({assistant.VisitorRequestsPerDay} questions per day)"),
        };
        if (!string.IsNullOrEmpty(visitor.Cookie))
        {
            limits.Add(new($"visitor:{assistant.Id}:c:{visitor.Hash}", assistant.VisitorRequestsPerMinute, minute, $"this visitor ({assistant.VisitorRequestsPerMinute} questions per minute)"));
            limits.Add(new($"visitor:{assistant.Id}:c:{visitor.Hash}", assistant.VisitorRequestsPerDay, day, $"this visitor ({assistant.VisitorRequestsPerDay} questions per day)"));
        }

        return limits;
    }

    // ------------------------------------------------------------------ the question before the first message

    /// <summary>A small sum to solve; the answer travels protected in the token (nothing is stored).</summary>
    public Challenge NewChallenge(Assistant assistant)
    {
        var a = RandomNumberGenerator.GetInt32(2, 10);
        var b = RandomNumberGenerator.GetInt32(2, 10);
        var until = _clock.GetUtcNow().Add(ChallengeLifetime).ToUnixTimeSeconds();
        var token = _protector.Protect(string.Create(CultureInfo.InvariantCulture, $"q|{assistant.Id}|{a + b}|{until}"));
        return new Challenge($"What is {a} + {b}?", token);
    }

    /// <summary>The pass of a visitor who answered right (valid one day for this assistant), else null.</summary>
    public string? Solve(Assistant assistant, string? token, string? answer)
    {
        var parts = Unprotect(token);
        if (parts is not ["q", var id, var expected, var until] || id != assistant.Id.ToString(CultureInfo.InvariantCulture) || Expired(until)
            || (answer ?? string.Empty).Trim() != expected)
        {
            return null;
        }

        var passUntil = _clock.GetUtcNow().Add(PassLifetime).ToUnixTimeSeconds();
        return _protector.Protect(string.Create(CultureInfo.InvariantCulture, $"p|{assistant.Id}|{passUntil}"));
    }

    public bool IsPass(Assistant assistant, string? pass)
        => Unprotect(pass) is ["p", var id, var until] && id == assistant.Id.ToString(CultureInfo.InvariantCulture) && !Expired(until);

    private string[]? Unprotect(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 2000)
        {
            return null;
        }

        try
        {
            return _protector.Unprotect(token).Split('|');
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private bool Expired(string until)
        => !long.TryParse(until, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || _clock.GetUtcNow().ToUnixTimeSeconds() > seconds;

    // ------------------------------------------------------------------ transcripts

    /// <summary>Keeps a question and its answer, only when the assistant keeps transcripts.</summary>
    public async Task KeepAsync(Assistant assistant, Visitor visitor, string question, string answer)
    {
        if (assistant.KeepTranscriptDays <= 0)
        {
            return;
        }

        _db.AssistantTranscripts.Add(new AssistantTranscript
        {
            AssistantId = assistant.Id,
            Visitor = visitor.Hash,
            Question = question.Length > 10_000 ? question[..10_000] : question,
            Answer = answer.Length > 20_000 ? answer[..20_000] : answer,
        });
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    public async Task<(List<AssistantTranscript> Items, int Total)> TranscriptsAsync(long assistantId, int skip, int take, CancellationToken ct = default)
    {
        var query = _db.AssistantTranscripts.AsNoTracking().Where(t => t.AssistantId == assistantId);
        return (await query.OrderByDescending(t => t.Id).Skip(skip).Take(take).ToListAsync(ct), await query.CountAsync(ct));
    }

    public Task<int> DeleteTranscriptsAsync(long assistantId, CancellationToken ct = default)
        => _db.AssistantTranscripts.Where(t => t.AssistantId == assistantId).ExecuteDeleteAsync(ct);

    /// <summary>Deletes what is older than the days of its assistant (all of an assistant that keeps nothing).</summary>
    public async Task<int> PruneTranscriptsAsync(CancellationToken ct = default)
    {
        var deleted = 0;
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var assistant in await _db.Assistants.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct))
        {
            var before = assistant.UpdateState == UpdateState.Deleted ? DateTime.MaxValue : now.AddDays(-assistant.KeepTranscriptDays);
            deleted += await _db.AssistantTranscripts.Where(t => t.AssistantId == assistant.Id && t.CreateDate < before).ExecuteDeleteAsync(ct);
        }

        return deleted;
    }

    private static void Range(Dictionary<string, string> errors, string key, long value, long min, long max)
    {
        if (value < min || value > max)
        {
            errors[key] = string.Create(CultureInfo.InvariantCulture, $"Enter a whole number from {min:N0} to {max:N0}.");
        }
    }
}
