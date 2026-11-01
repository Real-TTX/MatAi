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
}
