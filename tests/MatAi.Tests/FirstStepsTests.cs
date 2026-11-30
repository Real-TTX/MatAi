using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Configuration;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Providers.ChatGpt;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The way the owner got stuck, on a MatAi of its own: a ChatGPT account connected, then the step on its page routes the standard models (default, fast,
/// smart, vision) to it with one of its models, and the chat and /v1 answer through it. And the model of new conversations follows a rename.
/// </summary>
public sealed class FirstStepsTests : IClassFixture<FreshFactory>
{
    private readonly FreshFactory _site;

    public FirstStepsTests(FreshFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task After_connecting_a_chatgpt_account_its_page_routes_the_standard_models_to_it_and_the_chat_and_the_apps_answer()
    {
        var tag = AiFactory.Tag();
        var profile = await ChatGptSiteTests.ConnectedAsync(_site, tag);
        var browser = await _site.AdminAsync();
        var page = $"/Profiles/Edit?id={profile.Id}";

        // A fresh MatAi: the chat has nothing yet, /v1 answers 503 for default.
        Assert.Contains("There is no model for the chat yet", await browser.GetStringAsync("/Chat"), StringComparison.Ordinal);
        var html = await browser.GetStringAsync(page);
        Assert.Contains("Use the profile", html, StringComparison.Ordinal);
        Assert.Contains("data-models-url=\"/Models/Edit?handler=ProfileModels&amp;profile=" + profile.Id + "&amp;kind=Chat\"", html, StringComparison.Ordinal);
        Assert.Contains("have no route yet", html, StringComparison.Ordinal);

        var routed = await AiFactory.PostFormAsync(browser, page, new Dictionary<string, string> { ["model"] = "gpt-text" }, page + "&handler=RouteModels");
        Assert.Equal(HttpStatusCode.Redirect, routed.StatusCode);
        Assert.Contains("now answer through " + profile.Name + " (gpt-text)", await browser.GetStringAsync(page), StringComparison.Ordinal);

        var models = await _site.WithScopeAsync(sp => sp.GetRequiredService<VirtualModelService>().ListAsync());
        foreach (var name in new[] { "default", "fast", "smart", "vision" })
        {
            var model = models.Single(m => m.Name == name);
            Assert.Equal([(profile.Id, "gpt-text")], model.Routes.Select(r => (r.ProfileId, r.Model)).ToList());
        }

        Assert.Empty(models.Single(m => m.Name == "embed").Routes); // a ChatGPT account has no embeddings

        // The apps: /v1 with default.
        var (_, key) = await _site.ClientAsync(tag);
        var response = await _site.OpenAi(key).PostAsync("/v1/chat/completions",
            new StringContent(new JsonObject { ["model"] = "default", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hello" }) }.ToJsonString(), Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        Assert.False(string.IsNullOrEmpty((string?)JsonNode.Parse(body)!["choices"]![0]!["message"]!["content"]));

        // The chat offers default and answers through it.
        var token = await AiFactory.TokenAsync(browser, "/Chat");
        Assert.Contains(">default</option>", await browser.GetStringAsync("/Chat"), StringComparison.Ordinal);
        using var send = new HttpRequestMessage(HttpMethod.Post, "/chat/api/send")
        {
            Content = new StringContent(new JsonObject { ["model"] = "default", ["content"] = "hello" }.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        send.Headers.Add("RequestVerificationToken", token);
        var chat = await (await browser.SendAsync(send)).Content.ReadAsStringAsync();
        var events = AiFactory.Objects(chat);
        Assert.DoesNotContain(events, e => (string?)e["type"] == "error");
        Assert.Equal("done", (string?)events[^1]["type"]);

        // Nothing is left without a route: the step says so.
        Assert.Contains("Every chat model has a route", await browser.GetStringAsync(page), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_model_of_new_conversations_follows_a_rename_and_must_name_a_chat_model()
    {
        var tag = AiFactory.Tag();
        await _site.ModelAsync(tag, []);
        var config = _site.Services.GetRequiredService<SystemConfigService>();
        var settings = await config.GetAsync();
        settings.DefaultChatModel = tag;
        Assert.Empty(await config.SaveAsync(settings, [tag, "default"]));

        await _site.WithScopeAsync(async sp =>
        {
            var models = sp.GetRequiredService<VirtualModelService>();
            var model = (await models.FindByNameAsync(tag))!;
            var (saved, errors) = await models.SaveAsync(model.Id, new VirtualModelInput(tag + "-new", null, ModelKind.Chat, false, true, null, null, null, null, null, null, null, null, false, ChatAccess.Everyone, []));
            Assert.True(saved is not null, string.Join(", ", errors.Values));

            // In use as the model of new conversations: it cannot be deleted.
            Assert.Contains("the model of new conversations", await models.DeleteAsync(model.Id), StringComparison.Ordinal);
        });

        Assert.Equal(tag + "-new", (await config.GetAsync()).DefaultChatModel);

        // Through the platform API (MatOS): a name that is no chat model is refused, embed too.
        var platform = _site.Engine(AiFactory.PlatformApiKey);
        foreach (var wrong in new[] { "no-such-model", "embed" })
        {
            var refused = await platform.PutAsJsonAsync("/api/configure", new { values = new { defaultChatModel = wrong } });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.NotNull(JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!["defaultChatModel"]);
        }

        var saved = await platform.PutAsJsonAsync("/api/configure", new { values = new { defaultChatModel = "default" } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("default", (await config.GetAsync()).DefaultChatModel);
    }
}
