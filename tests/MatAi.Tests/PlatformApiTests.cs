using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MatAi.Web.Platform;
using MatPlatform;

namespace MatAi.Tests;

/// <summary>The platform contract of MatDesign (MatPlatform): the definition is valid, the tiles have their values, the settings are checked, the action runs.</summary>
[Collection(SiteCollection.Name)]
public sealed class PlatformApiTests
{
    private readonly AiFactory _site;

    public PlatformApiTests(AiFactory site)
    {
        _site = site;
    }

    private HttpClient Platform(string? key = AiFactory.PlatformApiKey) => _site.Engine(key);

    [Theory]
    [InlineData("de")]
    [InlineData("en")]
    public void The_definition_is_valid_in_both_languages_and_names_only_icons_of_the_sprite(string language)
    {
        var sprite = MatPlatformValidator.ReadSprite(Path.Combine(WebUiTests.Web, "wwwroot", "matui", "matui-icons.svg"));
        var definition = MatPlatformBuilder.Build(AiPlatform.Describe, language);

        Assert.Empty(MatPlatformValidator.Validate(definition, sprite));
        Assert.Equal("matai", definition.App.Id);
        Assert.Equal(["identity.oidc", "mail.smtp"], definition.Consumes.Select(c => c.Capability).ToList());
        Assert.Equal(["ai.openai", "ai.tools"], definition.Provides.Select(c => c.Capability).ToList());
        Assert.True(definition.Configure.Count <= 10);
        Assert.Equal(["requests24h", "tokensMonth", "costMonth", "failingProfiles", "clients", "conversations", "assistants"], definition.State.Select(s => s.Key).ToList());
    }

    [Fact]
    public async Task The_home_screen_gets_AI_Chat_as_an_icon_of_its_own_and_MatAi_for_its_administrators()
    {
        var api = JsonNode.Parse(await _site.Engine(null).GetStringAsync("/api"))!["contributes"]!;
        var launchers = api["launchers"]!.AsArray();

        // An app with launchers has one icon per launcher instead of its own: AI Chat for everyone, MatAi itself only for its administrators.
        Assert.Equal(["chat", "matai"], launchers.Select(l => (string?)l!["id"]).ToList());
        var chat = launchers[0]!;
        Assert.Equal(("AI Chat", "/img/chat.svg", "/Chat", "#7c3aed"), ((string?)chat["label"], (string?)chat["icon"], (string?)chat["url"], (string?)chat["accent"]));
        Assert.Null(chat["audience"]);
        Assert.Null(chat["roles"]);
        var matai = launchers[1]!;
        Assert.Equal(("admin", "/Overview", "#a21caf"), ((string?)matai["audience"], (string?)matai["url"], (string?)matai["accent"]));
        Assert.Equal(["admin"], matai["roles"]!.AsArray().Select(r => (string?)r).ToList());

        var quick = api["quickActions"]!.AsArray();
        Assert.Contains(quick, q => (string?)q!["launcher"] == "chat" && (string?)q["url"] == "/Chat");
        Assert.All(quick, q => Assert.Contains((string?)q!["launcher"], new[] { "chat", "matai" }));

        var widget = Assert.Single(api["widgets"]!.AsArray())!;
        Assert.Equal(("recentChats", "list", "person", "/Chat"), ((string?)widget["id"], (string?)widget["kind"], (string?)widget["audience"], (string?)widget["url"]));

        // The picture is there, and the key of the platform (a machine) never reads anyone's chats.
        Assert.Equal("image/svg+xml", (await _site.Engine(null).GetAsync("/img/chat.svg")).Content.Headers.ContentType?.MediaType);
        var rows = JsonNode.Parse(await Platform().GetStringAsync("/api/widgets/recentChats"))!["items"]!.AsArray();
        Assert.Empty(rows);
        Assert.Equal(HttpStatusCode.NotFound, (await Platform().GetAsync("/api/widgets/nothing")).StatusCode);
    }

    [Fact]
    public async Task The_definition_and_the_health_are_anonymous_and_the_rest_needs_the_key()
    {
        var anonymous = _site.Engine(null);
        var api = JsonNode.Parse(await anonymous.GetStringAsync("/api"))!;
        Assert.Equal("matai", (string?)api["app"]!["id"]);
        Assert.Equal("#a21caf", (string?)api["app"]!["accent"]);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/health")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/state")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Platform("wrong").GetAsync("/api/state")).StatusCode);
    }

    [Fact]
    public async Task The_state_has_a_value_for_every_tile()
    {
        var values = JsonNode.Parse(await Platform().GetStringAsync("/api/state"))!["values"]!.AsObject();

        Assert.Equal(["requests24h", "tokensMonth", "costMonth", "failingProfiles", "clients", "conversations", "assistants"], values.Select(v => v.Key).ToList());
    }

    [Fact]
    public async Task Configure_saves_valid_values_and_refuses_a_wrong_one_without_saving_anything()
    {
        var platform = Platform();
        var saved = await platform.PutAsJsonAsync("/api/configure", new { values = new { instanceName = "MatAi Test", promptLogDays = 7 } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var values = JsonNode.Parse(await saved.Content.ReadAsStringAsync())!["values"]!;
        Assert.Equal(("MatAi Test", 7), ((string?)values["instanceName"], (int)values["promptLogDays"]!));

        var refused = await platform.PutAsJsonAsync("/api/configure", new { values = new { instanceName = "Changed", publicUrl = "ftp://nope" } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.NotNull(JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!["publicUrl"]);
        Assert.Equal("MatAi Test", (string?)JsonNode.Parse(await platform.GetStringAsync("/api/configure"))!["values"]!["instanceName"]);

        await platform.PutAsJsonAsync("/api/configure", new { values = new { instanceName = "MatAi", promptLogDays = 14 } });
    }

    [Fact]
    public async Task Test_all_profiles_tests_them_and_names_the_failing_ones()
    {
        var tag = AiFactory.Tag();
        await _site.ProfileAsync(tag, "openai");
        await _site.ProfileAsync(tag, "down");

        var response = await Platform().PostAsync("/api/actions/testProfiles", null);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

        Assert.False((bool)json["ok"]!);
        Assert.Contains($"{tag}-down", (string?)json["message"]);
        Assert.DoesNotContain($"{tag}-openai", (string?)json["message"]);
        Assert.Equal(HttpStatusCode.NotFound, (await Platform().PostAsync("/api/actions/nothing", null)).StatusCode);
    }

    [Fact]
    public async Task Without_matidentity_there_is_no_back_channel_logout()
    {
        var response = await _site.Engine(null).PostAsync("/signout-backchannel", new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = "x" }));

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
