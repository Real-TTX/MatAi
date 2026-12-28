using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Chat;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The vault and the agents with the whole site in memory: secrets are encrypted and never come back, an agent uses only what it is granted, a command runs,
/// waits for the person or is refused by the rules, the person approves or denies in the chat, every call is in the log. The model is
/// <see cref="FakeProvider"/>'s <c>agent</c> mode, SSH and MCP are <see cref="FakeSsh"/> and <see cref="FakeMcp"/>.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class AgentTests
{
    private readonly AiFactory _site;

    public AgentTests(AiFactory site)
    {
        _site = site;
    }

    // ------------------------------------------------------------------ the vault

    [Fact]
    public async Task A_secret_is_stored_encrypted_and_never_comes_back_into_a_page()
    {
        var tag = AiFactory.Tag();
        const string token = "tok-very-secret-0123456789";
        var api = await CredentialAsync(new CredentialInput(tag + "-api", CredentialKind.ApiToken, BaseUrl: "https://api.example.com/v1", Secret: token));
        var ssh = await CredentialAsync(new CredentialInput(tag + "-pw", CredentialKind.SshPassword, "db.test", 2222, "ops", Secret: "pw-very-secret-42"));

        var stored = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Credentials.AsNoTracking().SingleAsync(c => c.Id == api.Id));
        Assert.NotNull(stored.SecretProtected);
        Assert.DoesNotContain(token, stored.SecretProtected, StringComparison.Ordinal);
        Assert.Equal("Authorization", stored.HeaderName);
        Assert.Equal("Bearer", stored.Scheme);

        var admin = await _site.AdminAsync();
        foreach (var page in new[] { "/Credentials", "/Credentials/Edit?id=" + api.Id, "/Credentials/Edit?id=" + ssh.Id })
        {
            var html = await admin.GetStringAsync(page);
            Assert.DoesNotContain(token, html, StringComparison.Ordinal);
            Assert.DoesNotContain("pw-very-secret-42", html, StringComparison.Ordinal);
            Assert.DoesNotContain(stored.SecretProtected, html, StringComparison.Ordinal);
        }

        // A change without a secret keeps the stored one.
        await _site.WithScopeAsync(async sp =>
        {
            var (saved, errors) = await sp.GetRequiredService<CredentialService>().SaveAsync(api.Id, new CredentialInput(tag + "-api", CredentialKind.ApiToken, BaseUrl: "https://api.example.com/v2"));
            Assert.Empty(errors);
            Assert.Equal(stored.SecretProtected, saved!.SecretProtected);
        });
    }

    [Fact]
    public async Task Ssh_key_pair_is_made_on_save_and_only_its_public_key_is_shown()
    {
        var tag = AiFactory.Tag();
        var key = await CredentialAsync(new CredentialInput(tag, CredentialKind.SshKey, "web-1.test", null, "deploy", Generate: true));

        Assert.StartsWith("ssh-ed25519 ", key.PublicKey, StringComparison.Ordinal);
        Assert.EndsWith("matai:" + tag, key.PublicKey, StringComparison.Ordinal);
        var html = await (await _site.AdminAsync()).GetStringAsync("/Credentials/Edit?id=" + key.Id);
        Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(key.PublicKey!), html, StringComparison.Ordinal);
        Assert.Contains(System.Text.Encodings.Web.HtmlEncoder.Default.Encode(key.Fingerprint!), html, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", html, StringComparison.Ordinal);

        var plain = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Credentials.AsNoTracking().SingleAsync(c => c.Id == key.Id));
        Assert.DoesNotContain("PRIVATE KEY", plain.SecretProtected!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_vault_checks_what_is_entered()
    {
        var tag = AiFactory.Tag();
        await _site.WithScopeAsync(async sp =>
        {
            var vault = sp.GetRequiredService<CredentialService>();
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput("Bad Name", CredentialKind.SshKey, "h", null, "u", Generate: true), null), e => e.Field == "Name");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.SshKey, "", null, "u", Generate: true), null), e => e.Field == "Host");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.SshKey, "h", 70000, "u", Generate: true), null), e => e.Field == "Port");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.SshKey, "h", null, "u", Secret: "not a key"), null), e => e.Field == "Secret");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.SshKey, "h", null, "u"), null), e => e.Field == "Secret");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.ApiToken, BaseUrl: "ftp://x", Secret: "t"), null), e => e.Field == "BaseUrl");
            Assert.Contains(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.ApiToken, BaseUrl: "https://x"), null), e => e.Field == "Secret");
            Assert.Empty(await vault.ValidateAsync(null, new CredentialInput(tag, CredentialKind.McpServer, BaseUrl: "https://matos.test/mcp"), null));
        });
    }

    [Fact]
    public async Task Only_a_granted_agent_unlocks_a_credential_and_a_delete_ends_every_grant()
    {
        var tag = AiFactory.Tag();
        var key = await CredentialAsync(new CredentialInput(tag, CredentialKind.SshKey, "web-1.test", null, "deploy", Generate: true));
        var model = await AgentModelAsync(tag);
        var granted = await AgentAsync(tag + "-a", model, [key.Id]);
        var other = await AgentAsync(tag + "-b", model, []);

        await _site.WithScopeAsync(async sp =>
        {
            var vault = sp.GetRequiredService<CredentialService>();
            var unlocked = await vault.UnlockAsync(granted.Id, key.Id);
            Assert.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", unlocked!.Secret, StringComparison.Ordinal);
            Assert.Null(await vault.UnlockAsync(other.Id, key.Id));

            Assert.True(await vault.DeleteAsync(key.Id));
            Assert.Null(await vault.UnlockAsync(granted.Id, key.Id));
            Assert.Empty(await vault.GrantedAsync(granted.Id));
            var row = await sp.GetRequiredService<MatAiDbContext>().Credentials.IgnoreQueryFilters().AsNoTracking().SingleAsync(c => c.Id == key.Id);
            Assert.Null(row.SecretProtected);
        });
    }

    // ------------------------------------------------------------------ a turn in the chat

    [Fact]
    public async Task An_allowed_command_runs_without_asking_and_the_agent_answers_with_its_result()
    {
        var (agent, _, host) = await SetupAsync(allowed: "uptime");
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: uptime" });

        Assert.Equal("start", (string?)events[0]["type"]);
        var tool = events.Last(e => (string?)e["type"] == "tool");
        Assert.Equal("done", (string?)tool["run"]!["status"]);
        Assert.Equal("ran: uptime", (string?)tool["run"]!["output"]);
        Assert.Equal("mat-pill--ok", (string?)tool["run"]!["tone"]);
        Assert.Equal("done: exit code 0", (string?)events.Last(e => (string?)e["type"] == "text")["text"]);
        Assert.Equal("done", (string?)events[^1]["type"]);
        Assert.Equal(["uptime"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());

        var run = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.AsNoTracking().SingleAsync(r => r.AgentId == agent.Id));
        Assert.True(run.Automatic);
        Assert.Equal(ToolRunStatus.Done, run.Status);
        Assert.Equal(DevAccount.Username, run.Username);
        Assert.Equal("deploy@" + host, run.Target);

        // The usage is the agent's, and the first connection pinned the host key.
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            Assert.Contains(await db.Usage.AsNoTracking().Where(u => u.AgentId == agent.Id).ToListAsync(), u => u.Source == UsageSource.Agent);
            var credential = await db.Credentials.AsNoTracking().SingleAsync(c => c.Id == run.CredentialId);
            Assert.Equal(FakeSsh.HostKey, credential.HostKey);
            Assert.Equal(1, credential.UseCount);
        });
    }

    [Fact]
    public async Task A_command_that_changes_something_waits_and_a_denial_never_runs_it()
    {
        var (agent, _, host) = await SetupAsync(allowed: "rm *");
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: rm -rf /tmp/x" });

        var approval = events.Single(e => (string?)e["type"] == "approval");
        Assert.Equal("waiting", (string?)approval["run"]!["status"]);
        Assert.Contains("rm", (string?)approval["run"]!["reason"], StringComparison.Ordinal);
        Assert.DoesNotContain(events, e => (string?)e["type"] == "done");
        Assert.Empty(FakeSsh.Instance.To(host));
        var conversationId = (long)events[0]["conversationId"]!;
        Assert.Contains("Approve and run", await browser.GetStringAsync("/Chat?c=" + conversationId), StringComparison.Ordinal);

        var decided = await DecideAsync(browser, token, (long)approval["run"]!["id"]!, approve: false);

        Assert.Equal("denied", (string?)decided.Single(e => (string?)e["type"] == "tool")["run"]!["status"]);
        Assert.StartsWith("done: A person denied this call", (string?)decided.Last(e => (string?)e["type"] == "text")["text"], StringComparison.Ordinal);
        Assert.Empty(FakeSsh.Instance.To(host));
        Assert.DoesNotContain("Approve and run", await browser.GetStringAsync("/Chat?c=" + conversationId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approved_command_runs_once_and_a_second_decision_is_refused()
    {
        var (agent, _, host) = await SetupAsync();
        var (browser, token) = await AdminChatAsync();
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: systemctl restart nginx" });
        var runId = (long)events.Single(e => (string?)e["type"] == "approval")["run"]!["id"]!;

        var decided = await DecideAsync(browser, token, runId, approve: true);

        Assert.Equal(["running", "done"], decided.Where(e => (string?)e["type"] == "tool").Select(e => (string?)e["run"]!["status"]).ToList());
        Assert.Equal("done: exit code 0", (string?)decided.Last(e => (string?)e["type"] == "text")["text"]);
        Assert.Equal(["systemctl restart nginx"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        var again = await PostAsync(browser, "/chat/api/decide", new JsonObject { ["runId"] = runId, ["approve"] = true }, token);
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        Assert.Single(FakeSsh.Instance.To(host));

        var run = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.AsNoTracking().SingleAsync(r => r.Id == runId));
        Assert.False(run.Automatic);
        Assert.NotNull(run.DecidedByUserId);
        Assert.NotNull(run.DecidedUtc);
    }

    [Fact]
    public async Task Only_the_person_of_the_conversation_decides()
    {
        var (agent, _, host) = await SetupAsync(access: ChatAccess.Everyone);
        var (browser, token) = await AdminChatAsync();
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: reboot" });
        var runId = (long)events.Single(e => (string?)e["type"] == "approval")["run"]!["id"]!;

        var (other, otherToken) = await PersonAsync(UserRole.Admin);
        var response = await PostAsync(other, "/chat/api/decide", new JsonObject { ["runId"] = runId, ["approve"] = true }, otherToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(FakeSsh.Instance.To(host));
    }

    [Fact]
    public async Task A_server_that_is_not_granted_is_refused_and_never_reached()
    {
        var (agent, _, _) = await SetupAsync(allowed: "*");
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run@web-9: uptime" });

        var tool = events.Single(e => (string?)e["type"] == "tool");
        Assert.Equal("refused", (string?)tool["run"]!["status"]);
        Assert.Contains("not granted", (string?)tool["run"]!["reason"], StringComparison.Ordinal);
        Assert.StartsWith("done: MatAi refused this call", (string?)events.Last(e => (string?)e["type"] == "text")["text"], StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSsh.Instance.Calls, c => c.Input == "uptime" && c.Target.Host == "web-9");
    }

    [Fact]
    public async Task A_new_question_drops_the_call_that_waits_and_the_conversation_goes_on()
    {
        var (agent, model, host) = await SetupAsync();
        var (browser, token) = await AdminChatAsync();
        var first = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: reboot" });
        var conversationId = (long)first[0]["conversationId"]!;
        var runId = (long)first.Single(e => (string?)e["type"] == "approval")["run"]!["id"]!;

        var second = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversationId, ["content"] = "never mind" });

        Assert.Equal("echo: never mind", (string?)second.Last(e => (string?)e["type"] == "text")["text"]);
        var run = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.AsNoTracking().SingleAsync(r => r.Id == runId));
        Assert.Equal(ToolRunStatus.Dropped, run.Status);
        Assert.Empty(FakeSsh.Instance.To(host));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/decide", new JsonObject { ["runId"] = runId, ["approve"] = true }, token)).StatusCode);

        // The model got every call answered: the last request had the tool result of the dropped call before the new question.
        var fake = await FakeProvider.InstanceAsync();
        var messages = (JsonArray)fake.Of(model).Last().Body!["messages"]!;
        var roles = messages.OfType<JsonObject>().Select(m => (string?)m["role"]).ToList();
        Assert.Equal(["assistant", "tool", "user"], roles.TakeLast(3).ToList());
    }

    [Fact]
    public async Task Two_calls_at_once_run_until_the_first_that_waits()
    {
        var (agent, _, host) = await SetupAsync(allowed: "uptime");
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "both: uptime | reboot" });

        Assert.Equal(["uptime"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        Assert.Equal("reboot", (string?)events.Single(e => (string?)e["type"] == "approval")["run"]!["input"]);
        var decided = await DecideAsync(browser, token, (long)events.Single(e => (string?)e["type"] == "approval")["run"]!["id"]!, approve: true);
        Assert.Equal(["uptime", "reboot"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        Assert.Equal("done", (string?)decided[^1]["type"]);
    }

    [Fact]
    public async Task An_api_token_goes_only_in_its_header_and_a_path_outside_its_address_is_refused()
    {
        var tag = AiFactory.Tag();
        var fake = await FakeProvider.InstanceAsync();
        var api = await CredentialAsync(new CredentialInput(tag + "-api", CredentialKind.ApiToken, BaseUrl: fake.Url(tag, "api", "/v1"), Secret: "api-token-123"));
        var model = await AgentModelAsync(tag);
        var agent = await AgentAsync(tag, model, [api.Id]);
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "http: GET /status?full=1" });

        Assert.Equal("done", (string?)events.Last(e => (string?)e["type"] == "tool")["run"]!["status"]);
        var call = Assert.Single(fake.Of(tag), r => r.Mode == "api");
        Assert.Equal("/v1/status", call.Path);
        Assert.Equal("Bearer api-token-123", call.Headers["authorization"]);
        Assert.DoesNotContain("api-token-123", string.Join('\n', events.Select(e => e.ToJsonString())), StringComparison.Ordinal);

        var refused = await SendAsync(browser, token, new JsonObject { ["conversationId"] = (long)events[0]["conversationId"]!, ["content"] = "http: GET //evil.test/x" });
        Assert.Equal("refused", (string?)refused.Single(e => (string?)e["type"] == "tool")["run"]!["status"]);
        Assert.Single(fake.Of(tag), r => r.Mode == "api");

        var posted = await SendAsync(browser, token, new JsonObject { ["conversationId"] = (long)events[0]["conversationId"]!, ["content"] = "http: POST /deploy" });
        Assert.Single(posted, e => (string?)e["type"] == "approval");
    }

    [Fact]
    public async Task An_mcp_server_offers_its_tools_a_read_runs_and_a_destructive_one_waits()
    {
        var tag = AiFactory.Tag();
        var server = await CredentialAsync(new CredentialInput(tag, CredentialKind.McpServer, BaseUrl: "https://matos.test/mcp", Secret: "mcp-token"));
        var model = await AgentModelAsync(tag);
        var agent = await AgentAsync(tag, model, [server.Id]);
        var (browser, token) = await AdminChatAsync();

        var read = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "mcp: list_apps" });

        Assert.Equal("done: list_apps answered", (string?)read.Last(e => (string?)e["type"] == "text")["text"]);
        var call = FakeMcp.Instance.Calls.Last(c => c.Server == tag);
        Assert.Equal(("list_apps", "mcp-token"), (call.Tool, call.Token));
        Assert.Contains("\"name\":\"web\"", call.Arguments, StringComparison.Ordinal);

        var remove = await SendAsync(browser, token, new JsonObject { ["conversationId"] = (long)read[0]["conversationId"]!, ["content"] = "mcp: remove_app" });
        Assert.Contains("can remove", (string?)remove.Single(e => (string?)e["type"] == "approval")["run"]!["reason"], StringComparison.Ordinal);
        Assert.DoesNotContain(FakeMcp.Instance.Calls, c => c.Server == tag && c.Tool == "remove_app");

        // The function the model saw is the server's name and the tool's.
        var fake = await FakeProvider.InstanceAsync();
        var tools = (JsonArray)fake.Of(model).First().Body!["tools"]!;
        Assert.Contains(tools, t => (string?)t!["function"]!["name"] == tag + "__list_apps");
    }

    [Fact]
    public async Task Only_an_app_that_is_bound_hears_for_whom_a_tool_is_called()
    {
        var tag = AiFactory.Tag();
        var bound = await _site.WithScopeAsync(async sp => (await sp.GetRequiredService<CredentialService>().BindToolsAsync("app-" + tag, "http://app:8080/mcp", "matos", false, null)).Binding!.Credential);
        var entered = await CredentialAsync(new CredentialInput(tag, CredentialKind.McpServer, BaseUrl: "https://elsewhere.test/mcp", Secret: "mcp-token"));
        var model = await AgentModelAsync(tag);
        var (withApp, withOther) = (await AgentAsync(tag, model, [bound.Id], access: ChatAccess.Everyone), await AgentAsync(tag + "x", model, [entered.Id], access: ChatAccess.Everyone));
        var (browser, token) = await PersonAsync(UserRole.User);

        await SendAsync(browser, token, new JsonObject { ["agentId"] = withOther.Id, ["content"] = "mcp: list_apps" });
        Assert.Null(FakeMcp.Instance.Calls.Last(c => c.Server == tag).Person);

        var first = await SendAsync(browser, token, new JsonObject { ["agentId"] = withApp.Id, ["content"] = "mcp: list_apps" });
        var asked = FakeMcp.Instance.Calls.Last(c => c.Server == "app-" + tag).Person!;
        var user = await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var owner = await db.Conversations.Where(c => c.Id == (long)first[0]["conversationId"]!).Select(c => c.UserId).SingleAsync();
            await db.Users.Where(u => u.Id == owner).ExecuteUpdateAsync(s => s.SetProperty(u => u.ExternalSubject, "sub-" + tag));
            return owner;
        });
        Assert.Equal(new McpPerson(user, null), asked);

        await SendAsync(browser, token, new JsonObject { ["agentId"] = withApp.Id, ["content"] = "mcp: list_apps" });
        Assert.Equal(new McpPerson(user, "sub-" + tag), FakeMcp.Instance.Calls.Last(c => c.Server == "app-" + tag).Person);
    }

    [Fact]
    public async Task An_agent_stops_after_its_steps()
    {
        var (agent, _, _) = await SetupAsync(allowed: "uptime", steps: 3);
        var (browser, token) = await AdminChatAsync();

        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "loop" });

        Assert.Equal(3, events.Count(e => (string?)e["type"] == "tool" && (string?)e["run"]!["status"] == "done"));
        Assert.Contains("stopped after 3 steps", (string?)events[^1]["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_person_talks_only_to_the_agents_open_to_their_role()
    {
        var (adminsOnly, _, _) = await SetupAsync();
        var (forAll, _, _) = await SetupAsync(access: ChatAccess.Everyone);
        var (browser, token) = await PersonAsync(UserRole.User);

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", new JsonObject { ["agentId"] = adminsOnly.Id, ["content"] = "hi" }, token)).StatusCode);
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = forAll.Id, ["content"] = "hi" });
        Assert.Equal("echo: hi", (string?)events.Last(e => (string?)e["type"] == "text")["text"]);
        var page = await browser.GetStringAsync("/Chat");
        // The picker of the assistant of a new chat: a plain chat or the agents the role may talk to.
        Assert.Matches(@$"<select[^>]*data-agent[^>]*>[\s\S]*?<option value=""{forAll.Id}""[ >]", page);
        Assert.DoesNotContain($"<option value=\"{adminsOnly.Id}\"", page, StringComparison.Ordinal);
        // The pages of the agents and the vault are the administrators'.
        Assert.NotEqual(HttpStatusCode.OK, (await browser.GetAsync("/Credentials")).StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, (await browser.GetAsync("/Agents/Runs")).StatusCode);
    }

    [Fact]
    public async Task The_pages_of_the_agents_answer_and_the_log_shows_every_call()
    {
        var (agent, _, _) = await SetupAsync(allowed: "uptime");
        var (browser, token) = await AdminChatAsync();
        await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: uptime" });
        var runId = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.Where(r => r.AgentId == agent.Id).Select(r => r.Id).SingleAsync());

        foreach (var page in new[] { "/Agents", "/Agents/Edit", "/Agents/Edit?id=" + agent.Id, "/Credentials", "/Credentials/Edit", "/Agents/Runs", "/Agents/Runs?agent=" + agent.Id, "/Agents/Run?id=" + runId, "/Chat?agent=" + agent.Id })
        {
            var response = await browser.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.OK, page + ": " + (int)response.StatusCode);
        }

        var log = await browser.GetStringAsync("/Agents/Runs?agent=" + agent.Id);
        Assert.Contains("uptime", log, StringComparison.Ordinal);
        Assert.Contains(agent.Name, log, StringComparison.Ordinal);
        Assert.Contains("ran: uptime", await browser.GetStringAsync("/Agents/Run?id=" + runId), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agents_conversation_is_not_regenerated()
    {
        var (agent, _, _) = await SetupAsync();
        var (browser, token) = await AdminChatAsync();
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "hello" });

        var again = await PostAsync(browser, "/chat/api/regenerate", new JsonObject { ["conversationId"] = (long)events[0]["conversationId"]! }, token);

        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
    }

    [Fact]
    public async Task A_renamed_model_follows_into_its_agents_and_their_conversations_and_the_next_turn_still_runs()
    {
        var (agent, model, host) = await SetupAsync(allowed: "uptime");
        var (browser, token) = await AdminChatAsync();
        var first = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "run: uptime" });
        var conversationId = (long)first[0]["conversationId"]!;

        var renamed = model + "-new";
        await _site.WithScopeAsync(async sp =>
        {
            var models = sp.GetRequiredService<MatAi.Core.Gateway.VirtualModelService>();
            var current = await models.FindByNameAsync(model);
            var input = new MatAi.Core.Gateway.VirtualModelInput(renamed, null, ModelKind.Chat, false, true, null, null, null, null, null, null, null, null, false, ChatAccess.Everyone,
                current!.Routes.Select(r => new MatAi.Core.Gateway.RouteInput(r.ProfileId, r.Model)).ToList());
            var (saved, errors) = await models.SaveAsync(current.Id, input);
            Assert.True(saved is not null, string.Join(", ", errors.Values));
        });

        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            Assert.Equal(renamed, (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == agent.Id)).VirtualModel);
            Assert.Equal(renamed, (await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == conversationId)).VirtualModel);
        });

        var again = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversationId, ["content"] = "run: uptime" });
        Assert.DoesNotContain(again, e => (string?)e["type"] == "error");
        Assert.Equal("done: exit code 0", (string?)again.Last(e => (string?)e["type"] == "text")["text"]);
        Assert.Equal(2, FakeSsh.Instance.To(host).Count);
    }

    [Fact]
    public async Task A_model_an_agent_uses_cannot_be_deleted_until_the_agent_uses_another()
    {
        var (agent, model, _) = await SetupAsync();
        await _site.WithScopeAsync(async sp =>
        {
            var models = sp.GetRequiredService<MatAi.Core.Gateway.VirtualModelService>();
            var id = (await models.FindByNameAsync(model))!.Id;
            var refused = await models.DeleteAsync(id);
            Assert.Contains("the agent " + agent.Name, refused, StringComparison.Ordinal);
            Assert.NotNull(await models.FindAsync(id));
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A model in the agent mode, an SSH key for a host of its own (so the fake's calls of one test are apart) and an agent granted it.</summary>
    private async Task<(Agent Agent, string Model, string Host)> SetupAsync(string? allowed = null, ChatAccess access = ChatAccess.Admins, int steps = 8)
    {
        var tag = AiFactory.Tag();
        var host = tag + ".test";
        var key = await CredentialAsync(new CredentialInput(tag, CredentialKind.SshKey, host, null, "deploy", Generate: true));
        var model = await AgentModelAsync(tag);
        var agent = await AgentAsync(tag, model, [key.Id], allowed, access, steps);
        return (agent, model, host);
    }

    private async Task<string> AgentModelAsync(string tag)
    {
        var profile = await _site.ProfileAsync(tag, "agent");
        await _site.ModelAsync(tag, [(profile, "gpt-agent")]);
        return tag;
    }

    private Task<Credential> CredentialAsync(CredentialInput input)
        => _site.WithScopeAsync(async sp =>
        {
            var (credential, errors) = await sp.GetRequiredService<CredentialService>().SaveAsync(null, input);
            Assert.True(credential is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return credential!;
        });

    private Task<Agent> AgentAsync(string name, string model, IReadOnlyList<long> credentials, string? allowed = null, ChatAccess access = ChatAccess.Admins, int steps = 8)
        => _site.WithScopeAsync(async sp =>
        {
            var (agent, errors) = await sp.GetRequiredService<AgentService>().SaveAsync(null, new AgentInput(name, "Tests things", model, "Be brief.", true, access, allowed, false, steps, 30, 16_000, credentials));
            Assert.True(agent is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return agent!;
        });

    private async Task<(HttpClient Browser, string Token)> AdminChatAsync()
    {
        var browser = await _site.AdminAsync();
        return (browser, await AiFactory.TokenAsync(browser, "/Chat"));
    }

    private async Task<(HttpClient Browser, string Token)> PersonAsync(UserRole role)
    {
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, name, null, "Agent-Password-2026", role, mustChangePassword: false));
        var browser = _site.Browser();
        await AiFactory.SignInAsync(browser, name, "Agent-Password-2026");
        return (browser, await AiFactory.TokenAsync(browser, "/Chat"));
    }

    private static async Task<List<JsonObject>> SendAsync(HttpClient browser, string token, JsonObject body)
    {
        var response = await PostAsync(browser, "/chat/api/send", body, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return AiFactory.Objects(text);
    }

    private static async Task<List<JsonObject>> DecideAsync(HttpClient browser, string token, long runId, bool approve)
    {
        var response = await PostAsync(browser, "/chat/api/decide", new JsonObject { ["runId"] = runId, ["approve"] = approve }, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return AiFactory.Objects(text);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, JsonObject body, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Add("RequestVerificationToken", token);
        return await browser.SendAsync(request);
    }
}
