using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Chat;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>The chat of signed-in people: a question streams its answer and both are saved, regenerate asks again, a conversation is its owner's only.</summary>
[Collection(SiteCollection.Name)]
public sealed class ChatTests
{
    private readonly AiFactory _site;

    public ChatTests(AiFactory site)
    {
        _site = site;
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, JsonObject body, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Add("RequestVerificationToken", token);
        }

        return await browser.SendAsync(request);
    }

    private async Task<(HttpClient Browser, string Token)> UserAsync(UserRole role = UserRole.User)
    {
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, name, null, "Chat-Password-2026", role, mustChangePassword: false));
        var browser = _site.Browser();
        await AiFactory.SignInAsync(browser, name, "Chat-Password-2026");
        return (browser, await AiFactory.TokenAsync(browser, "/Chat"));
    }

    [Fact]
    public async Task A_question_streams_its_answer_and_both_are_kept_in_the_persons_conversation()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();

        var response = await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "What is MatAi?" }, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = AiFactory.Objects(await response.Content.ReadAsStringAsync());
        Assert.Equal("start", (string?)events[0]["type"]);
        Assert.Equal("What is MatAi?", (string?)events[0]["title"]);
        Assert.Equal("echo: What is MatAi?", string.Concat(events.Where(e => (string?)e["type"] == "delta").Select(e => (string?)e["text"])));
        Assert.Equal("done", (string?)events[^1]["type"]);

        var id = (long)events[0]["conversationId"]!;
        var page = await browser.GetStringAsync("/Chat?c=" + id);
        Assert.Contains("echo: What is MatAi?", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Regenerate_replaces_the_last_answer_and_another_person_cannot_use_the_conversation()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();
        var first = AiFactory.Objects(await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "one" }, token)).Content.ReadAsStringAsync());
        var id = (long)first[0]["conversationId"]!;
        await PostAsync(browser, "/chat/api/send", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "two" }, token);

        var again = await PostAsync(browser, "/chat/api/regenerate", new JsonObject { ["conversationId"] = id }, token);
        Assert.Equal("done", (string?)AiFactory.Objects(await again.Content.ReadAsStringAsync())[^1]["type"]);

        var userId = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<MatAi.Core.Data.MatAiDbContext>().Conversations.FindAsync(id))!.UserId);
        var conversation = await _site.WithScopeAsync(sp => sp.GetRequiredService<ConversationService>().GetAsync(userId, id));
        Assert.Equal(["user", "assistant", "user", "assistant"], conversation!.Messages.Select(m => m.Role).ToList());
        Assert.Equal("echo: two", conversation.Messages[^1].Content);

        var (other, otherToken) = await UserAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/send", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "mine?" }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync("/Chat?c=" + id)).StatusCode);
    }

    [Fact]
    public async Task Without_the_token_of_the_page_or_with_a_model_of_another_role_the_chat_refuses()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag + "-admins", [(ok, "gpt-test")], m => m with { ChatAccess = ChatAccess.Admins });
        await _site.ModelAsync(tag + "-text", [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag + "-text", ["content"] = "hi" }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag + "-admins", ["content"] = "hi" }, token)).StatusCode);
        // Images only for a model that reads them.
        var image = new JsonObject { ["model"] = tag + "-text", ["content"] = "what?", ["images"] = new JsonArray("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAAB") };
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", image, token)).StatusCode);
        // Signed out: 401, not the sign-in page.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(_site.Browser(), "/chat/api/send", new JsonObject { ["model"] = tag + "-text", ["content"] = "hi" }, token)).StatusCode);
    }

    [Fact]
    public async Task The_chat_records_its_usage_as_chat_of_the_person()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();

        await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "count me" }, token);

        var record = await _site.WithScopeAsync(async sp => await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            sp.GetRequiredService<MatAi.Core.Data.MatAiDbContext>().Usage, u => u.VirtualModel == tag));
        Assert.Equal(UsageSource.Chat, record.Source);
        Assert.NotNull(record.UserId);
        Assert.Null(record.ClientId);
    }

    [Fact]
    public async Task Edit_replaces_the_last_question_and_its_answer_and_keeps_what_came_before()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();
        var first = AiFactory.Objects(await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "one" }, token)).Content.ReadAsStringAsync());
        var id = (long)first[0]["conversationId"]!;
        await PostAsync(browser, "/chat/api/send", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "two" }, token);

        var edited = await PostAsync(browser, "/chat/api/edit", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "two, changed" }, token);

        var events = AiFactory.Objects(await edited.Content.ReadAsStringAsync());
        Assert.Equal("echo: two, changed", string.Concat(events.Where(e => (string?)e["type"] == "delta").Select(e => (string?)e["text"])));
        Assert.Equal("done", (string?)events[^1]["type"]);
        var userId = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<MatAi.Core.Data.MatAiDbContext>().Conversations.FindAsync(id))!.UserId);
        var conversation = await _site.WithScopeAsync(sp => sp.GetRequiredService<ConversationService>().GetAsync(userId, id));
        Assert.Equal(["one", "echo: one", "two, changed", "echo: two, changed"], conversation!.Messages.Select(m => m.Content).ToList());

        // Only the person's own, never an empty question, never another person's conversation.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/edit", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = " " }, token)).StatusCode);
        var (other, otherToken) = await UserAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/edit", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "mine?" }, otherToken)).StatusCode);
    }

    [Fact]
    public async Task The_list_at_the_side_renames_pins_and_deletes_the_persons_own_chats_only()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();
        var older = (long)AiFactory.Objects(await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "older" }, token)).Content.ReadAsStringAsync())[0]["conversationId"]!;
        var newer = (long)AiFactory.Objects(await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "newer" }, token)).Content.ReadAsStringAsync())[0]["conversationId"]!;
        var (other, otherToken) = await UserAsync();

        // Another person changes nothing.
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/rename", new JsonObject { ["conversationId"] = older, ["title"] = "taken" }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/pin", new JsonObject { ["conversationId"] = older, ["pinned"] = true }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/delete", new JsonObject { ["conversationId"] = older }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/rename", new JsonObject { ["conversationId"] = older, ["title"] = "x" }, null)).StatusCode);

        var renamed = await PostAsync(browser, "/chat/api/rename", new JsonObject { ["conversationId"] = older, ["title"] = "  Kept on top  " }, token);
        Assert.Equal("Kept on top", (string?)JsonNode.Parse(await renamed.Content.ReadAsStringAsync())!["title"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/rename", new JsonObject { ["conversationId"] = older, ["title"] = " " }, token)).StatusCode);
        Assert.True((bool)JsonNode.Parse(await (await PostAsync(browser, "/chat/api/pin", new JsonObject { ["conversationId"] = older, ["pinned"] = true }, token)).Content.ReadAsStringAsync())!["pinned"]!);

        // The page draws the pinned one first, marked so, and the newer one after it.
        var page = await browser.GetStringAsync("/Chat");
        var pinned = page.IndexOf($"data-conv=\"{older}\"", StringComparison.Ordinal);
        var other2 = page.IndexOf($"data-conv=\"{newer}\"", StringComparison.Ordinal);
        Assert.True(pinned > 0 && other2 > pinned, "the pinned chat comes first");
        // The time of the last message in UTC, marked so: the browser groups the chats by its own day.
        Assert.Matches($"data-conv=\"{older}\" data-when=\"[0-9T:.-]+Z\"", page);
        Assert.Matches($"data-conv=\"{older}\"[^>]*data-pinned=\"true\"", page);
        Assert.Contains("Kept on top", page, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(browser, "/chat/api/pin", new JsonObject { ["conversationId"] = older, ["pinned"] = false }, token)).StatusCode);
        Assert.DoesNotMatch($"data-conv=\"{older}\"[^>]*data-pinned=\"true\"", await browser.GetStringAsync("/Chat"));

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(browser, "/chat/api/delete", new JsonObject { ["conversationId"] = older }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/Chat?c=" + older)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Chat?c=" + newer)).StatusCode);
    }

    [Fact]
    public async Task AI_Chat_is_in_MatAis_shell_with_its_chats_as_the_menu_the_composer_and_the_starters()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();
        await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "Hello shell" }, token)).Content.ReadAsStringAsync();

        var page = await browser.GetStringAsync("/chat");

        // MatUi's shell, MatAi's manifest; the chats are the menu (a person has only the chat's menu, so no switcher).
        Assert.Contains("class=\"mat-nav\"", page, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"manifest\" href=\"/manifest.webmanifest\" />", page, StringComparison.Ordinal);
        Assert.Contains("data-nav-panel=\"chat\"", page, StringComparison.Ordinal);
        Assert.Contains("mat-nav__item mat-nav__item--primary", page, StringComparison.Ordinal);
        Assert.Contains("class=\"ai-conv\"", page, StringComparison.Ordinal);
        Assert.DoesNotContain("mat-switcher", page, StringComparison.Ordinal);
        Assert.Contains("data-starter=", page, StringComparison.Ordinal);
        Assert.Contains("id=\"chat-composer\"", page, StringComparison.Ordinal);
        Assert.Contains($"<option value=\"{tag}\"", page, StringComparison.Ordinal);
        Assert.Contains("__RequestVerificationToken", page, StringComparison.Ordinal);

        // An administrator switches between the chat, the agents and the administration; the address decides which menu is shown.
        var admin = await _site.AdminAsync();
        var overview = await admin.GetStringAsync("/Overview");
        Assert.Contains("data-nav-set=\"chat\"", overview, StringComparison.Ordinal);
        Assert.Contains("data-nav-set=\"agents\"", overview, StringComparison.Ordinal);
        Assert.Contains("data-nav-set=\"admin\"", overview, StringComparison.Ordinal);
        Assert.Matches("data-nav-panel=\"admin\"(?![^>]*hidden)", overview);
        Assert.Matches("data-nav-panel=\"agents\"(?![^>]*hidden)", await admin.GetStringAsync("/Credentials"));
        Assert.Matches("data-nav-panel=\"chat\"(?![^>]*hidden)", await admin.GetStringAsync("/"));
    }

    [Fact]
    public async Task While_the_chat_is_switched_off_nothing_of_it_answers_also_not_edit_and_regenerate()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var (browser, token) = await UserAsync();
        var id = (long)AiFactory.Objects(await (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = tag, ["content"] = "before" }, token)).Content.ReadAsStringAsync())[0]["conversationId"]!;

        await SwitchChatAsync(false);
        try
        {
            foreach (var (path, body) in new[]
            {
                ("/chat/api/send", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "now?" }),
                ("/chat/api/edit", new JsonObject { ["conversationId"] = id, ["model"] = tag, ["content"] = "changed?" }),
                ("/chat/api/regenerate", new JsonObject { ["conversationId"] = id }),
            })
            {
                var response = await PostAsync(browser, path, body, token);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Contains("switched off", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            var userId = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<MatAi.Core.Data.MatAiDbContext>().Conversations.FindAsync(id))!.UserId);
            var conversation = await _site.WithScopeAsync(sp => sp.GetRequiredService<ConversationService>().GetAsync(userId, id));
            Assert.Equal(["before", "echo: before"], conversation!.Messages.Select(m => m.Content).ToList());
        }
        finally
        {
            await SwitchChatAsync(true);
        }
    }

    private Task SwitchChatAsync(bool on) => _site.WithScopeAsync(async sp =>
    {
        var settings = sp.GetRequiredService<MatAi.Core.Configuration.SystemConfigService>();
        var config = await settings.GetAsync();
        config.ChatEnabled = on;
        Assert.Empty(await settings.SaveAsync(config, null));
    });
}
