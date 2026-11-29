using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Security;
using MatAi.Web.Platform;
using MatPlatform;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// <c>ai.tools</c> (docs/ARCHITECTURE.md "ai.tools"): a broker binds the MCP server of an app, MatAi keeps it as a credential of the vault with a key it made and
/// hands the key to the consumer. The credential stays the binding's (a person changes only its note), no agent gets it without a grant, unbind takes it away.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class ToolBindingTests
{
    private readonly AiFactory _site;

    public ToolBindingTests(AiFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task A_broker_binds_an_mcp_server_the_vault_keeps_its_key_a_rebind_keeps_it_and_unbind_removes_it()
    {
        var consumer = "os-" + AiFactory.Tag();
        var platform = _site.Engine(AiFactory.PlatformApiKey);
        object Body(bool renew = false, string? path = null) => new
        {
            version = 1,
            managedBy = "matos",
            consumer = new { id = consumer, name = "MatOS", url = "https://matos.example.com", internalUrl = "http://matos-web:8030" },
            provider = new { url = "https://ai.example.com", internalUrl = "http://matos-matai-matai:2310" },
            @params = path is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["path"] = path },
            renew,
        };

        var made = await platform.PutAsJsonAsync($"/api/bindings/ai.tools/{consumer}", Body());
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
        var variables = JsonNode.Parse(await made.Content.ReadAsStringAsync())!["variables"]!;
        Assert.Equal("http://matos-matai-matai:2310", (string?)variables["MAT_AI_TOOLS_INTERNAL_URL"]);
        var key = (string)variables["MAT_AI_TOOLS_KEY"]!;
        Assert.StartsWith(CredentialService.ToolKeyPrefix, key, StringComparison.Ordinal);

        var credential = await CredentialAsync(consumer);
        Assert.Equal((CredentialKind.McpServer, "http://matos-web:8030/mcp", consumer, "matos"), (credential.Kind, credential.BaseUrl, credential.BoundTo, credential.ManagedBy));
        Assert.Equal(key, await _site.WithScopeAsync(sp => Task.FromResult(sp.GetRequiredService<ISecretProtector>().Unprotect(credential.SecretProtected!))));

        // The same request again: the same key, not shown; another path moves the address; renew makes a new key.
        var again = JsonNode.Parse(await (await platform.PutAsJsonAsync($"/api/bindings/ai.tools/{consumer}", Body(path: "/api/mcp"))).Content.ReadAsStringAsync())!["variables"]!;
        Assert.True((bool)again["MAT_AI_TOOLS_KEY"]!["isSet"]!);
        Assert.Equal("http://matos-web:8030/api/mcp", (await CredentialAsync(consumer)).BaseUrl);
        var renewed = JsonNode.Parse(await (await platform.PutAsJsonAsync($"/api/bindings/ai.tools/{consumer}", Body(renew: true))).Content.ReadAsStringAsync())!["variables"]!;
        Assert.NotEqual(key, (string)renewed["MAT_AI_TOOLS_KEY"]!);

        var listed = Assert.Single(JsonNode.Parse(await platform.GetStringAsync("/api/bindings"))!["bindings"]!.AsArray(), b => (string?)b!["consumer"] == consumer)!;
        Assert.Equal(("ai.tools", "matos"), ((string)listed["capability"]!, (string)listed["managedBy"]!));

        // A person changes only the note; the credential goes only with the binding.
        await _site.WithScopeAsync(async sp =>
        {
            var vault = sp.GetRequiredService<CredentialService>();
            var (_, errors) = await vault.SaveAsync(credential.Id, new CredentialInput(consumer, CredentialKind.McpServer, BaseUrl: "http://elsewhere:1/mcp"));
            Assert.Contains(errors, e => e.Message.Contains("Only the note", StringComparison.Ordinal));
            var (saved, none) = await vault.SaveAsync(credential.Id, new CredentialInput(consumer, CredentialKind.McpServer, BaseUrl: "http://matos-web:8030/mcp", Note: "MatOS: apps, backups, updates."));
            Assert.Empty(none);
            Assert.Equal("MatOS: apps, backups, updates.", saved!.Note);
            Assert.False(await vault.DeleteAsync(credential.Id));
        });

        Assert.Equal(HttpStatusCode.NotFound, (await platform.DeleteAsync($"/api/bindings/ai.tools/{consumer}?managedBy=manual")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await platform.DeleteAsync($"/api/bindings/ai.tools/{consumer}?managedBy=matos")).StatusCode);
        Assert.Null(await _site.WithScopeAsync(sp => sp.GetRequiredService<CredentialService>().ListBoundAsync().ContinueWith(t => t.Result.FirstOrDefault(c => c.BoundTo == consumer))));
    }

    [Fact]
    public async Task A_credential_made_by_hand_is_not_taken_over_and_a_path_must_be_a_plain_path()
    {
        var tag = AiFactory.Tag();
        await _site.WithScopeAsync(async sp => Assert.Empty((await sp.GetRequiredService<CredentialService>().SaveAsync(null, new CredentialInput(tag, CredentialKind.McpServer, BaseUrl: "https://tools.example.com/mcp"))).Errors));
        object Body(string id, string path) => new { version = 1, managedBy = "matos", consumer = new { id, name = id, internalUrl = "http://app:8080" }, provider = new { }, @params = new { path }, renew = false };
        var platform = _site.Engine(AiFactory.PlatformApiKey);

        var taken = await platform.PutAsJsonAsync($"/api/bindings/ai.tools/{tag}", Body(tag, "/mcp"));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Contains("made by hand", await taken.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await platform.PutAsJsonAsync($"/api/bindings/ai.tools/x{tag}", Body("x" + tag, "/../admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await platform.PutAsJsonAsync($"/api/bindings/ai.tools/x{tag}", Body("x" + tag, "mcp"))).StatusCode);
    }

    [Theory]
    [InlineData("http://matos-web:8030", null, "/mcp", "http://matos-web:8030/mcp")]
    [InlineData(null, "https://matos.example.com/", "/mcp", "https://matos.example.com/mcp")]
    [InlineData("http://app:8080", null, "//evil.example/mcp", null)]
    [InlineData("http://app:8080", null, "/mcp?x=1", null)]
    [InlineData(null, null, "/mcp", null)]
    [InlineData("ftp://app", null, "/mcp", null)]
    public void The_endpoint_is_the_consumers_internal_address_and_a_plain_path(string? internalUrl, string? url, string path, string? endpoint)
        => Assert.Equal(endpoint, AiToolBindings.Endpoint(new MatBindingParty("app", "App", url, internalUrl), path));

    private Task<Credential> CredentialAsync(string consumer)
        => _site.WithScopeAsync(async sp => (await sp.GetRequiredService<CredentialService>().ListBoundAsync()).Single(c => c.BoundTo == consumer));
}
