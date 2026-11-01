using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Web.Api;

namespace MatAi.Tests;

/// <summary>
/// The engine API for Mattiverse, pinned: the status, the clients (a key only when it was made now, never in a list), <c>managedBy</c> and its 409, the setting
/// <c>setupCompleted</c>, the key (503 without one configured, 401 for a wrong one).
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class EngineApiTests
{
    private readonly AiFactory _site;

    public EngineApiTests(AiFactory site)
    {
        _site = site;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response) => (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

    [Fact]
    public async Task Status_names_the_app_its_version_the_api_version_and_the_openai_path()
    {
        var json = await ReadAsync(await _site.Engine().GetAsync("/api/v1/status"));

        Assert.Equal(["ok", "app", "version", "apiVersion", "openAiPath"], json.Select(p => p.Key).ToList());
        Assert.True((bool)json["ok"]!);
        Assert.Equal("matai", (string?)json["app"]);
        Assert.False(string.IsNullOrEmpty((string?)json["version"]));
        Assert.Equal(1, (int)json["apiVersion"]!);
        Assert.Equal("/v1", (string?)json["openAiPath"]);
    }

    [Fact]
    public async Task A_wrong_or_missing_key_is_401_with_an_error_and_the_cookie_counts_for_nothing()
    {
        foreach (var key in new[] { null, "wrong", AiFactory.PlatformApiKey })
        {
            var response = await _site.Engine(key).GetAsync("/api/v1/clients");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.NotNull((string?)(await ReadAsync(response))["error"]);
        }

        var admin = await _site.AdminAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/v1/status")).StatusCode);
    }

    [Fact]
    public async Task A_client_is_created_with_201_and_its_key_once_then_changed_with_200_and_no_key()
    {
        var id = AiFactory.Tag();
        var engine = _site.Engine();

        var created = await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"MatSplit","managedBy":"mattiverse","allowedAliases":["default","fast"],"monthlyTokenBudget":null,"renewSecret":false}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var first = await ReadAsync(created);
        Assert.Equal(["id", "key", "created"], first.Select(p => p.Key).ToList());
        Assert.Equal(id, (string?)first["id"]);
        Assert.True((bool)first["created"]!);
        var key = (string)first["key"]!;
        Assert.StartsWith("mai-", key);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        var again = await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"MatSplit 2","managedBy":"mattiverse","allowedAliases":null,"monthlyTokenBudget":50000,"renewSecret":false}"""));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var second = await ReadAsync(again);
        Assert.Equal(["id", "created"], second.Select(p => p.Key).ToList());
        Assert.False((bool)second["created"]!);
        // The key did not change.
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        var renewed = await ReadAsync(await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"MatSplit","managedBy":"mattiverse","renewSecret":true}""")));
        var newKey = (string)renewed["key"]!;
        Assert.NotEqual(key, newKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(newKey).GetAsync("/v1/models")).StatusCode);
    }

    [Fact]
    public async Task The_list_has_the_exact_fields_and_never_a_key()
    {
        var id = AiFactory.Tag();
        var engine = _site.Engine();
        await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"MatBu","managedBy":"mattiverse","allowedAliases":["default"],"monthlyTokenBudget":1000}"""));
        await engine.PutAsync($"/api/v1/clients/{id}-all", Body("""{"displayName":"MatDo","managedBy":"mattiverse","allowedAliases":null}"""));

        var text = await (await engine.GetAsync("/api/v1/clients")).Content.ReadAsStringAsync();
        var list = JsonNode.Parse(text)!.AsArray();
        var item = list.Single(c => (string?)c!["id"] == id)!.AsObject();

        Assert.Equal(["id", "displayName", "managedBy", "allowedAliases", "monthlyTokenBudget", "tokensThisMonth", "lastUsedUtc"], item.Select(p => p.Key).ToList());
        Assert.Equal(("MatBu", "mattiverse", 1000L, 0L), ((string?)item["displayName"], (string?)item["managedBy"], (long)item["monthlyTokenBudget"]!, (long)item["tokensThisMonth"]!));
        Assert.Equal(["default"], item["allowedAliases"]!.AsArray().Select(a => (string?)a).ToList());
        Assert.Null(item["lastUsedUtc"]);
        Assert.Null(list.Single(c => (string?)c!["id"] == id + "-all")!["allowedAliases"]);
        Assert.DoesNotContain("mai-", text, StringComparison.Ordinal);
        Assert.DoesNotContain("key", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Tokens_and_the_last_call_of_a_client_show_in_the_list()
    {
        var tag = AiFactory.Tag();
        var ok = await _site.ProfileAsync(tag, "openai");
        await _site.ModelAsync(tag, [(ok, "gpt-test")]);
        var engine = _site.Engine();
        var key = (string)(await ReadAsync(await engine.PutAsync($"/api/v1/clients/{tag}", Body("""{"displayName":"App","managedBy":"mattiverse"}"""))))["key"]!;
        var chat = new JsonObject { ["model"] = tag, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }) };
        Assert.Equal(HttpStatusCode.OK, (await _site.OpenAi(key).PostAsync("/v1/chat/completions", Body(chat.ToJsonString()))).StatusCode);

        var item = JsonNode.Parse(await engine.GetStringAsync("/api/v1/clients"))!.AsArray().Single(c => (string?)c!["id"] == tag)!;

        Assert.Equal(18, (long)item["tokensThisMonth"]!);
        Assert.NotNull((string?)item["lastUsedUtc"]);
    }

    [Fact]
    public async Task Another_owner_or_a_client_made_by_hand_is_409_and_stays()
    {
        var id = AiFactory.Tag();
        var engine = _site.Engine();
        await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"Theirs","managedBy":"someone-else"}"""));
        var (_, _) = await _site.ClientAsync(id + "-hand");

        var put = await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"Mine","managedBy":"mattiverse"}"""));
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        Assert.NotNull((string?)(await ReadAsync(put))["error"]);
        Assert.Equal(HttpStatusCode.Conflict, (await engine.PutAsync($"/api/v1/clients/{id}-hand", Body("""{"displayName":"Mine","managedBy":"mattiverse"}"""))).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await engine.DeleteAsync($"/api/v1/clients/{id}?managedBy=mattiverse")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await engine.DeleteAsync($"/api/v1/clients/{id}-hand?managedBy=mattiverse")).StatusCode);
        var list = JsonNode.Parse(await engine.GetStringAsync("/api/v1/clients"))!.AsArray();
        Assert.Equal("Theirs", (string?)list.Single(c => (string?)c!["id"] == id)!["displayName"]);
    }

    [Fact]
    public async Task Delete_is_204_then_404_and_the_key_stops_working()
    {
        var id = AiFactory.Tag();
        var engine = _site.Engine();
        var key = (string)(await ReadAsync(await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"Gone","managedBy":"mattiverse"}"""))))["key"]!;

        Assert.Equal(HttpStatusCode.NoContent, (await engine.DeleteAsync($"/api/v1/clients/{id}?managedBy=mattiverse")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await engine.DeleteAsync($"/api/v1/clients/{id}?managedBy=mattiverse")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _site.OpenAi(key).GetAsync("/v1/models")).StatusCode);

        // The id can be used again.
        Assert.Equal(HttpStatusCode.Created, (await engine.PutAsync($"/api/v1/clients/{id}", Body("""{"displayName":"Back","managedBy":"mattiverse"}"""))).StatusCode);
    }

    [Fact]
    public async Task A_wrong_id_or_body_is_400()
    {
        var engine = _site.Engine();

        Assert.Equal(HttpStatusCode.BadRequest, (await engine.PutAsync("/api/v1/clients/Not_Valid", Body("""{"displayName":"x","managedBy":"mattiverse"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await engine.PutAsync("/api/v1/clients/x", Body("""{"displayName":"x"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await engine.PutAsync("/api/v1/clients/valid-id", Body("not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await engine.PutAsync("/api/v1/clients/valid-id", Body("""{"monthlyTokenBudget":-5}"""))).StatusCode);
    }

    [Fact]
    public async Task Settings_say_and_set_whether_the_setup_is_done()
    {
        var engine = _site.Engine();

        var current = await ReadAsync(await engine.GetAsync("/api/v1/settings"));
        Assert.Equal(["setupCompleted"], current.Select(p => p.Key).ToList());
        // Development has the test account, so the setup is done.
        Assert.True((bool)current["setupCompleted"]!);

        var put = await engine.PutAsJsonAsync("/api/v1/settings", new { setupCompleted = true });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True((bool)(await ReadAsync(put))["setupCompleted"]!);
    }
}

/// <summary>Without <c>MATAI_API_KEY</c> the engine API answers 503 to everyone.</summary>
[Collection(SiteCollection.Name)]
public sealed class EngineApiWithoutKeyTests : IClassFixture<NoKeyFactory>
{
    private readonly NoKeyFactory _site;

    public EngineApiWithoutKeyTests(NoKeyFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task Every_call_is_503_with_an_error()
    {
        foreach (var key in new[] { null, AiFactory.EngineKey })
        {
            var response = await _site.Engine(key).GetAsync("/api/v1/status");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(EngineApiOptions.KeyVariable, (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]);
        }
    }
}

/// <summary><c>MATAI_ADMIN_PASSWORD</c>: a headless install by Mattiverse.</summary>
[Collection(SiteCollection.Name)]
public sealed class SeededAdminTests : IClassFixture<SeededFactory>
{
    private readonly SeededFactory _site;

    public SeededAdminTests(SeededFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task The_administrator_admin_exists_without_a_forced_change_and_the_setup_is_done()
    {
        var browser = _site.Browser();

        // No first-run page.
        var setup = await browser.GetAsync("/Setup");
        Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
        Assert.DoesNotContain("/Setup", setup.Headers.Location!.OriginalString, StringComparison.Ordinal);

        Assert.Equal("/", await AiFactory.SignInAsync(browser, "admin", SeededFactory.Password));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Settings")).StatusCode);
        Assert.True((bool)JsonNode.Parse(await _site.Engine().GetStringAsync("/api/v1/settings"))!["setupCompleted"]!);
        // Production: no development account.
        var dev = await AiFactory.PostFormAsync(_site.Browser(), "/Account/Login?local=1", new Dictionary<string, string> { ["Input.Username"] = "admin@example.com", ["Input.Password"] = "Start12345" });
        Assert.Equal(HttpStatusCode.OK, dev.StatusCode);
    }
}
