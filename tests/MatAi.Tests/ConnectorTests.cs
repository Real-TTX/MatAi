using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Connectors;
using MatAi.Core.Connectors.Events;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatAi.Tests;

/// <summary>
/// The connectors with the whole site in memory: made on their page (the secrets encrypted, never shown, a preset's servers, the Test button), used by an agent
/// in the chat (reads run, sending and clicking wait), and as the start of automations (a mail, a WhatsApp message through its signed webhook) whose answer goes
/// back to the sender. Mailboxes, Meta, the web and the browser are <see cref="FakeMailbox"/>, <see cref="FakeWhatsApp"/>, <see cref="FakeWeb"/>, <see cref="FakeBrowser"/>.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class ConnectorTests
{
    private readonly AiFactory _site;

    public ConnectorTests(AiFactory site)
    {
        _site = site;
    }

    [Fact]
    public async Task A_mailbox_is_made_on_its_page_its_password_is_encrypted_never_shown_and_the_test_signs_in()
    {
        var tag = AiFactory.Tag();
        var browser = await _site.AdminAsync();
        var form = await browser.GetStringAsync("/Credentials/Edit");
        Assert.Contains("value=\"Mailbox\"", form, StringComparison.Ordinal);
        Assert.Contains("value=\"WhatsApp\"", form, StringComparison.Ordinal);
        Assert.Contains("name=\"Input.Settings[endpoint]\"", form, StringComparison.Ordinal);

        var missing = await AiFactory.PostFormAsync(browser, "/Credentials/Edit", new Dictionary<string, string>
        {
            ["Input.Kind"] = "Mailbox", ["Input.Name"] = tag, ["Input.Settings[provider]"] = "gmail", ["Input.Settings[address]"] = "not-an-address",
        });
        var missingPage = await missing.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
        Assert.Contains("Enter one mail address.", missingPage, StringComparison.Ordinal);
        Assert.Contains("Enter the password.", missingPage, StringComparison.Ordinal);

        var saved = await AiFactory.PostFormAsync(browser, "/Credentials/Edit", new Dictionary<string, string>
        {
            ["Input.Kind"] = "Mailbox", ["Input.Name"] = tag, ["Input.Settings[provider]"] = "gmail", ["Input.Settings[address]"] = tag + "@gmail.com",
            ["Input.Settings[password]"] = "app-pass-" + tag, ["Input.Settings[imapHost]"] = "ignored.example.com",
        });
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var page = await browser.GetStringAsync(saved.Headers.Location!.OriginalString);
        Assert.DoesNotContain("app-pass-" + tag, page, StringComparison.Ordinal);
        Assert.Contains("Stored. Empty keeps it.", page, StringComparison.Ordinal);
        Assert.Contains("handler=Test", page, StringComparison.Ordinal);

        var credential = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Credentials.AsNoTracking().SingleAsync(c => c.Name == tag));
        Assert.Equal(CredentialKind.Mailbox, credential.Kind);
        Assert.DoesNotContain("app-pass", credential.Settings!, StringComparison.Ordinal);
        Assert.DoesNotContain("ignored", credential.Settings!, StringComparison.Ordinal);
        Assert.NotNull(credential.SecretProtected);
        Assert.DoesNotContain("app-pass", credential.SecretProtected!, StringComparison.Ordinal);

        // A change without the password keeps it; the test signs in at the preset's servers.
        var changed = await AiFactory.PostFormAsync(browser, "/Credentials/Edit?id=" + credential.Id, new Dictionary<string, string>
        {
            ["Input.Kind"] = "Mailbox", ["Input.Name"] = tag, ["Input.Note"] = "The shop's inbox", ["Input.Settings[provider]"] = "gmail", ["Input.Settings[address]"] = tag + "@gmail.com",
        });
        Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        var test = await AiFactory.PostFormAsync(browser, "/Credentials/Edit?id=" + credential.Id, [], "/Credentials/Edit?handler=Test&id=" + credential.Id);
        Assert.Equal(HttpStatusCode.Redirect, test.StatusCode);
        Assert.Contains("IMAP: signed in to imap.gmail.com", await browser.GetStringAsync(test.Headers.Location!.OriginalString), StringComparison.Ordinal);
        Assert.Contains(tag + "@gmail.com", await browser.GetStringAsync("/Credentials"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_reads_mail_and_the_web_at_once_and_sending_or_clicking_waits_for_the_person()
    {
        var tag = AiFactory.Tag();
        var address = tag + "@example.com";
        FakeMailbox.Instance.Deliver(address, "kim@example.com", "Invoice 42", "Please pay.");
        var mailbox = await ConnectorAsync(tag + "-mail", CredentialKind.Mailbox, new() { ["provider"] = "gmail", ["address"] = address, ["password"] = "pw" });
        var web = await ConnectorAsync(tag + "-web", CredentialKind.Web, new() { ["searxng"] = "http://searxng:8080" });
        var chrome = await ConnectorAsync(tag + "-chrome", CredentialKind.Browser, new() { ["endpoint"] = "http://chrome:9222" });
        var number = await ConnectorAsync(tag + "-wa", CredentialKind.WhatsApp, new() { ["phoneNumberId"] = "1234567", ["accessToken"] = "tok" });
        var agent = await AgentAsync(tag, [mailbox.Id, web.Id, chrome.Id, number.Id], allowed: "whatsapp_send 4917*");
        var (browser, token) = await AdminChatAsync();

        var list = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "tool: mail_list {}" });
        Assert.Contains(list, e => (string?)e["type"] == "text" && ((string?)e["text"])!.StartsWith("done: id 1", StringComparison.Ordinal));
        var conversation = (long)list[0]["conversationId"]!;

        var send = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: mail_send {\"to\":[\"kim@example.com\"],\"subject\":\"Paid\",\"body\":\"Done.\"}" });
        var waiting = send.Single(e => (string?)e["type"] == "approval");
        Assert.Equal("to kim@example.com: Paid", (string?)waiting["run"]!["input"]);
        Assert.Empty(FakeMailbox.Instance.SentFrom(address));
        await DecideAsync(browser, token, (long)waiting["run"]!["id"]!, true);
        Assert.Equal(["kim@example.com"], FakeMailbox.Instance.SentFrom(address).Single().To);

        var page = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = $"tool: web_fetch {{\"url\":\"https://{tag}.example.org/\"}}" });
        Assert.Contains(page, e => (string?)e["type"] == "text" && ((string?)e["text"]) == "done: Title: Page " + tag + ".example.org");
        var local = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: web_fetch {\"url\":\"http://192.168.1.1/admin\"}" });
        Assert.Contains(local, e => (string?)e["type"] == "tool" && (string?)e["run"]!["status"] == "refused");
        var search = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: web_search {\"query\":\"matai\"}" });
        Assert.Contains(search, e => (string?)e["type"] == "text" && ((string?)e["text"]) == "done: 1. A hit for matai");

        var open = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: browser_open {\"url\":\"https://shop.example.com/\"}" });
        Assert.Contains(open, e => (string?)e["type"] == "text" && ((string?)e["text"]) == "done: Title: Fake page");
        var click = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: browser_click {\"ref\":1}" });
        Assert.Contains(click, e => (string?)e["type"] == "approval");

        // whatsapp_send 4917* is on the agent's list: it runs; another number waits.
        var sent = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: whatsapp_send {\"to\":\"+49 170 1234567\",\"text\":\"On my way\"}" });
        Assert.Contains(sent, e => (string?)e["type"] == "tool" && (string?)e["run"]!["status"] == "done");
        Assert.Contains(FakeWhatsApp.Instance.Sent, s => s.To == "491701234567" && s.Text == "On my way" && s.Account.PhoneNumberId == "1234567");
        var other = await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: whatsapp_send {\"to\":\"4915112345678\",\"text\":\"Hi\"}" });
        Assert.Contains(other, e => (string?)e["type"] == "approval");

        var log = await (await _site.AdminAsync()).GetStringAsync("/Agents/Runs?agent=" + agent.Id);
        Assert.Contains("mail_send", log, StringComparison.Ordinal);
        Assert.Contains("web_fetch", log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_whatsapp_message_signed_by_meta_starts_the_automation_and_its_answer_goes_back_in_one_conversation_per_sender()
    {
        var tag = AiFactory.Tag();
        var number = await ConnectorAsync(tag, CredentialKind.WhatsApp, new() { ["phoneNumberId"] = "7654321", ["accessToken"] = "tok", ["appSecret"] = "secret-" + tag });
        var verify = ConnectorSettings.Of(number)["verifyToken"]!;
        Assert.Equal(32, verify.Length);
        var admin = await _site.AdminAsync();
        var page = await admin.GetStringAsync("/Credentials/Edit?id=" + number.Id);
        Assert.Contains($"/hooks/whatsapp/{number.Id}", page, StringComparison.Ordinal);
        Assert.Contains(verify, page, StringComparison.Ordinal);

        // Meta's check of the webhook.
        var anonymous = _site.Browser();
        var check = await anonymous.GetAsync($"/hooks/whatsapp/{number.Id}?hub.mode=subscribe&hub.verify_token={verify}&hub.challenge=1158201444");
        Assert.Equal("1158201444", await check.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"/hooks/whatsapp/{number.Id}?hub.mode=subscribe&hub.verify_token=wrong&hub.challenge=1")).StatusCode);

        var automation = await AutomationAsync(tag, [number.Id], AutomationTrigger.WhatsApp, number.Id, from: "4917012345678", reply: true, thread: true);

        // Unsigned, or signed with another secret: refused.
        var payload = Delivery("7654321", "4917012345678", "wamid." + tag + "1", "Hello there");
        Assert.Equal(HttpStatusCode.Forbidden, (await HookAsync(anonymous, number.Id, payload, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await HookAsync(anonymous, number.Id, payload, "another")).StatusCode);
        Assert.Empty(await EventsAsync(automation.Id));

        Assert.Equal(HttpStatusCode.OK, (await HookAsync(anonymous, number.Id, payload, "secret-" + tag)).StatusCode);
        // Meta delivers again: the same message starts nothing twice. A stranger starts nothing.
        Assert.Equal(HttpStatusCode.OK, (await HookAsync(anonymous, number.Id, payload, "secret-" + tag)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await HookAsync(anonymous, number.Id, Delivery("7654321", "4915199999999", "wamid." + tag + "x", "Spam"), "secret-" + tag)).StatusCode);

        var first = await UntilRunAsync(automation.Id, 1);
        Assert.Equal(AutomationStart.WhatsApp, first.Start);
        Assert.Equal("4917012345678", first.ReplyTo);
        Assert.NotNull(first.RepliedUtc);
        Assert.Contains(FakeWhatsApp.Instance.Sent, s => s.To == "4917012345678" && s.Text.StartsWith("echo: ", StringComparison.Ordinal) && s.Account.PhoneNumberId == "7654321");
        Assert.Contains("wamid." + tag + "1", FakeWhatsApp.Instance.Read);
        Assert.Single(await EventsAsync(automation.Id));

        Assert.Equal(HttpStatusCode.OK, (await HookAsync(anonymous, number.Id, Delivery("7654321", "4917012345678", "wamid." + tag + "2", "And again"), "secret-" + tag)).StatusCode);
        var second = await UntilRunAsync(automation.Id, 2);
        Assert.Equal(first.ConversationId, second.ConversationId);
        var transcript = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().TranscriptAsync(second));
        Assert.Contains(transcript!.Messages, m => m.Role == "user" && m.Content.Contains("Hello there", StringComparison.Ordinal));
        Assert.Contains(transcript.Messages, m => m.Role == "user" && m.Content.Contains("And again", StringComparison.Ordinal));
        Assert.Contains("WhatsApp message that started it", await admin.GetStringAsync("/Automations/Run?id=" + second.Id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_mail_starts_the_automation_once_an_auto_reply_never_and_the_answer_is_a_reply_except_to_a_list()
    {
        var tag = AiFactory.Tag();
        var address = tag + "@example.com";
        FakeMailbox.Instance.Deliver(address, "old@example.com", "Old", "From before");
        var mailbox = await ConnectorAsync(tag, CredentialKind.Mailbox, new() { ["provider"] = "gmail", ["address"] = address, ["password"] = "pw" });
        var automation = await AutomationAsync(tag, [mailbox.Id], AutomationTrigger.Mail, mailbox.Id, reply: true);

        // The first look notes where the mailbox stands: the old mail starts nothing.
        var now = DateTime.UtcNow;
        Assert.Equal(0, await _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().PollMailAsync(now)));
        var watched = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().FindAsync(automation.Id));
        Assert.Equal("1:1", watched!.SourceCursor);

        var invoice = FakeMailbox.Instance.Deliver(address, "kim@example.com", "Invoice 43", "Please pay by Friday.");
        FakeMailbox.Instance.Deliver(address, "news@example.com", "Our newsletter", "Read all about it.", bulk: true);
        FakeMailbox.Instance.Deliver(address, "kim@example.com", "Out of office", "Back Monday.", auto: true);
        FakeMailbox.Instance.Deliver(address, address, "Note to self", "Mine.");
        Assert.Equal(2, await _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().PollMailAsync(now.AddMinutes(2))));
        Assert.Equal(0, await _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().PollMailAsync(now.AddMinutes(2).AddSeconds(5))));
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().DispatchAsync());

        var first = await UntilRunAsync(automation.Id, 1);
        var second = await UntilRunAsync(automation.Id, 2);
        Assert.Equal(AutomationStart.Mail, first.Start);
        Assert.Contains("Invoice 43", first.Input, StringComparison.Ordinal);
        var reply = Assert.Single(FakeMailbox.Instance.SentFrom(address));
        Assert.Equal(["kim@example.com"], reply.To);
        Assert.Equal(("Re: Invoice 43", invoice.MessageId), (reply.Subject, reply.InReplyTo));
        Assert.StartsWith("echo: ", reply.Body, StringComparison.Ordinal);
        Assert.Contains("mailing list", second.ReplyError, StringComparison.Ordinal);
        Assert.Null(second.RepliedUtc);

        var page = await (await _site.AdminAsync()).GetStringAsync("/Automations/Edit?id=" + automation.Id);
        Assert.Contains("When a mail arrives", page, StringComparison.Ordinal);
        Assert.Contains("kim@example.com", page, StringComparison.Ordinal);
        Assert.Contains("Last look", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mail_automation_needs_a_mailbox_that_can_answer_and_a_failing_mailbox_says_why()
    {
        var tag = AiFactory.Tag();
        var reader = await ConnectorAsync(tag, CredentialKind.Mailbox, new() { ["provider"] = "gmail", ["address"] = tag + "@example.com", ["password"] = "wrong", ["readOnly"] = "true" });
        var agentId = (await AgentAsync(tag + "-a", [reader.Id])).Id;
        var errors = await _site.WithScopeAsync(async sp =>
        {
            var input = new AutomationInput(tag, agentId, "Sort the mail", true, AutomationTrigger.Mail, null, null, null, "UTC", false, 50_000, SourceCredentialId: null);
            var none = (await sp.GetRequiredService<AutomationService>().ValidateAsync(null, input)).Select(e => e.Field).ToList();
            var readOnly = (await sp.GetRequiredService<AutomationService>().ValidateAsync(null, input with { SourceCredentialId = reader.Id, ReplyToSender = true })).Select(e => e.Field).ToList();
            return (none, readOnly);
        });
        Assert.Contains("SourceCredentialId", errors.none);
        Assert.Contains("ReplyToSender", errors.readOnly);

        var automation = await AutomationAsync(tag, [reader.Id], AutomationTrigger.Mail, reader.Id);
        await _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().PollMailAsync(DateTime.UtcNow.AddMinutes(5)));
        var failing = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().FindAsync(automation.Id));
        Assert.Contains("refused the sign-in", failing!.SourceError, StringComparison.Ordinal);
        Assert.Contains("did not answer", await (await _site.AdminAsync()).GetStringAsync("/Automations/Edit?id=" + automation.Id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_of_every_connector_answers_and_the_menu_calls_them_connectors()
    {
        var tag = AiFactory.Tag();
        var admin = await _site.AdminAsync();
        foreach (var (kind, settings) in new (CredentialKind, Dictionary<string, string?>)[]
        {
            (CredentialKind.Mailbox, new() { ["provider"] = "other", ["address"] = tag + "@example.com", ["password"] = "pw", ["imapHost"] = "mail.example.com", ["smtpHost"] = "mail.example.com" }),
            (CredentialKind.WhatsApp, new() { ["phoneNumberId"] = "1234567", ["accessToken"] = "tok" }),
            (CredentialKind.Web, new() { ["allowLocal"] = "true", ["allowedSites"] = "example.com\nwikipedia.org" }),
            (CredentialKind.Browser, new() { ["endpoint"] = "ws://browserless:3000", ["token"] = "bl" }),
        })
        {
            var credential = await ConnectorAsync(tag + "-" + kind.ToString().ToLowerInvariant(), kind, settings);
            var page = await admin.GetAsync("/Credentials/Edit?id=" + credential.Id);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var test = await AiFactory.PostFormAsync(admin, "/Credentials/Edit?id=" + credential.Id, [], "/Credentials/Edit?handler=Test&id=" + credential.Id);
            Assert.Equal(HttpStatusCode.Redirect, test.StatusCode);
        }

        var list = await admin.GetStringAsync("/Credentials?kind=web");
        Assert.Contains("example.com, wikipedia.org", list, StringComparison.Ordinal);
        Assert.Contains(">Connectors<", await admin.GetStringAsync("/Overview"), StringComparison.Ordinal);
        Assert.Contains("When a WhatsApp message arrives", await admin.GetStringAsync("/Automations/Edit"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private Task<Credential> ConnectorAsync(string name, CredentialKind kind, Dictionary<string, string?> settings)
        => _site.WithScopeAsync(async sp =>
        {
            var (credential, errors) = await sp.GetRequiredService<CredentialService>().SaveAsync(null, new CredentialInput(name, kind, Settings: settings));
            Assert.True(credential is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return credential!;
        });

    private async Task<Agent> AgentAsync(string tag, IReadOnlyList<long> credentials, string? allowed = null)
    {
        var profile = await _site.ProfileAsync(tag, "agent");
        await _site.ModelAsync(tag, [(profile, "gpt-agent")]);
        return await _site.WithScopeAsync(async sp =>
        {
            var (agent, errors) = await sp.GetRequiredService<AgentService>().SaveAsync(null, new AgentInput(tag, "Tests connectors", tag, null, true, ChatAccess.Admins, allowed, false, 8, 30, 16_000, credentials));
            Assert.True(agent is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return agent!;
        });
    }

    private async Task<Automation> AutomationAsync(string tag, IReadOnlyList<long> credentials, AutomationTrigger trigger, long source, string? from = null, bool reply = false, bool thread = false)
    {
        var agent = await AgentAsync(tag, credentials);
        return await _site.WithScopeAsync(async sp =>
        {
            var adminId = await sp.GetRequiredService<MatAiDbContext>().Users.Where(u => u.Username == DevAccount.Username).Select(u => u.Id).SingleAsync();
            var (automation, errors) = await sp.GetRequiredService<AutomationService>().SaveAsync(null,
                new AutomationInput(tag, agent.Id, "Answer the sender kindly", true, trigger, null, null, null, "UTC", false, 50_000,
                    SourceCredentialId: source, SourceFrom: from, ReplyToSender: reply, ThreadPerSender: thread), adminId);
            Assert.True(automation is not null, string.Join(", ", errors.Select(e => e.Field + ": " + e.Message)));
            return automation!;
        });
    }

    private Task<List<ConnectorEvent>> EventsAsync(long automationId)
        => _site.WithScopeAsync(sp => sp.GetRequiredService<ConnectorEventService>().OfAutomationAsync(automationId));

    /// <summary>The <paramref name="count"/>th run of the automation once it ended (the connector worker starts it, the automation worker runs it); fails after 20 s.</summary>
    private async Task<AutomationRun> UntilRunAsync(long automationId, int count)
    {
        for (var i = 0; i < 400; i++)
        {
            var runs = await _site.WithScopeAsync(sp => sp.GetRequiredService<AutomationService>().RunsAsync(automationId));
            if (runs.Count >= count && runs.OrderBy(r => r.Id).ElementAt(count - 1) is { IsOpen: false } run)
            {
                return run;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"Run {count} of automation {automationId} did not end.");
        return null!;
    }

    private static JsonObject Delivery(string phoneNumberId, string from, string id, string text) => new()
    {
        ["object"] = "whatsapp_business_account",
        ["entry"] = new JsonArray(new JsonObject
        {
            ["id"] = "1",
            ["changes"] = new JsonArray(new JsonObject
            {
                ["field"] = "messages",
                ["value"] = new JsonObject
                {
                    ["messaging_product"] = "whatsapp",
                    ["metadata"] = new JsonObject { ["phone_number_id"] = phoneNumberId },
                    ["contacts"] = new JsonArray(new JsonObject { ["wa_id"] = from, ["profile"] = new JsonObject { ["name"] = "Kim" } }),
                    ["messages"] = new JsonArray(new JsonObject
                    {
                        ["from"] = from, ["id"] = id, ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["type"] = "text", ["text"] = new JsonObject { ["body"] = text },
                    }),
                },
            }),
        }),
    };

    private static async Task<HttpResponseMessage> HookAsync(HttpClient client, long id, JsonObject payload, string? secret)
    {
        var body = Encoding.UTF8.GetBytes(payload.ToJsonString());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/whatsapp/{id}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (secret is not null)
        {
            request.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)));
        }

        return await client.SendAsync(request);
    }

    private async Task<(HttpClient Browser, string Token)> AdminChatAsync()
    {
        var browser = await _site.AdminAsync();
        return (browser, await AiFactory.TokenAsync(browser, "/Chat"));
    }

    private static async Task<List<JsonObject>> SendAsync(HttpClient browser, string token, JsonObject body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/chat/api/send") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Add("RequestVerificationToken", token);
        var response = await browser.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return AiFactory.Objects(text);
    }

    private static async Task DecideAsync(HttpClient browser, string token, long runId, bool approve)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/chat/api/decide") { Content = new StringContent(new JsonObject { ["runId"] = runId, ["approve"] = approve }.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Add("RequestVerificationToken", token);
        var response = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await response.Content.ReadAsStringAsync();
    }
}
