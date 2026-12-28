using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Connectors;
using MatAi.Core.Connectors.Browser;
using MatAi.Core.Connectors.Events;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Entities;
using MimeKit;

namespace MatAi.Tests;

/// <summary>The rules of the connectors, pure: what runs and what waits, where the web tools may go, the text of a page, WhatsApp's webhook, who may start an automation.</summary>
public sealed class ConnectorRulesTests
{
    private static Agent AgentWith(string? allowed = null, bool askAlways = false) => new() { Name = "a", AllowedCommands = allowed, AskAlways = askAlways };

    // ------------------------------------------------------------------ the rules

    [Fact]
    public void A_read_runs_a_change_waits_unless_a_line_of_the_list_names_the_tool_and_ask_always_asks()
    {
        Assert.Equal(ToolVerdict.Run, ToolRules.Connector(AgentWith(), "mail_list", ToolEffect.Read).Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith(), "mail_send", ToolEffect.Change, "a@example.com").Verdict);
        Assert.Equal(ToolVerdict.Run, ToolRules.Connector(AgentWith("mail_send *@example.com"), "mail_send", ToolEffect.Change, "a@example.com").Verdict);

        // Every recipient must be allowed, a bare * allows no connector, another tool's line allows nothing here.
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith("mail_send *@example.com"), "mail_send", ToolEffect.Change, "a@example.com", "b@other.org").Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith("*"), "mail_send", ToolEffect.Change, "a@example.com").Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith("mail_move *"), "mail_send", ToolEffect.Change, "a@example.com").Verdict);
        Assert.Equal(ToolVerdict.Run, ToolRules.Connector(AgentWith("whatsapp_send 4917*"), "whatsapp_send", ToolEffect.Change, "4917012345678").Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith("whatsapp_send 4917*"), "whatsapp_send", ToolEffect.Change, "4915112345678").Verdict);
        Assert.Equal(ToolVerdict.Run, ToolRules.Connector(AgentWith("browser_click *"), "browser_click", ToolEffect.Change, "3").Verdict);

        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith(askAlways: true), "web_fetch", ToolEffect.Read).Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.Connector(AgentWith("x *"), "x", ToolEffect.Always, "y").Verdict);
        Assert.Equal(ToolVerdict.Refuse, ToolRules.Connector(AgentWith("mail_send *"), "mail_send", ToolEffect.Change, "a@example.com\nb").Verdict);
    }

    [Fact]
    public void Mail_names_each_recipient_and_a_read_only_mailbox_sends_nothing()
    {
        var connector = new MailConnector(FakeMailbox.Instance);
        var box = new Credential { Id = 1, Name = "inbox", Kind = CredentialKind.Mailbox, Settings = "{\"provider\":\"gmail\",\"address\":\"me@gmail.com\"}" };
        var send = JsonNode.Parse("{\"to\":[\"A@Example.com\"],\"cc\":\"b@other.org\",\"subject\":\"Hi\",\"body\":\"x\"}")!.AsObject();

        var plan = connector.Plan(AgentWith("mail_send *@example.com"), MailConnector.Send, box, send);
        Assert.Equal(ToolVerdict.Ask, plan.Decision.Verdict);
        Assert.Equal("to A@Example.com, b@other.org: Hi", plan.Input);
        Assert.Equal(ToolVerdict.Run, connector.Plan(AgentWith("mail_send *@example.com\nmail_send b@other.org"), MailConnector.Send, box, send).Decision.Verdict);
        Assert.Equal(ToolVerdict.Refuse, connector.Plan(AgentWith(), MailConnector.Send, box, JsonNode.Parse("{\"to\":[\"not an address\"],\"body\":\"x\"}")!.AsObject()).Decision.Verdict);
        Assert.Equal(ToolVerdict.Run, connector.Plan(AgentWith(), MailConnector.Read, box, JsonNode.Parse("{\"id\":4}")!.AsObject()).Decision.Verdict);
        Assert.Equal(ToolVerdict.Refuse, connector.Plan(AgentWith(), MailConnector.Read, box, new JsonObject()).Decision.Verdict);

        box.Settings = "{\"provider\":\"gmail\",\"address\":\"me@gmail.com\",\"readOnly\":\"true\"}";
        Assert.Equal(ToolVerdict.Refuse, connector.Plan(AgentWith("mail_send *"), MailConnector.Send, box, send).Decision.Verdict);
        Assert.DoesNotContain(connector.Offer([box]), o => o.Function is MailConnector.Send or MailConnector.Move);
        Assert.Contains(connector.Offer([box]), o => o.Function == MailConnector.List);
    }

    [Fact]
    public void A_preset_fills_the_servers_and_another_server_needs_them()
    {
        var gmail = MailConnector.AccountOf(new UnlockedCredential(new Credential { Settings = "{\"provider\":\"gmail\",\"address\":\"me@gmail.com\"}" }, "app-password", null));
        Assert.Equal(("imap.gmail.com", 993, MailboxSecurity.Ssl, "smtp.gmail.com", 465, "me@gmail.com"), (gmail.ImapHost, gmail.ImapPort, gmail.ImapSecurity, gmail.SmtpHost, gmail.SmtpPort, gmail.Username));

        var own = MailConnector.AccountOf(new UnlockedCredential(new Credential
        {
            Settings = "{\"provider\":\"other\",\"address\":\"me@example.com\",\"username\":\"me\",\"imapHost\":\"mail.example.com\",\"imapSecurity\":\"starttls\",\"smtpHost\":\"mail.example.com\",\"smtpSecurity\":\"starttls\"}",
        }, "pw", null));
        Assert.Equal(("mail.example.com", 143, 587, "me"), (own.ImapHost, own.ImapPort, own.SmtpPort, own.Username));

        var errors = new List<(string, string)>();
        var settings = new ConnectorSettings(new Dictionary<string, string?> { ["provider"] = "other", ["address"] = "me@example.com" });
        new MailConnector(FakeMailbox.Instance).Validate(settings, new SecretState(true, true, false, false, false), null, errors);
        Assert.Contains(errors, e => e.Item1 == "imapHost");
        Assert.Contains(errors, e => e.Item1 == "smtpHost");
    }

    // ------------------------------------------------------------------ the web

    [Theory]
    [InlineData("https://example.com/a", null)]
    [InlineData("http://93.184.216.34/", null)]
    [InlineData("ftp://example.com/", "Only http")]
    [InlineData("file:///etc/passwd", "Only http")]
    [InlineData("https://user:pw@example.com/", "user name")]
    [InlineData("http://localhost:8080/", "local network")]
    [InlineData("http://nas.local/", "local network")]
    [InlineData("http://router/", "local network")]
    [InlineData("http://192.168.1.1/", "not a public address")]
    [InlineData("http://10.0.0.5/", "not a public address")]
    [InlineData("http://172.20.0.2/", "not a public address")]
    [InlineData("http://169.254.169.254/latest/meta-data", "not a public address")]
    [InlineData("http://100.100.1.1/", "not a public address")]
    [InlineData("http://127.0.0.1/", "not a public address")]
    [InlineData("http://[::1]/", "not a public address")]
    [InlineData("http://[fd00::1]/", "not a public address")]
    [InlineData("http://[::ffff:192.168.0.1]/", "not a public address")]
    public void The_web_tools_reach_public_sites_only(string url, string? refusal)
    {
        var result = WebGuard.Check(new Uri(url), WebPolicy.Public);
        if (refusal is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(refusal, result, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_local_network_and_the_lists_of_sites_are_the_connectors_choice()
    {
        var local = new WebPolicy(true, [], []);
        Assert.Null(WebGuard.Check(new Uri("http://192.168.1.10:8123/"), local));
        Assert.Null(WebGuard.Check(new Uri("http://nas.local/"), local));

        var only = new WebPolicy(false, ["wikipedia.org", "*.example.com"], ["evil.wikipedia.org"]);
        Assert.Null(WebGuard.Check(new Uri("https://de.wikipedia.org/wiki/X"), only));
        Assert.Null(WebGuard.Check(new Uri("https://wikipedia.org/"), only));
        Assert.Null(WebGuard.Check(new Uri("https://shop.example.com/"), only));
        Assert.NotNull(WebGuard.Check(new Uri("https://example.com/"), only));
        Assert.NotNull(WebGuard.Check(new Uri("https://notwikipedia.org/"), only));
        Assert.NotNull(WebGuard.Check(new Uri("https://evil.wikipedia.org/"), only));

        Assert.True(WebGuard.IsPublic(IPAddress.Parse("1.1.1.1")));
        Assert.True(WebGuard.IsPublic(IPAddress.Parse("2606:4700:4700::1111")));
        Assert.False(WebGuard.IsPublic(IPAddress.Parse("0.0.0.0")));
        Assert.False(WebGuard.IsPublic(IPAddress.Parse("224.0.0.1")));
        Assert.False(WebGuard.IsPublic(IPAddress.Parse("fe80::1")));
    }

    [Fact]
    public void A_page_becomes_text_with_headings_lists_and_numbered_links_without_its_scripts()
    {
        const string html = """
            <html><head><title> The  title </title><style>p{}</style></head>
            <body><nav><a href="/home">Home</a></nav>
            <main><h2>News</h2><p>First <b>bold</b> line.<script>alert(1)</script></p>
            <ul><li>One</li><li>Two <a href="https://other.org/x">there</a></li></ul>
            <p hidden>secret</p><img alt="A cat" src="c.png"><a href="javascript:void(0)">no</a></main></body></html>
            """;
        var page = HtmlText.Extract(html, new Uri("https://example.com/a/b"));

        Assert.Equal("The title", page.Title);
        Assert.Contains("## News", page.Text, StringComparison.Ordinal);
        Assert.Contains("First bold line.", page.Text, StringComparison.Ordinal);
        Assert.Contains("- One", page.Text, StringComparison.Ordinal);
        Assert.Contains("- Two there [1]", page.Text, StringComparison.Ordinal);
        Assert.Contains("[image: A cat]", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Home", page.Text, StringComparison.Ordinal);
        Assert.Equal([new PageLink(1, "there", "https://other.org/x")], page.Links);
        Assert.Contains("[1] there → https://other.org/x", page.Render("https://example.com/a/b", 10_000), StringComparison.Ordinal);
    }

    [Fact]
    public void A_view_of_the_browser_lists_what_can_be_used()
    {
        var view = new BrowserView("Shop", "https://shop.example.com/", "Welcome", [new BrowserElement(1, "link", "Cart", "https://shop.example.com/cart"), new BrowserElement(2, "input text", "Search", null)]);
        var text = view.Render(10_000);
        Assert.Contains("[1] link \"Cart\" → https://shop.example.com/cart", text, StringComparison.Ordinal);
        Assert.Contains("[2] input text \"Search\"", text, StringComparison.Ordinal);
        Assert.Equal(20, view.Render(20).Length);
    }

    // ------------------------------------------------------------------ WhatsApp

    [Fact]
    public void A_delivery_counts_only_with_the_signature_of_the_app_secret()
    {
        var body = Encoding.UTF8.GetBytes("{\"object\":\"whatsapp_business_account\"}");
        var signature = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("app-secret"), body));

        Assert.True(WhatsAppWebhook.IsSigned(body, signature, "app-secret"));
        Assert.True(WhatsAppWebhook.IsSigned(body, signature.ToUpperInvariant().Replace("SHA256=", "sha256=", StringComparison.Ordinal), "app-secret"));
        Assert.False(WhatsAppWebhook.IsSigned(body, signature, "another-secret"));
        Assert.False(WhatsAppWebhook.IsSigned(body, signature, null));
        Assert.False(WhatsAppWebhook.IsSigned(body, "sha256=zz", "app-secret"));
        Assert.False(WhatsAppWebhook.IsSigned(body, null, "app-secret"));
        Assert.False(WhatsAppWebhook.IsSigned(Encoding.UTF8.GetBytes("{}"), signature, "app-secret"));
    }

    [Fact]
    public void The_messages_of_a_delivery_have_their_sender_name_and_text_and_statuses_are_left_out()
    {
        var payload = JsonNode.Parse("""
            {"object":"whatsapp_business_account","entry":[{"id":"1","changes":[
              {"field":"messages","value":{"messaging_product":"whatsapp","metadata":{"display_phone_number":"491700000000","phone_number_id":"1234567"},
                "contacts":[{"profile":{"name":"Kim"},"wa_id":"4917012345678"}],
                "messages":[
                  {"from":"4917012345678","id":"wamid.A","timestamp":"1764950400","type":"text","text":{"body":"Hello"}},
                  {"from":"4917012345678","id":"wamid.B","timestamp":"1764950401","type":"image","image":{"caption":"My bill","id":"m1","mime_type":"image/jpeg"}},
                  {"from":"4917012345678","id":"wamid.C","timestamp":"1764950402","type":"audio","audio":{"id":"m2"}}]}},
              {"field":"messages","value":{"statuses":[{"id":"wamid.X","status":"read"}]}}]}]}
            """);
        var messages = WhatsAppWebhook.Messages(payload);

        Assert.Equal(["wamid.A", "wamid.B", "wamid.C"], messages.Select(m => m.Id).ToList());
        Assert.All(messages, m => Assert.Equal(("4917012345678", "Kim", "1234567"), (m.From, m.Name, m.PhoneNumberId)));
        Assert.Equal("Hello", messages[0].Text);
        Assert.Equal("[a picture]\nMy bill", messages[1].Text);
        Assert.Null(messages[0].Media);
        Assert.Equal(new WhatsAppMedia("m1", "image", "image/jpeg", null), messages[1].Media);
        Assert.Equal("audio", messages[2].Media!.Type);
        Assert.Contains("voice message", messages[2].Text, StringComparison.Ordinal);
        Assert.Equal(new DateTime(2025, 12, 5, 16, 0, 0, DateTimeKind.Utc), messages[0].SentUtc);
        Assert.Empty(WhatsAppWebhook.Messages(JsonNode.Parse("{}")));
    }

    [Theory]
    [InlineData("+49 170 1234567", true, "491701234567")]
    [InlineData("0049 170 1234567", true, "491701234567")]
    [InlineData("4917012345678", true, "4917012345678")]
    [InlineData("12345", false, "12345")]
    [InlineData("49170abc", false, "49170")]
    public void A_number_has_the_country_code_and_only_digits(string number, bool valid, string normalized)
    {
        Assert.Equal(valid, WhatsAppNumbers.IsNumber(number));
        Assert.Equal(normalized, WhatsAppNumbers.Normalize(number));
    }

    [Fact]
    public void Whatsapp_send_waits_for_a_number_the_list_does_not_name_and_refuses_a_bad_one()
    {
        var connector = new WhatsAppConnector(FakeWhatsApp.Instance);
        var number = new Credential { Id = 2, Name = "shop", Kind = CredentialKind.WhatsApp, Settings = "{\"phoneNumberId\":\"1234567\"}" };
        Assert.Equal(ToolVerdict.Ask, connector.Plan(AgentWith(), WhatsAppConnector.Send, number, JsonNode.Parse("{\"to\":\"+49 170 1234567\",\"text\":\"Hi\"}")!.AsObject()).Decision.Verdict);
        var allowed = connector.Plan(AgentWith("whatsapp_send 49170*"), WhatsAppConnector.Send, number, JsonNode.Parse("{\"to\":\"+49 170 1234567\",\"text\":\"Hi\"}")!.AsObject());
        Assert.Equal((ToolVerdict.Run, "to 491701234567: Hi"), (allowed.Decision.Verdict, allowed.Input));
        Assert.Equal(ToolVerdict.Refuse, connector.Plan(AgentWith(), WhatsAppConnector.Send, number, JsonNode.Parse("{\"to\":\"123\",\"text\":\"Hi\"}")!.AsObject()).Decision.Verdict);
        Assert.Equal(ToolVerdict.Refuse, connector.Plan(AgentWith(), WhatsAppConnector.Send, number, JsonNode.Parse("{\"to\":\"4917012345678\",\"text\":\" \"}")!.AsObject()).Decision.Verdict);
    }

    // ------------------------------------------------------------------ who starts an automation

    [Fact]
    public void An_automation_wants_the_senders_of_its_list_and_its_words()
    {
        var mail = new Automation { Trigger = AutomationTrigger.Mail, SourceFrom = "boss@example.com\n*@shop.example", SourceMatch = "invoice" };
        Assert.True(ConnectorEventRules.Wants(mail, "Boss@Example.com", "Your Invoice", "…"));
        Assert.True(ConnectorEventRules.Wants(mail, "orders@shop.example", "Hello", "the invoice is attached"));
        Assert.False(ConnectorEventRules.Wants(mail, "boss@example.com", "Lunch?", "no"));
        Assert.False(ConnectorEventRules.Wants(mail, "someone@else.org", "invoice", "invoice"));
        Assert.True(ConnectorEventRules.Wants(new Automation { Trigger = AutomationTrigger.Mail }, "anyone@x.org", null, "anything"));

        var whatsApp = new Automation { Trigger = AutomationTrigger.WhatsApp, SourceFrom = "+49 170 1234567, 0043*" };
        Assert.True(ConnectorEventRules.Wants(whatsApp, "491701234567", null, "Hi"));
        Assert.True(ConnectorEventRules.Wants(whatsApp, "436641234567", null, "Hi"));
        Assert.False(ConnectorEventRules.Wants(whatsApp, "4915112345678", null, "Hi"));
    }

    [Fact]
    public void The_input_of_a_run_says_who_wrote_and_when()
    {
        var mail = ConnectorEventRules.Input(new ConnectorEvent
        {
            Source = AutomationTrigger.Mail, Sender = "kim@example.com", SenderName = "Kim", Subject = "Hi", Text = "Body", Reference = "INBOX:7",
            ReceivedUtc = new DateTime(2026, 12, 5, 9, 30, 0, DateTimeKind.Utc),
        });
        Assert.Equal("From: Kim <kim@example.com>\nDate: 2026-12-05 09:30 UTC\nSubject: Hi\nIn the mailbox: INBOX id 7\n\nBody", mail);

        var whatsApp = ConnectorEventRules.Input(new ConnectorEvent { Source = AutomationTrigger.WhatsApp, Sender = "4917012345678", SenderName = "Kim", Text = "Hello", ReceivedUtc = new DateTime(2026, 12, 5, 9, 30, 0, DateTimeKind.Utc) });
        Assert.StartsWith("From: +4917012345678 (Kim)\n", whatsApp, StringComparison.Ordinal);
    }

    [Fact]
    public void A_mail_knows_when_it_is_an_auto_reply_or_from_a_list_and_its_html_becomes_text()
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Kim", "kim@example.com"));
        message.To.Add(MailboxAddress.Parse("me@example.com"));
        message.Subject = "Out of office";
        message.Headers.Add("Auto-Submitted", "auto-replied");
        message.Headers.Add("List-Id", "<news.example.com>");
        message.Body = new TextPart("html") { Text = "<p>I am <b>away</b>.</p><script>x()</script>" };
        var mail = MailboxClient.Of(message, "INBOX", 9);

        Assert.True(mail.AutoSubmitted);
        Assert.True(mail.Bulk);
        Assert.Equal("I am away.", mail.Text);
        Assert.Equal("Kim <kim@example.com>", mail.From);
        Assert.Equal((0u, 0u), MailboxClient.ParseCursor(null));
        Assert.Equal((5u, 42u), MailboxClient.ParseCursor("5:42"));
    }
}
