using System.Text.Json.Nodes;
using MatAi.Core.Assistants;
using MatAi.Core.Chat;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Users;

namespace MatAi.Tests;

/// <summary>The rules of the assistants, the conversations, the settings and the passwords, without the site.</summary>
public sealed class RulesTests
{
    private static Assistant Assistant() => new() { Id = 3, Slug = "club", Name = "Club", MaxInputChars = 20, MaxTurns = 3 };

    private static JsonNode Body(params (string Role, string Content)[] messages)
        => new JsonObject { ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()) };

    [Fact]
    public void A_visitor_sends_only_user_and_assistant_text_and_the_last_is_a_short_question()
    {
        var (messages, question, error) = AssistantService.VisitorMessages(Assistant(), Body(("user", "a"), ("assistant", "b"), ("user", "c"), ("assistant", "d"), ("user", " e ")));
        Assert.Null(error);
        Assert.Equal("e", question);
        Assert.Equal(["c", "d", " e "], messages!.Select(m => (string?)m!["content"]).ToList());

        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), Body(("system", "x"), ("user", "q"))).Error);
        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), Body(("user", "q"), ("assistant", "a"))).Error);
        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), Body(("user", new string('x', 21)))).Error);
        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), Body(("user", "   "))).Error);
        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), JsonNode.Parse("""{"messages":[{"role":"user","content":[{"type":"text","text":"x"}]}]}""")).Error);
        Assert.NotNull(AssistantService.VisitorMessages(Assistant(), null).Error);
    }

    [Fact]
    public void The_limits_of_a_visitor_count_the_address_and_the_cookie_per_minute_and_per_day()
    {
        var assistant = Assistant();
        assistant.VisitorRequestsPerMinute = 4;
        assistant.VisitorRequestsPerDay = 40;

        var withCookie = AssistantService.VisitorLimits(assistant, new Visitor("10.0.0.1", "abc"));
        var without = AssistantService.VisitorLimits(assistant, new Visitor("10.0.0.1", null));

        Assert.Equal(4, withCookie.Count);
        Assert.Equal(2, without.Count);
        Assert.Equal([4, 40, 4, 40], withCookie.Select(l => l.Limit).ToList());
        Assert.DoesNotContain(withCookie, l => l.Key.Contains("abc", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://www.example.com", true)]
    [InlineData("https://www.example.com/", true)]
    [InlineData("http://localhost:8080", true)]
    [InlineData("https://www.example.com/page", false)]
    [InlineData("www.example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    public void An_allowed_origin_is_scheme_host_and_port(string value, bool valid) => Assert.Equal(valid, AssistantService.IsOrigin(value));

    [Fact]
    public void An_assistant_is_checked_before_it_is_saved()
    {
        var good = new AssistantInput("club-faq", "Club", null, "default", null, true, "https://club.example.org", 1000, 5, 100, 500, 10, false, 0);
        Assert.Empty(AssistantService.Validate(good));

        var errors = AssistantService.Validate(good with { Slug = "Club FAQ", VirtualModel = "", AllowedOrigins = "https://x.org/path", MaxInputChars = 5, KeepTranscriptDays = 1000 });
        Assert.Equal(["AllowedOrigins", "KeepTranscriptDays", "MaxInputChars", "Slug", "VirtualModel"], errors.Keys.Order().ToList());
    }

    [Fact]
    public void A_conversation_becomes_openais_request_with_its_images_as_image_parts()
    {
        var conversation = new Conversation
        {
            Messages =
            [
                new ChatMessage { Id = 1, Role = "user", Content = "What is it?", Images = "[\"data:image/png;base64,AAA=\"]" },
                new ChatMessage { Id = 2, Role = "assistant", Content = "A cat." },
                new ChatMessage { Id = 3, Role = "user", Content = "Sure?" },
            ],
        };

        var request = ConversationContext.Compose(ConversationContext.Recent(conversation), new Dictionary<long, List<System.Text.Json.Nodes.JsonObject>>(), "vision", vision: true);

        Assert.Equal("vision", (string?)request["model"]);
        var messages = request["messages"]!.AsArray();
        Assert.Equal("image_url", (string?)messages[0]!["content"]![1]!["type"]);
        Assert.Equal(("assistant", "A cat."), ((string?)messages[1]!["role"], (string?)messages[1]!["content"]));
        Assert.Equal("Sure?", (string?)messages[2]!["content"]);
    }

    [Theory]
    [InlineData("What is MatAi?", "What is MatAi?")]
    [InlineData("First line\nsecond line", "First line")]
    [InlineData("", "Image")]
    public void The_title_of_a_conversation_is_its_first_line(string question, string title) => Assert.Equal(title, ConversationService.TitleOf(question));

    [Fact]
    public void A_long_title_is_shortened()
    {
        Assert.Equal(58, ConversationService.TitleOf(new string('a', 100)).Length);
    }

    [Fact]
    public void Only_images_of_the_four_types_and_not_too_large_are_taken()
    {
        Assert.True(ConversationService.IsImage("data:image/png;base64," + new string('A', 40)));
        Assert.True(ConversationService.IsImage("data:image/webp;base64," + new string('A', 40)));
        Assert.False(ConversationService.IsImage("data:image/svg+xml;base64," + new string('A', 40)));
        Assert.False(ConversationService.IsImage("https://example.com/a.png"));
        Assert.False(ConversationService.IsImage("data:image/png;base64," + new string('A', ConversationService.MaxImageChars)));
    }

    [Fact]
    public void The_settings_are_checked_in_one_place()
    {
        Assert.Empty(SystemConfigService.Validate(new SystemConfig()));
        var errors = SystemConfigService.Validate(new SystemConfig { InstanceName = " ", PublicUrl = "https://ai.example.com/path", DefaultChatModel = "bad name", PromptLogDays = 0, RequestTimeoutSeconds = 1 });
        Assert.Equal(["defaultChatModel", "instanceName", "promptLogDays", "publicUrl", "requestTimeoutSeconds"], errors.Keys.Order().ToList());
        Assert.True(SystemConfigService.IsValidPublicUrl("https://ai.example.com/"));
    }

    [Theory]
    [InlineData("short", "u", false)]
    [InlineData("username1", "username1", false)]
    [InlineData("Long-enough-1", "u", true)]
    public void A_new_password_has_eight_characters_and_is_not_the_user_name(string password, string username, bool ok)
        => Assert.Equal(ok, UserService.CheckPassword(password, username) is null);
}
