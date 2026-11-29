using System.ComponentModel;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace MatAi.Tests;

/// <summary>Tools of a real MCP server for <see cref="McpConnectorTests"/>: one that only reads, one that is destructive (as MatOS marks its tools).</summary>
[McpServerToolType]
public sealed class McpTestTools
{
    [McpServerTool(Name = "list_apps", ReadOnly = true, Idempotent = true, OpenWorld = false), Description("Lists the apps.")]
    public static string ListApps() => "web, db";

    [McpServerTool(Name = "remove_app", Destructive = true, OpenWorld = false), Description("Removes an app.")]
    public static string RemoveApp([Description("The app.")] string name) => "removed " + name;
}

/// <summary>
/// <see cref="McpConnector"/> against a real MCP server of the official SDK (Streamable HTTP, stateless, a bearer token checked like MatOS's endpoint): the tools with
/// what the server says of them, a call with arguments, and a wrong token.
/// </summary>
public sealed class McpConnectorTests : IAsyncLifetime
{
    private const string Token = "mcp-test-token";

    private WebApplication? _server;
    private string _endpoint = string.Empty;
    private IHttpClientFactory _http = default!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddMcpServer().WithHttpTransport(options => options.Stateless = true).WithTools<McpTestTools>();
        _server = builder.Build();
        _server.Use(async (context, next) =>
        {
            if (context.Request.Headers.Authorization != "Bearer " + Token)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next();
        });
        _server.MapMcp("/mcp");
        await _server.StartAsync();
        _endpoint = _server.Urls.First().TrimEnd('/') + "/mcp";
        _http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }
    }

    private UnlockedCredential Server(string? token) => new(new Credential { Name = "matos", Kind = CredentialKind.McpServer, BaseUrl = _endpoint }, token, null);

    [Fact]
    public async Task The_tools_come_with_what_the_server_says_of_them()
    {
        var tools = await new McpConnector(_http).ListToolsAsync(Server(Token), TimeSpan.FromSeconds(10), CancellationToken.None);

        var list = Assert.Single(tools, t => t.Name == "list_apps");
        Assert.True(list.Hints.ReadOnly);
        Assert.NotEqual(true, list.Hints.Destructive);
        var remove = Assert.Single(tools, t => t.Name == "remove_app");
        Assert.True(remove.Hints.Destructive);
        Assert.Equal("Removes an app.", remove.Description);
        Assert.Equal("string", (string?)remove.Schema["properties"]?["name"]?["type"]);
        // The rules: the read runs, the destructive one waits.
        var agent = new Agent { Name = "ops", AllowedCommands = "remove_app" };
        Assert.Equal(ToolVerdict.Run, ToolRules.Mcp(agent, list.Name, list.Hints).Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Mcp(agent, remove.Name, remove.Hints).Verdict);
    }

    [Fact]
    public async Task A_call_passes_its_arguments_and_returns_the_text()
    {
        var outcome = await new McpConnector(_http).CallAsync(Server(Token), "remove_app", new JsonObject { ["name"] = "web" }, TimeSpan.FromSeconds(10), 1000, CancellationToken.None);

        Assert.Equal(ToolRunStatus.Done, outcome.Status);
        Assert.Equal("removed web", outcome.Output);
    }

    [Fact]
    public async Task A_wrong_token_fails_the_call_and_the_list()
    {
        var connector = new McpConnector(_http);

        var outcome = await connector.CallAsync(Server("wrong"), "list_apps", [], TimeSpan.FromSeconds(10), 1000, CancellationToken.None);

        Assert.Equal(ToolRunStatus.Failed, outcome.Status);
        await Assert.ThrowsAnyAsync<Exception>(() => connector.ListToolsAsync(Server("wrong"), TimeSpan.FromSeconds(10), CancellationToken.None));
    }
}
