using System.Net;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Users;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>Every page opens for an administrator; a user may chat and open the own account but no page of the administration; a stranger is sent to the sign-in.</summary>
[Collection(SiteCollection.Name)]
public sealed class PagesTests
{
    private static readonly string[] AdminPages =
    [
        "/", "/Profiles", "/Profiles/Edit", "/Models", "/Models/Edit", "/Policies", "/Policies/Edit", "/Connections", "/Clients", "/Clients/Edit", "/Usage", "/Usage?by=model", "/Usage?by=day", "/Usage/Prompts",
        "/Prices", "/Assistants", "/Assistants/Edit", "/Users", "/Users/Edit", "/Activity", "/Settings", "/Chat", "/Account/Profile", "/Account/Profile?tab=password",
        "/Account/Security",
    ];

    private readonly AiFactory _site;

    public PagesTests(AiFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task Every_page_opens_for_an_administrator_also_with_data()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        var model = await _site.ModelAsync(tag, [(profile, "gpt-test")]);
        var (client, _) = await _site.ClientAsync(tag, logPrompts: true);
        var assistant = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAi.Core.Assistants.AssistantService>()
            .SaveAsync(null, new MatAi.Core.Assistants.AssistantInput(tag, "Help", "Be kind.", tag, "Hello!", true, "https://www.example.com", 1000, 5, 50, 500, 10, false, 3)));
        var browser = await _site.AdminAsync();

        foreach (var page in AdminPages.Concat([$"/Profiles/Edit?id={profile.Id}", $"/Models/Edit?id={model.Id}", $"/Clients/Edit?id={client.Id}", $"/Assistants/Edit?id={assistant.Assistant!.Id}",
                     $"/Assistants/Transcripts?id={assistant.Assistant.Id}", $"/Usage?client={client.Id}", "/Users/Edit?id=1", $"/a/{tag}", $"/a/{tag}?embed=1"]))
        {
            var response = await browser.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{page}: {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task A_user_chats_but_opens_no_page_of_the_administration()
    {
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, "Chatter", null, "User-Password-2026", UserRole.User, mustChangePassword: false));
        var browser = _site.Browser();

        Assert.Equal("/", await AiFactory.SignInAsync(browser, name, "User-Password-2026"));
        var home = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.Equal("/Chat", home.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Chat")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Profile")).StatusCode);

        foreach (var page in new[] { "/Profiles", "/Models", "/Policies", "/Connections", "/Clients/Edit", "/Usage", "/Prices", "/Assistants", "/Users", "/Activity", "/Settings" })
        {
            var response = await browser.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect && response.Headers.Location!.OriginalString.Contains("/Account/AccessDenied", StringComparison.Ordinal), page);
        }
    }

    [Fact]
    public async Task A_stranger_is_sent_to_the_sign_in()
    {
        var browser = _site.Browser();
        foreach (var page in new[] { "/", "/Chat", "/Profiles", "/Settings" })
        {
            var response = await browser.GetAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.StartsWith("http://localhost/Account/Login", response.Headers.Location!.ToString());
        }

        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Login")).StatusCode);
    }

    [Fact]
    public async Task A_wrong_password_is_refused_and_five_lock_the_account()
    {
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, name, null, "Right-Password-2026", UserRole.User, mustChangePassword: false));

        for (var i = 0; i < UserService.MaxFailedSignIns; i++)
        {
            var wrong = await AiFactory.PostFormAsync(_site.Browser(), "/Account/Login?local=1", new Dictionary<string, string> { ["Input.Username"] = name, ["Input.Password"] = "wrong-" + i });
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        }

        var locked = await AiFactory.PostFormAsync(_site.Browser(), "/Account/Login?local=1", new Dictionary<string, string> { ["Input.Username"] = name, ["Input.Password"] = "Right-Password-2026" });
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Contains("locked", await locked.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_profile_key_is_never_sent_back_to_the_page()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai", key: "sk-very-secret-value-123");
        var browser = await _site.AdminAsync();

        var page = await browser.GetStringAsync($"/Profiles/Edit?id={profile.Id}");

        Assert.DoesNotContain("sk-very-secret-value-123", page, StringComparison.Ordinal);
        Assert.Contains("(stored)", page, StringComparison.Ordinal);
        var stored = await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(profile.Id));
        Assert.DoesNotContain("sk-very-secret", stored!.ApiKeyProtected!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_made_on_the_page_shows_its_key_once_and_stores_only_a_hash()
    {
        var tag = AiFactory.Tag();
        var browser = await _site.AdminAsync();

        var response = await AiFactory.PostFormAsync(browser, "/Clients/Edit", new Dictionary<string, string>
        {
            ["Input.ApiId"] = tag,
            ["Input.DisplayName"] = "Page client",
            ["Input.AllModels"] = "true",
            ["Input.Enabled"] = "true",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        var key = System.Text.RegularExpressions.Regex.Match(page, @"MATAI_KEY=(mai-[A-Za-z0-9]{40})").Groups[1].Value;
        Assert.False(string.IsNullOrEmpty(key));
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        var client = await _site.WithScopeAsync(sp => sp.GetRequiredService<ClientService>().FindByApiIdAsync(tag));
        Assert.NotEqual(key, client!.KeyHash);
        Assert.DoesNotContain(key, await browser.GetStringAsync($"/Clients/Edit?id={client.Id}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_virtual_model_is_saved_with_its_routes_in_the_order_of_the_form()
    {
        var tag = AiFactory.Tag();
        var first = await _site.ProfileAsync(tag, "down");
        var second = await _site.ProfileAsync(tag, "openai");
        var browser = await _site.AdminAsync();

        var response = await AiFactory.PostFormAsync(browser, "/Models/Edit", new Dictionary<string, string>
        {
            ["Input.Name"] = tag,
            ["Input.Kind"] = "Chat",
            ["Input.ChatAccess"] = "Everyone",
            ["Input.Enabled"] = "true",
            ["Input.BaseInstructions"] = "Be short.",
            ["Input.Temperature"] = "0.25",
            ["Input.Routes[0].ProfileId"] = first.Id.ToString(),
            ["Input.Routes[0].Model"] = "first-model",
            ["Input.Routes[1].ProfileId"] = second.Id.ToString(),
            ["Input.Routes[1].Model"] = "second-model",
            ["Input.Routes[2].ProfileId"] = second.Id.ToString(),
            ["Input.Routes[2].Model"] = string.Empty,
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var model = await _site.WithScopeAsync(sp => sp.GetRequiredService<VirtualModelService>().FindByNameAsync(tag));
        Assert.Equal([(first.Id, "first-model"), (second.Id, "second-model")], model!.Routes.Select(r => (r.ProfileId, r.Model)).ToList());
        Assert.Equal(("Be short.", 0.25), (model.BaseInstructions, model.Temperature!.Value));
    }
}
