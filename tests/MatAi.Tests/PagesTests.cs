using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatAi.Core.Entities;
using MatAi.Core.Gateway;
using MatAi.Core.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>Every page opens for an administrator; a user may chat and open the own account but no page of the administration; a stranger is sent to the sign-in.</summary>
[Collection(SiteCollection.Name)]
public sealed class PagesTests
{
    private static readonly string[] AdminPages =
    [
        "/", "/Overview", "/Profiles", "/Profiles/Edit", "/Models", "/Models/Edit", "/Policies", "/Policies/Edit", "/Connections", "/Clients", "/Clients/Edit", "/Usage", "/Usage?by=model", "/Usage?by=day", "/Usage/Prompts",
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
        // The start page is the chat, as in ChatGPT.
        Assert.Contains("data-chat-new", await browser.GetStringAsync("/"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Chat")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Account/Profile")).StatusCode);

        foreach (var page in new[] { "/Overview", "/Profiles", "/Models", "/Policies", "/Connections", "/Clients/Edit", "/Usage", "/Prices", "/Assistants", "/Users", "/Activity", "/Settings" })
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
            // The row the form always shows, untouched: no profile, no model. Only such a row is left out.
            ["Input.Routes[2].ProfileId"] = string.Empty,
            ["Input.Routes[2].Model"] = string.Empty,
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var model = await _site.WithScopeAsync(sp => sp.GetRequiredService<VirtualModelService>().FindByNameAsync(tag));
        Assert.Equal([(first.Id, "first-model"), (second.Id, "second-model")], model!.Routes.Select(r => (r.ProfileId, r.Model)).ToList());
        Assert.Equal(("Be short.", 0.25), (model.BaseInstructions, model.Temperature!.Value));
    }

    [Fact]
    public async Task A_route_with_a_profile_but_no_model_is_an_error_and_never_saved_as_a_model_without_a_route()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        var browser = await _site.AdminAsync();

        var response = await AiFactory.PostFormAsync(browser, "/Models/Edit", new Dictionary<string, string>
        {
            ["Input.Name"] = tag,
            ["Input.Kind"] = "Chat",
            ["Input.ChatAccess"] = "Everyone",
            ["Input.Enabled"] = "true",
            ["Input.Routes[0].ProfileId"] = profile.Id.ToString(),
            ["Input.Routes[0].Model"] = string.Empty,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Every route needs the name of the model at the provider.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Null(await _site.WithScopeAsync(sp => sp.GetRequiredService<VirtualModelService>().FindByNameAsync(tag)));
    }

    [Fact]
    public async Task A_model_saved_without_a_route_says_so_and_its_page_warns()
    {
        var tag = AiFactory.Tag();
        var browser = await _site.AdminAsync();

        var response = await AiFactory.PostFormAsync(browser, "/Models/Edit", new Dictionary<string, string>
        {
            ["Input.Name"] = tag,
            ["Input.Kind"] = "Chat",
            ["Input.ChatAccess"] = "Everyone",
            ["Input.Enabled"] = "true",
            ["Input.Routes[0].ProfileId"] = string.Empty,
            ["Input.Routes[0].Model"] = string.Empty,
        });

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var page = await browser.GetStringAsync(response.Headers.Location!.OriginalString);
        Assert.Contains("Saved, but it has no route yet", page, StringComparison.Ordinal);
        Assert.Contains("It has no route yet", page, StringComparison.Ordinal);
        // The untouched row of the form chooses no profile: it does not look like a route.
        Assert.Contains("<option value=\"\" selected=\"selected\">Choose a profile …</option>", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_route_form_gets_the_models_of_a_profile_as_json_suited_to_the_kind_and_a_failing_provider_marks_nothing()
    {
        var tag = AiFactory.Tag();
        var openai = await _site.ProfileAsync(tag, "openai");
        var down = await _site.ProfileAsync(tag, "down");
        var browser = await _site.AdminAsync();

        var listed = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={openai.Id}&kind=Chat"))!;
        Assert.Equal(["gpt-test", "gpt-test-mini"], listed["models"]!.AsArray().Select(m => (string?)m).ToList());
        Assert.False((bool)listed["suggested"]!);
        Assert.Null((string?)listed["error"]);
        // A key's provider lists alphabetically: the form chooses nothing by itself (the first is often no chat model).
        Assert.Null((string?)listed["preferred"]);

        var failed = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={down.Id}&kind=Chat"))!;
        Assert.Empty(failed["models"]!.AsArray());
        Assert.False(string.IsNullOrEmpty((string?)failed["error"]));
        Assert.False((await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().FindAsync(down.Id)))!.IsFailing);

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/Models/Edit?handler=ProfileModels&profile=999999")).StatusCode);
        var page = await browser.GetStringAsync("/Models/Edit");
        Assert.Contains("data-models-url=\"/Models/Edit?handler=ProfileModels\"", page, StringComparison.Ordinal);
        Assert.Contains($"{openai.Name} (OpenAI-compatible)", page, StringComparison.Ordinal);

        // Not for a user: the list is the administration's.
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAi.Core.Users.UserService>().CreateAsync(name, name, null, "Models-Password-2026", UserRole.User, mustChangePassword: false));
        var user = _site.Browser();
        await AiFactory.SignInAsync(user, name, "Models-Password-2026");
        Assert.NotEqual(HttpStatusCode.OK, (await user.GetAsync($"/Models/Edit?handler=ProfileModels&profile={openai.Id}")).StatusCode);
    }

    [Fact]
    public async Task Azure_has_no_list_to_choose_from_and_gemini_lists_only_what_matai_can_call()
    {
        var tag = AiFactory.Tag();
        var azure = await _site.ProfileAsync(tag, "openai", ProviderKind.AzureOpenAi);
        var gemini = await _site.ProfileAsync(tag, "gemini", ProviderKind.Gemini);
        var browser = await _site.AdminAsync();

        var deployments = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={azure.Id}&kind=Chat"))!;
        Assert.Empty(deployments["models"]!.AsArray());
        Assert.Contains("deployment", (string?)deployments["note"], StringComparison.Ordinal);

        var listed = JsonNode.Parse(await browser.GetStringAsync($"/Models/Edit?handler=ProfileModels&profile={gemini.Id}&kind=Chat"))!;
        Assert.Equal(["gemini-test"], listed["models"]!.AsArray().Select(m => (string?)m).ToList());
    }

    [Fact]
    public async Task A_policy_that_only_matches_a_model_does_not_keep_it_from_being_deleted_a_target_does()
    {
        var tag = AiFactory.Tag();
        var openai = await _site.ProfileAsync(tag, "openai");
        var old = await _site.ModelAsync(tag + "-old", [(openai, "gpt-test")]);
        var target = await _site.ModelAsync(tag + "-new", [(openai, "gpt-test")]);
        await _site.WithScopeAsync(async sp =>
        {
            var (policy, errors) = await sp.GetRequiredService<PolicyService>().SaveAsync(null, new PolicyInput(tag, true, null, null, old.Name, PolicyAction.Route, target.Name, null));
            Assert.True(policy is not null, string.Join(", ", errors.Values));

            var models = sp.GetRequiredService<VirtualModelService>();
            Assert.Contains("the policy " + tag, await models.DeleteAsync(target.Id), StringComparison.Ordinal);
            Assert.Null(await models.DeleteAsync(old.Id));
        });
    }

    [Fact]
    public async Task An_assistant_keeps_the_model_as_the_model_spells_it_so_a_rename_follows()
    {
        var tag = AiFactory.Tag();
        var openai = await _site.ProfileAsync(tag, "openai");
        var model = await _site.ModelAsync(tag + "-m", [(openai, "gpt-test")]);
        await _site.WithScopeAsync(async sp =>
        {
            var input = new MatAi.Core.Assistants.AssistantInput(tag, "Helper " + tag, null, model.Name.ToUpperInvariant(), null, false, null, 1000, 5, 100, 500, 10, false, 0);
            var (assistant, errors) = await sp.GetRequiredService<MatAi.Core.Assistants.AssistantService>().SaveAsync(null, input);
            Assert.True(assistant is not null, string.Join(", ", errors.Values));
            Assert.Equal(model.Name, assistant!.VirtualModel);

            var models = sp.GetRequiredService<VirtualModelService>();
            var found = (await models.FindAsync(model.Id))!;
            var (renamed, renameErrors) = await models.SaveAsync(model.Id, new VirtualModelInput(tag + "-r", null, ModelKind.Chat, false, true, null, null, null, null, null, null, null, null, false,
                ChatAccess.Everyone, found.Routes.Select(r => new RouteInput(r.ProfileId, r.Model)).ToList()));
            Assert.True(renamed is not null, string.Join(", ", renameErrors.Values));
        });

        var after = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAi.Core.Data.MatAiDbContext>().Assistants.AsNoTracking().SingleAsync(a => a.Slug == tag));
        Assert.Equal(tag + "-r", after.VirtualModel);
    }

    [Fact]
    public async Task The_prices_suggest_only_route_models_that_no_price_covers_a_prefix_included()
    {
        var tag = AiFactory.Tag();
        var openai = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(openai, tag + "-covered-mini"), (openai, tag + "-open")]);
        Assert.Null(await _site.WithScopeAsync(sp => sp.GetRequiredService<UsageService>().SavePriceAsync(null, tag + "-covered*", 1, 2)));

        var page = await (await _site.AdminAsync()).GetStringAsync("/Prices");
        Assert.Contains($"<option value=\"{tag}-open\">", page, StringComparison.Ordinal);
        Assert.DoesNotContain($"<option value=\"{tag}-covered-mini\">", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_model_can_start_with_the_profile_and_model_of_the_link_on_a_profile_page()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        var browser = await _site.AdminAsync();

        var page = await browser.GetStringAsync($"/Models/Edit?profile={profile.Id}&model=gpt-test");

        Assert.Contains($"<option value=\"{profile.Id}\" selected=\"selected\" data-kind=\"OpenAiCompatible\">", page, StringComparison.Ordinal);
        Assert.Contains("value=\"gpt-test\"", page, StringComparison.Ordinal);
        Assert.Contains("Add a virtual model with this profile", await browser.GetStringAsync($"/Profiles/Edit?id={profile.Id}"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_selects_of_virtual_models_say_what_a_model_lacks_and_a_new_agent_starts_on_one_that_answers()
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, "openai");
        var off = await _site.ProfileAsync(tag + "o", "openai");
        await _site.ModelAsync(tag + "-ok", [(profile, "gpt-test")]);
        await _site.ModelAsync(tag + "-none", []);
        await _site.ModelAsync(tag + "-off", [(off, "gpt-test")]);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ProfileService>().SaveAsync(off.Id, new ProfileInput(off.Name, off.Kind, off.BaseUrl, null, null, null, Enabled: false)));
        var browser = await _site.AdminAsync();

        foreach (var path in new[] { "/Agents/Edit", "/Assistants/Edit", "/Settings", "/Policies/Edit" })
        {
            var html = await browser.GetStringAsync(path);
            Assert.Contains($">{tag}-ok</option>", html, StringComparison.Ordinal);
            Assert.Contains($">{tag}-none (no route yet)</option>", html, StringComparison.Ordinal);
            Assert.Contains($">{tag}-off (its profiles are off or not connected)</option>", html, StringComparison.Ordinal);
            if (path is "/Agents/Edit" or "/Assistants/Edit")
            {
                // A new one starts on a model that answers (default only when it does).
                var selected = Regex.Match(html, "<select[^>]*Input_VirtualModel[^>]*>.*?<option value=\"([^\"]+)\" selected=\"selected\">([^<]+)</option>", RegexOptions.Singleline);
                Assert.True(selected.Success, path);
                Assert.Equal(selected.Groups[1].Value, selected.Groups[2].Value);
            }
        }

        // The settings offer chat models only; the chat offers only what answers.
        Assert.DoesNotContain(">embed", await browser.GetStringAsync("/Settings"), StringComparison.Ordinal);
        var chat = await browser.GetStringAsync("/Chat");
        Assert.Contains($">{tag}-ok<", chat, StringComparison.Ordinal);
        Assert.DoesNotContain($">{tag}-off<", chat, StringComparison.Ordinal);
    }
}
