using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The automations with the whole site in memory and its worker: a run by hand, on its schedule and on its webhook; a call that waits stops the run until an
/// administrator decides on its page; the token budget and the steps stop a run; one run at a time; a stop drops the waiting call; a restart ends a run that ran.
/// The model is <see cref="FakeProvider"/>'s <c>agent</c> mode, SSH is <see cref="FakeSsh"/>.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class AutomationTests
{
    private readonly AiFactory _site;

    public AutomationTests(AiFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task A_run_by_hand_ends_with_the_agents_report_and_stays_out_of_the_chat()
    {
        var (automation, host) = await SetupAsync("run: uptime", allowed: "uptime");

        var run = await StartAsync(automation.Id);
        var done = await UntilAsync(run.Id, r => !r.IsOpen);

        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.Equal("done: exit code 0", done.Result);
        Assert.True(done.Tokens > 0);
        Assert.Equal(["uptime"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        var admin = await _site.AdminAsync();
        Assert.DoesNotContain("/Chat?c=" + done.ConversationId + "\"", await admin.GetStringAsync("/Chat"), StringComparison.Ordinal);
        var page = await admin.GetStringAsync("/Automations/Run?id=" + run.Id);
        Assert.Contains("done: exit code 0", page, StringComparison.Ordinal);
        Assert.Contains("ran: uptime", page, StringComparison.Ordinal);

        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var tool = await db.ToolRuns.AsNoTracking().SingleAsync(t => t.ConversationId == done.ConversationId);
            Assert.Equal("automation:" + automation.Name, tool.Username);
            Assert.True(tool.Automatic);
            Assert.Contains(await db.Usage.AsNoTracking().Where(u => u.AgentId == automation.AgentId).ToListAsync(), u => u.Source == UsageSource.Agent);
        });
    }

    [Fact]
    public async Task A_call_that_needs_approval_stops_the_run_until_an_administrator_approves_it_on_its_page()
    {
        var (automation, host) = await SetupAsync("run: systemctl restart nginx");

        var run = await StartAsync(automation.Id);
        var waiting = await UntilAsync(run.Id, r => r.Status == AutomationRunStatus.Waiting);

        Assert.Empty(FakeSsh.Instance.To(host));
        var admin = await _site.AdminAsync();
        var page = await admin.GetStringAsync("/Automations/Run?id=" + run.Id);
        Assert.Contains("Approve and run", page, StringComparison.Ordinal);
        Assert.Contains("systemctl restart nginx", page, StringComparison.Ordinal);
        Assert.Contains("for approval</span>", await admin.GetStringAsync("/Automations"), StringComparison.Ordinal);
        var toolRunId = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.Where(t => t.ConversationId == waiting.ConversationId).Select(t => t.Id).SingleAsync());

        var decided = await AiFactory.PostFormAsync(admin, $"/Automations/Run?id={run.Id}", new() { ["toolRunId"] = toolRunId.ToString(), ["approve"] = "true" }, $"/Automations/Run?id={run.Id}&handler=Decide");

        Assert.Equal(HttpStatusCode.Redirect, decided.StatusCode);
        var done = await UntilAsync(run.Id, r => !r.IsOpen);
        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.Equal(["systemctl restart nginx"], FakeSsh.Instance.To(host).Select(c => c.Input).ToList());
        var tool = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.AsNoTracking().SingleAsync(t => t.Id == toolRunId));
        Assert.False(tool.Automatic);
        Assert.Equal(ToolRunStatus.Done, tool.Status);
        Assert.NotNull(tool.DecidedByUserId);
    }

    [Fact]
    public async Task An_automation_asks_an_app_for_its_owner_but_not_when_a_message_from_outside_started_it()
    {
        var (automation, _) = await SetupAsync("mcp: list_apps");
        var app = "app-" + AiFactory.Tag();
        await _site.WithScopeAsync(async sp =>
        {
            var (binding, _) = await sp.GetRequiredService<CredentialService>().BindToolsAsync(app, "http://app:8080/mcp", "matos", false, null);
            var db = sp.GetRequiredService<MatAiDbContext>();
            db.AgentCredentials.Add(new AgentCredential { AgentId = automation.AgentId, CredentialId = binding!.Credential.Id });
            await db.SaveChangesAsync();
        });

        await UntilAsync((await StartAsync(automation.Id)).Id, r => !r.IsOpen);
        Assert.Equal(automation.OwnerUserId, FakeMcp.Instance.Calls.Last(c => c.Server == app).Person?.Id);

        var (fromMail, error) = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().StartAsync(automation.Id, AutomationStart.Mail));
        Assert.True(fromMail is not null, error);
        await UntilAsync(fromMail!.Id, r => !r.IsOpen);
        var calls = FakeMcp.Instance.Calls.Where(c => c.Server == app).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Null(calls[1].Person);
    }

    [Fact]
    public async Task A_denied_call_never_runs_and_the_run_ends_with_what_the_agent_says_then()
    {
        var (automation, host) = await SetupAsync("run: reboot");
        var run = await StartAsync(automation.Id);
        var waiting = await UntilAsync(run.Id, r => r.Status == AutomationRunStatus.Waiting);
        var toolRunId = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.Where(t => t.ConversationId == waiting.ConversationId).Select(t => t.Id).SingleAsync());

        var error = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().DecideAsync(run.Id, toolRunId, approve: false, byUserId: 1));

        Assert.Null(error);
        var done = await UntilAsync(run.Id, r => !r.IsOpen);
        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.StartsWith("done: A person denied this call", done.Result, StringComparison.Ordinal);
        Assert.Empty(FakeSsh.Instance.To(host));
        // A second decision about the same call is refused.
        Assert.NotNull(await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().DecideAsync(run.Id, toolRunId, approve: true, byUserId: 1)));
    }

    [Fact]
    public async Task A_run_stops_when_its_token_budget_is_used_and_when_the_steps_are_used()
    {
        var (overBudget, _) = await SetupAsync("loop", allowed: "uptime", steps: 20);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Automations.Where(a => a.Id == overBudget.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.TokenBudget, 60)));
        var (outOfSteps, _) = await SetupAsync("loop", allowed: "uptime", steps: 2);

        var budget = await UntilAsync((await StartAsync(overBudget.Id)).Id, r => !r.IsOpen);
        var steps = await UntilAsync((await StartAsync(outOfSteps.Id)).Id, r => !r.IsOpen);

        Assert.Equal(AutomationRunStatus.OverBudget, budget.Status);
        Assert.Contains("budget of 60 tokens", budget.Error, StringComparison.Ordinal);
        Assert.Equal(75, budget.Tokens);
        Assert.Equal(AutomationRunStatus.OutOfSteps, steps.Status);
    }

    [Fact]
    public async Task The_webhook_starts_a_run_with_its_input_only_with_the_token_and_one_at_a_time()
    {
        var (automation, _) = await SetupAsync("run: reboot", webhook: true);
        var token = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().NewWebhookTokenAsync(automation.Id));
        var client = _site.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await HookAsync(client, automation.Id, null, "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await HookAsync(client, automation.Id, "mah-wrong", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HookAsync(client, 999_999, token, "{}")).StatusCode);

        var accepted = await HookAsync(client, automation.Id, token, "{\"input\":\"disk on web-1 is 95% full\"}");

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var runId = (long)JsonNode.Parse(await accepted.Content.ReadAsStringAsync())!["run"]!;
        var waiting = await UntilAsync(runId, r => r.Status == AutomationRunStatus.Waiting);
        Assert.Equal(AutomationStart.Webhook, waiting.Start);
        Assert.Equal("disk on web-1 is 95% full", waiting.Input);
        var task = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ChatMessages.Where(m => m.ConversationId == waiting.ConversationId && m.Role == "user").Select(m => m.Content).SingleAsync());
        Assert.EndsWith("Input (from the webhook):\ndisk on web-1 is 95% full", task, StringComparison.Ordinal);
        // While it waits, the next call is refused.
        Assert.Equal(HttpStatusCode.Conflict, (await HookAsync(client, automation.Id, token, "again")).StatusCode);

        var stopped = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().StopAsync(runId, 1));
        Assert.True(stopped);
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            Assert.Equal(AutomationRunStatus.Stopped, (await db.AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).Status);
            Assert.Equal(ToolRunStatus.Dropped, (await db.ToolRuns.AsNoTracking().SingleAsync(t => t.ConversationId == waiting.ConversationId)).Status);
        });
        Assert.Equal(HttpStatusCode.Accepted, (await HookAsync(client, automation.Id, token, "once more")).StatusCode);
    }

    [Fact]
    public async Task The_schedule_starts_a_run_once_and_plans_the_next()
    {
        var (automation, host) = await SetupAsync("run: uptime", allowed: "uptime", trigger: AutomationTrigger.Interval);
        var due = DateTime.UtcNow.AddMinutes(1);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Automations.Where(a => a.Id == automation.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.NextRunUtc, due)));

        await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().TickAsync(due.AddMinutes(-2)));
        Assert.Empty(await RunsOfAsync(automation.Id));

        await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().TickAsync(due.AddSeconds(1)));
        var run = Assert.Single(await RunsOfAsync(automation.Id));
        Assert.Equal(AutomationStart.Schedule, run.Start);
        await UntilAsync(run.Id, r => !r.IsOpen);
        Assert.Single(FakeSsh.Instance.To(host));
        var next = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Automations.Where(a => a.Id == automation.Id).Select(a => a.NextRunUtc).SingleAsync());
        Assert.Equal(due.AddSeconds(1).AddMinutes(60), next!.Value, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_restart_ends_a_run_that_was_running()
    {
        var (automation, _) = await SetupAsync("run: uptime");
        var runId = await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var run = new AutomationRun { AutomationId = automation.Id, AutomationName = automation.Name, Status = AutomationRunStatus.Running, StartedUtc = DateTime.UtcNow };
            db.AutomationRuns.Add(run);
            await db.SaveChangesAsync();
            return run.Id;
        });

        await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().RecoverAsync());

        var recovered = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().AutomationRuns.AsNoTracking().SingleAsync(r => r.Id == runId));
        Assert.Equal(AutomationRunStatus.Stopped, recovered.Status);
        Assert.Contains("MatAi stopped", recovered.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pages_of_the_automations_answer_and_offer_the_weekly_security_audit()
    {
        var (automation, _) = await SetupAsync("run: uptime", allowed: "uptime");
        var run = await StartAsync(automation.Id);
        await UntilAsync(run.Id, r => !r.IsOpen);
        var admin = await _site.AdminAsync();

        foreach (var page in new[] { "/Automations", "/Automations/Edit", "/Automations/Edit?id=" + automation.Id, "/Automations/Runs", "/Automations/Runs?automation=" + automation.Id, "/Automations/Run?id=" + run.Id })
        {
            var response = await admin.GetAsync(page);
            Assert.True(response.StatusCode == HttpStatusCode.OK, page + ": " + (int)response.StatusCode);
        }

        var audit = await admin.GetStringAsync("/Automations/Edit?template=audit");
        Assert.Contains(AutomationTemplates.AuditName, audit, StringComparison.Ordinal);
        Assert.Contains("Run a security audit", audit, StringComparison.Ordinal);

        // The agent's form adds the audit's read-only commands to the list (nothing is saved until the person saves).
        var added = await AiFactory.PostFormAsync(admin, $"/Agents/Edit?id={automation.AgentId}", new() { ["Input.Name"] = "x", ["Input.VirtualModel"] = "x", ["Input.AllowedCommands"] = "uptime" }, $"/Agents/Edit?id={automation.AgentId}&handler=AuditCommands");
        var form = await added.Content.ReadAsStringAsync();
        Assert.Contains("ss -tlnp", form, StringComparison.Ordinal);
        // The form of the page it answers with posts to the page again, not to the handler (Save must save).
        Assert.Contains($"action=\"/Agents/Edit?id={automation.AgentId}\"", form, StringComparison.Ordinal);
        Assert.Contains("uptime", form, StringComparison.Ordinal);

        // People who are not administrators do not see automations.
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAi.Core.Users.UserService>().CreateAsync(name, name, null, "Auto-Password-2026", UserRole.User, mustChangePassword: false));
        var user = _site.Browser();
        await AiFactory.SignInAsync(user, name, "Auto-Password-2026");
        Assert.NotEqual(HttpStatusCode.OK, (await user.GetAsync("/Automations")).StatusCode);
    }

    [Fact]
    public async Task The_report_is_mailed_after_a_run_the_run_says_where_it_went_and_its_page_mails_it_again()
    {
        var to = AiFactory.Tag() + "@example.test";
        var (automation, _) = await SetupAsync("run: uptime", allowed: "uptime", mail: AutomationMail.EveryRun, mailTo: to);

        var done = await UntilAsync((await StartAsync(automation.Id)).Id, r => r.MailedUtc is not null || r.MailError is not null);

        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.Null(done.MailError);
        Assert.Equal(to, done.MailedTo);
        var mail = Assert.Single(FakeMail.Instance.To(to));
        Assert.EndsWith($"] {automation.Name}: the report of run {done.Id}", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("Report\n------\n\ndone: exit code 0", mail.Text, StringComparison.Ordinal);
        Assert.Contains("1 tool call", mail.Text, StringComparison.Ordinal);

        var admin = await _site.AdminAsync();
        var page = await admin.GetStringAsync("/Automations/Run?id=" + done.Id);
        Assert.Contains(to, page, StringComparison.Ordinal);
        Assert.Contains("Mail it again", page, StringComparison.Ordinal);
        var again = await AiFactory.PostFormAsync(admin, $"/Automations/Run?id={done.Id}", new(), $"/Automations/Run?id={done.Id}&handler=Mail");
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal(2, FakeMail.Instance.To(to).Count);
    }

    [Fact]
    public async Task Only_problems_mails_a_run_that_waits_with_the_call_but_not_the_run_that_then_ends_well()
    {
        var to = AiFactory.Tag() + "@example.test";
        var (automation, _) = await SetupAsync("run: systemctl restart nginx", mail: AutomationMail.Problems, mailTo: to);
        var run = await StartAsync(automation.Id);

        var waiting = await UntilAsync(run.Id, r => r.Status == AutomationRunStatus.Waiting && r.MailedUtc is not null);

        var mail = Assert.Single(FakeMail.Instance.To(to));
        Assert.EndsWith($"run {run.Id} waits for your approval", mail.Subject, StringComparison.Ordinal);
        Assert.Contains("wants to use ssh_exec on " + automation.Name, mail.Text, StringComparison.Ordinal);
        Assert.Contains("\n    systemctl restart nginx\n", mail.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Report\n", mail.Text, StringComparison.Ordinal);

        var toolRunId = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ToolRuns.Where(t => t.ConversationId == waiting.ConversationId).Select(t => t.Id).SingleAsync());
        Assert.Null(await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().DecideAsync(run.Id, toolRunId, approve: true, byUserId: 1)));
        var done = await UntilAsync(run.Id, r => !r.IsOpen);

        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.Single(FakeMail.Instance.To(to));
    }

    [Fact]
    public async Task A_refused_mail_never_fails_the_run_and_the_run_says_why()
    {
        var to = "refuse-" + AiFactory.Tag() + "@example.test";
        var (automation, _) = await SetupAsync("run: uptime", allowed: "uptime", mail: AutomationMail.EveryRun, mailTo: to);

        var done = await UntilAsync((await StartAsync(automation.Id)).Id, r => r.MailError is not null || r.MailedUtc is not null);

        Assert.Equal(AutomationRunStatus.Done, done.Status);
        Assert.Null(done.MailedUtc);
        Assert.Equal("Not mailed: 5.7.1 Relaying denied", done.MailError);
        Assert.Contains("Relaying denied", await (await _site.AdminAsync()).GetStringAsync("/Automations/Run?id=" + done.Id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mail_needs_good_addresses_and_a_new_automation_mails_its_maker()
    {
        var tag = AiFactory.Tag();
        var agentId = (await SetupAsync("run: uptime")).Automation.AgentId;
        async Task<List<(string Field, string Message)>> Check(AutomationMail when, string? to) => await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>()
            .ValidateAsync(null, new AutomationInput(tag, agentId, "x", true, AutomationTrigger.Manual, null, null, null, "UTC", false, 50_000, to, when)));

        Assert.Contains(await Check(AutomationMail.EveryRun, null), e => e.Field == "MailTo");
        Assert.Contains(await Check(AutomationMail.Problems, "ops@example.test, not-an-address"), e => e.Field == "MailTo" && e.Message.Contains("not-an-address", StringComparison.Ordinal));
        Assert.Contains(await Check(AutomationMail.EveryRun, "Ops <ops@example.test>"), e => e.Field == "MailTo");
        Assert.Contains(await Check(AutomationMail.EveryRun, string.Join(",", Enumerable.Range(0, 11).Select(i => $"a{i}@example.test"))), e => e.Field == "MailTo");
        Assert.DoesNotContain(await Check(AutomationMail.EveryRun, "ops@example.test; dev@example.test"), e => e.Field == "MailTo");
        Assert.DoesNotContain(await Check(AutomationMail.Off, null), e => e.Field == "MailTo");

        var form = await (await _site.AdminAsync()).GetStringAsync("/Automations/Edit");
        Assert.Contains("value=\"" + DevAccount.Username + "\"", form, StringComparison.Ordinal);
        Assert.Contains("Through MatSMTP (fake:2025)", form, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private async Task<(Automation Automation, string Host)> SetupAsync(string task, string? allowed = null, int steps = 8, bool webhook = false, AutomationTrigger trigger = AutomationTrigger.Manual,
        AutomationMail mail = AutomationMail.Off, string? mailTo = null)
    {
        var tag = AiFactory.Tag();
        var host = tag + ".test";
        var profile = await _site.ProfileAsync(tag, "agent");
        await _site.ModelAsync(tag, [(profile, "gpt-agent")]);
        return await _site.WithScopeAsync(async sp =>
        {
            var (key, keyErrors) = await sp.GetRequiredService<CredentialService>().SaveAsync(null, new CredentialInput(tag, CredentialKind.SshKey, host, null, "deploy", Generate: true));
            Assert.Empty(keyErrors);
            var (agent, agentErrors) = await sp.GetRequiredService<AgentService>().SaveAsync(null, new AgentInput(tag, null, tag, null, true, ChatAccess.Admins, allowed, false, steps, 30, 16_000, [key!.Id]));
            Assert.Empty(agentErrors);
            var adminId = await sp.GetRequiredService<MatAiDbContext>().Users.Where(u => u.Username == DevAccount.Username).Select(u => u.Id).SingleAsync();
            var (automation, errors) = await sp.GetRequiredService<AutomationService>().SaveAsync(null,
                new AutomationInput(tag, agent!.Id, task, true, trigger, trigger == AutomationTrigger.Interval ? 60 : null, null, null, "UTC", webhook, 50_000, mailTo, mail), adminId);
            Assert.True(automation is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return (automation!, host);
        });
    }

    private async Task<AutomationRun> StartAsync(long automationId)
    {
        var (run, error) = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().StartAsync(automationId, AutomationStart.Manual));
        Assert.True(run is not null, error);
        return run!;
    }

    private Task<List<AutomationRun>> RunsOfAsync(long automationId)
        => _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().RunsAsync(automationId));

    /// <summary>The run once it is as wanted (the worker of the site carries it out); fails after 15 s.</summary>
    private async Task<AutomationRun> UntilAsync(long runId, Func<AutomationRun, bool> wanted)
    {
        for (var i = 0; i < 300; i++)
        {
            var run = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().RunAsync(runId));
            if (run is not null && wanted(run))
            {
                return run;
            }

            await Task.Delay(50);
        }

        var last = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().RunAsync(runId));
        Assert.Fail($"Run {runId} did not get there: {last?.Status} {last?.Error}");
        return last!;
    }

    private static async Task<HttpResponseMessage> HookAsync(HttpClient client, long id, string? token, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/automations/{id}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request);
    }
}
