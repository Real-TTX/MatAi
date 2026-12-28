#:project ../../src/MatAi.Core/MatAi.Core.csproj
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property PublishAot=false

// The connectors against real counterparts (not the fakes of the unit tests): a page server of its own (HttpListener), a headless Chrome over DevTools, a mail
// server (IMAP and SMTP), and a stand-in of Meta's Graph API that looks at what MatAi sends.
//
//   dotnet run tests/real/connectors.cs -- --chrome http://localhost:9333 --imap host:port --smtp host:port
//
// The mail server is a GreenMail (auth off, plain ports): docker run -d -p 3143:3143 -p 3025:3025 -e GREENMAIL_OPTS="-Dgreenmail.setup.test.all
// -Dgreenmail.hostname=0.0.0.0 -Dgreenmail.auth.disabled" greenmail/standalone. Chrome: chrome-headless-shell --remote-debugging-port=9333 --user-data-dir=<tmp>.
// Each part that has no counterpart is left out and says so. Exit code 1 when a check fails.
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Connectors;
using MatAi.Core.Connectors.Browser;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Connectors.WhatsApp;
using MatAi.Core.Entities;
using Microsoft.Extensions.Logging.Abstractions;

var options = Args(args);
var failures = 0;
void Check(bool ok, string what)
{
    Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    if (!ok)
    {
        failures++;
    }
}

// ------------------------------------------------------------------ a page server of its own
var port = Free();
using var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/");
listener.Prefixes.Add($"http://localhost:{port}/");
var pdf = "%PDF-1.4\n%stand-in\n"u8.ToArray();
var pixel = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
var pixels = new List<string>();
listener.Start();
var graphCalls = new List<(string Method, string Path, string? Auth, string Body)>();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext http;
        try
        {
            http = await listener.GetContextAsync();
        }
        catch (Exception)
        {
            return;
        }

        var path = http.Request.Url!.AbsolutePath;
        var body = await new StreamReader(http.Request.InputStream).ReadToEndAsync();
        string html;
        var status = 200;
        var type = "text/html; charset=utf-8";
        if (path is "/list" or "/graph/blob" || path.StartsWith("/pixel", StringComparison.Ordinal))
        {
            lock (pixels)
            {
                pixels.Add(path + (path == "/graph/blob" ? " " + http.Request.Headers["Authorization"] : string.Empty));
            }

            http.Response.ContentType = path.StartsWith("/pixel", StringComparison.Ordinal) ? "image/png" : "application/pdf";
            await http.Response.OutputStream.WriteAsync(path.StartsWith("/pixel", StringComparison.Ordinal) ? pixel : pdf);
            http.Response.Close();
            continue;
        }

        if (path.EndsWith("/media", StringComparison.Ordinal) || path.EndsWith("/55", StringComparison.Ordinal))
        {
            lock (graphCalls)
            {
                graphCalls.Add((http.Request.HttpMethod, path, http.Request.Headers["Authorization"], body));
            }

            type = "application/json";
            html = path.EndsWith("/media", StringComparison.Ordinal) ? "{\"id\":\"55\"}" : $"{{\"url\":\"http://127.0.0.1:{port}/graph/blob\",\"mime_type\":\"application/pdf\",\"file_size\":{pdf.Length}}}";
        }
        else if (path.StartsWith("/graph/", StringComparison.Ordinal))
        {
            lock (graphCalls)
            {
                graphCalls.Add((http.Request.HttpMethod, path, http.Request.Headers["Authorization"], body));
            }

            type = "application/json";
            var to = (string?)JsonNode.Parse(body.Length > 0 ? body : "{}")?["to"];
            (status, html) = path.EndsWith("/messages", StringComparison.Ordinal)
                ? to == "999" ? (400, "{\"error\":{\"message\":\"(#131047) Re-engagement message\",\"error_data\":{\"details\":\"More than 24 hours have passed.\"}}}") : (200, "{\"messages\":[{\"id\":\"wamid.REAL\"}]}")
                : (200, "{\"verified_name\":\"Test Shop\",\"display_phone_number\":\"+49 170 0000000\"}");
        }
        else if (path == "/redirect")
        {
            http.Response.StatusCode = 302;
            http.Response.RedirectLocation = $"http://localhost:{port}/elsewhere";
            http.Response.Close();
            continue;
        }
        else if (path == "/search")
        {
            html = $"<html><head><title>Results</title></head><body><main><h1>You searched</h1><p id='q'>{WebUtility.HtmlEncode(http.Request.QueryString["q"])}</p></main></body></html>";
        }
        else if (path == "/long")
        {
            html = $"<html><head><title>Long</title></head><body style='margin:0'><div style='height:9000px'>Top<img src='/pixel-own.png'><img src='http://localhost:{port}/pixel-blocked.png'></div></body></html>";
        }
        else if (path == "/away")
        {
            html = "<html><body><script>location.href='http://blocked.test/'</script>Leaving</body></html>";
        }
        else
        {
            html = """
                <html><head><title>MatAi check</title><script>document.addEventListener('DOMContentLoaded',()=>{document.getElementById('late').textContent='Made by JavaScript';});</script></head>
                <body><main><h1>Welcome</h1><p id="late">static</p>
                <form action="/search"><label for="q">Search</label><input id="q" name="q"><button type="submit">Go</button></form>
                <a href="/search?q=link">A link</a></main></body></html>
                """;
        }

        var bytes = Encoding.UTF8.GetBytes(html);
        http.Response.StatusCode = status;
        http.Response.ContentType = type;
        await http.Response.OutputStream.WriteAsync(bytes);
        http.Response.Close();
    }
});
var site = $"http://127.0.0.1:{port}";
var factory = new Factory();
var timeout = TimeSpan.FromSeconds(20);

// ------------------------------------------------------------------ the web
Console.WriteLine("Web");
var reader = new WebReader(factory);
var local = new WebPolicy(true, [], []);
var page = await reader.FetchAsync(new Uri(site + "/"), local, timeout, CancellationToken.None);
Check(page.Status == 200 && page.Page.Title == "MatAi check" && page.Page.Text.Contains("# Welcome", StringComparison.Ordinal), "web_fetch reads a page of the local network when the connector allows it");
Check(page.Page.Links.Any(l => l.Url == site + "/search?q=link"), "its links are absolute and numbered");
try
{
    await reader.FetchAsync(new Uri(site + "/"), WebPolicy.Public, timeout, CancellationToken.None);
    Check(false, "a private address is refused without the local network");
}
catch (WebRefusedException ex)
{
    Check(ex.Message.Contains("not a public address", StringComparison.Ordinal), "a private address is refused without the local network: " + ex.Message);
}

try
{
    await reader.FetchAsync(new Uri(site + "/redirect"), new WebPolicy(true, ["127.0.0.1"], []), timeout, CancellationToken.None);
    Check(false, "a redirect to a site off the list is refused");
}
catch (WebRefusedException ex)
{
    Check(ex.Message.Contains("localhost is not one of the sites", StringComparison.Ordinal), "a redirect to a site off the list is refused: " + ex.Message);
}

var priceList = await reader.FetchAsync(new Uri(site + "/list"), local, timeout, CancellationToken.None);
Check(priceList.File is { Name: "list.pdf", MediaType: "application/pdf" } && priceList.File.Content.SequenceEqual(pdf), "a PDF comes as a file with its bytes");

using (var raw = new HttpClient(SafeWebHandler.Create()))
{
    // Past the address check (as a name that resolves differently later would be): the connection itself refuses.
    using var request = new HttpRequestMessage(HttpMethod.Get, $"http://localhost:{port}/");
    request.Options.Set(SafeWebHandler.PolicyKey, WebPolicy.Public);
    try
    {
        await raw.SendAsync(request);
        Check(false, "the connection refuses a name that resolves to the local network");
    }
    catch (HttpRequestException ex)
    {
        Check(ex.Message.Contains("resolves to an address of the local network", StringComparison.Ordinal), "the connection refuses a name that resolves to the local network");
    }
}

// ------------------------------------------------------------------ WhatsApp (a stand-in of the Graph API)
Console.WriteLine("WhatsApp");
var whatsApp = new WhatsAppClient(factory);
var account = new WhatsAppAccount(site + "/graph/v21.0", "1234567", "real-token");
var sent = await whatsApp.SendTextAsync(account, "4917012345678", "Hello from MatAi", timeout, CancellationToken.None);
var call = graphCalls.Last();
var json = JsonNode.Parse(call.Body)!;
Check(sent.Ok && sent.MessageId == "wamid.REAL", "a text goes out and its id comes back");
Check(call.Path == "/graph/v21.0/1234567/messages" && call.Auth == "Bearer real-token", "to the number's messages with the token as bearer");
Check((string?)json["messaging_product"] == "whatsapp" && (string?)json["to"] == "4917012345678" && (string?)json["text"]!["body"] == "Hello from MatAi", "in Meta's shape");
var refused = await whatsApp.SendTextAsync(account, "999", "x", timeout, CancellationToken.None);
Check(!refused.Ok && refused.Error!.Contains("More than 24 hours", StringComparison.Ordinal), "Meta's refusal is read: " + refused.Error);
using (var bytes = new MemoryStream(pdf))
{
    var file = await whatsApp.SendFileAsync(account, "4917012345678", new WhatsAppFile("Offer.pdf", "application/pdf", false, bytes), "Yours", timeout, CancellationToken.None);
    var message = JsonNode.Parse(graphCalls.Last().Body)!;
    Check(file.Ok && graphCalls[^2].Body.Contains("filename=\"file.pdf\"", StringComparison.Ordinal) && (string?)message["document"]!["id"] == "55" && (string?)message["document"]!["filename"] == "Offer.pdf", "a file is uploaded, then sent by its id");
}

var media = await whatsApp.DownloadAsync(account, "55", 1000, timeout, CancellationToken.None);
Check(media.Content?.SequenceEqual(pdf) == true && pixels.Contains("/graph/blob Bearer real-token"), "media is fetched in two steps with the token");
var described = await whatsApp.DescribeAsync(account, timeout, CancellationToken.None);
Check(described.Ok && described.MessageId == "Test Shop +49 170 0000000", "the test names the number: " + described.MessageId);

// ------------------------------------------------------------------ Chrome
if (options.GetValueOrDefault("chrome") is { } chrome)
{
    Console.WriteLine("Browser " + chrome);
    await using var driver = new CdpBrowserDriver(NullLogger<CdpBrowserDriver>.Instance);
    Check((await driver.TestAsync(new BrowserTarget(chrome, null, local), timeout, CancellationToken.None)).Contains("Chrome", StringComparison.Ordinal), "it connects");
    var key = new BrowserSessionKey(1, 1, 1);
    var target = new BrowserTarget(chrome, null, local);
    var view = await driver.OpenAsync(key, target, new Uri(site + "/"), timeout, CancellationToken.None);
    Check(view.Title == "MatAi check" && view.Text.Contains("Made by JavaScript", StringComparison.Ordinal), "a page opens and its JavaScript ran");
    var field = view.Elements.FirstOrDefault(e => e.Kind.StartsWith("input", StringComparison.Ordinal));
    Check(field is { Label: "Search" } && view.Elements.Any(e => e is { Kind: "link", Label: "A link" }), "its field, button and link are numbered: " + string.Join(", ", view.Elements.Select(e => $"[{e.Ref}] {e.Kind} {e.Label}")));
    var typed = await driver.TypeAsync(key, target, field!.Ref, "matai rocks", true, timeout, CancellationToken.None);
    Check(typed.Url.Contains("/search?q=matai+rocks", StringComparison.Ordinal) && typed.Text.Contains("matai rocks", StringComparison.Ordinal), "typing and Enter send the form: " + typed.Url);
    var back = await driver.OpenAsync(key, target, new Uri(site + "/"), timeout, CancellationToken.None);
    var clicked = await driver.ClickAsync(key, target, back.Elements.First(e => e.Kind == "link").Ref, timeout, CancellationToken.None);
    Check(clicked.Url.EndsWith("/search?q=link", StringComparison.Ordinal), "a click follows the link");
    try
    {
        await driver.ClickAsync(key, target, 999, timeout, CancellationToken.None);
        Check(false, "a ref that is not on the page is refused");
    }
    catch (BrowserRefusedException)
    {
        Check(true, "a ref that is not on the page is refused");
    }

    var embedding = new BrowserTarget(chrome, null, new WebPolicy(true, [], ["localhost"]));
    var longKey = new BrowserSessionKey(1, 1, 4);
    await driver.OpenAsync(longKey, embedding, new Uri(site + "/long"), timeout, CancellationToken.None);
    var window = await driver.ScreenshotAsync(longKey, embedding, false, timeout, CancellationToken.None);
    var whole = await driver.ScreenshotAsync(longKey, embedding, true, timeout, CancellationToken.None);
    static (int Width, int Height) SizeOf(byte[] png) => (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
    Check(SizeOf(window.Png) == (1280, 900) && !window.Cut && window.Title == "Long", "a screenshot shows the window: " + SizeOf(window.Png));
    Check(SizeOf(whole.Png).Height == CdpBrowserDriver.MaxShotHeight && whole.Cut, "a whole page is cut at the cap and says so: " + SizeOf(whole.Png));
    Check(pixels.Contains("/pixel-own.png") && !pixels.Contains("/pixel-blocked.png"), "a picture the page embeds from where the connector may not go is not loaded");

    var publicOnly = new BrowserTarget(chrome, null, WebPolicy.Public);
    try
    {
        await driver.OpenAsync(new BrowserSessionKey(1, 1, 2), publicOnly, new Uri(site + "/"), timeout, CancellationToken.None);
        Check(false, "the local network is refused without the setting");
    }
    catch (BrowserRefusedException ex)
    {
        Check(true, "the local network is refused without the setting: " + ex.Message);
    }

    var blocking = new BrowserTarget(chrome, null, new WebPolicy(true, [], ["blocked.test"]));
    try
    {
        await driver.OpenAsync(new BrowserSessionKey(1, 1, 3), blocking, new Uri(site + "/away"), timeout, CancellationToken.None);
        await Task.Delay(1500);
        var after = await driver.ReadAsync(new BrowserSessionKey(1, 1, 3), blocking, timeout, CancellationToken.None);
        Check(false, "a page cannot lead the browser to a blocked site: it got to " + after.Url);
    }
    catch (BrowserRefusedException ex)
    {
        Check(ex.Message.Contains("blocked.test is blocked", StringComparison.Ordinal), "a page cannot lead the browser to a blocked site, and the agent hears why: " + ex.Message);
    }
}
else
{
    Console.WriteLine("Browser: left out (no --chrome)");
}

// ------------------------------------------------------------------ mail
if (options.GetValueOrDefault("imap") is { } imap && options.GetValueOrDefault("smtp") is { } smtp)
{
    Console.WriteLine($"Mail IMAP {imap}, SMTP {smtp}");
    var client = new MailboxClient();
    MailboxAccount Box(string address) => new(imap.Split(':')[0], int.Parse(imap.Split(':')[1]), MailboxSecurity.None, smtp.Split(':')[0], int.Parse(smtp.Split(':')[1]), MailboxSecurity.None, address, "x", address, "Check");
    var run = Guid.NewGuid().ToString("N")[..8];
    var bot = Box($"bot-{run}@matai.test");
    var kim = Box($"kim-{run}@matai.test");
    await client.SendAsync(kim, new MailDraft([bot.Address], [], "Before", "Old mail"), timeout, CancellationToken.None);
    await Task.Delay(500);
    var first = await client.PollAsync(bot, "INBOX", null, 10, timeout, CancellationToken.None);
    Check(first.Messages.Count == 0 && first.Cursor.EndsWith(":1", StringComparison.Ordinal), "the first look only notes where the mailbox stands: " + first.Cursor);
    await client.SendAsync(kim, new MailDraft([bot.Address], [], "Invoice 7", "Please pay invoice 7."), timeout, CancellationToken.None);
    await Task.Delay(500);
    var poll = await client.PollAsync(bot, "INBOX", first.Cursor, 10, timeout, CancellationToken.None);
    var mail = poll.Messages.SingleOrDefault();
    Check(mail is { Subject: "Invoice 7" } && mail.Text.Contains("Please pay invoice 7.", StringComparison.Ordinal) && mail.FromAddress == kim.Address, "a new mail is found with its text and sender");
    Check((await client.PollAsync(bot, "INBOX", poll.Cursor, 10, timeout, CancellationToken.None)).Messages.Count == 0, "and only once");
    var list = await client.ListAsync(bot, "INBOX", false, "invoice", 10, timeout, CancellationToken.None);
    Check(list.Count == 1 && list[0].Subject == "Invoice 7", "mail_list searches");
    var read = await client.ReadAsync(bot, "INBOX", mail!.Uid, timeout, CancellationToken.None);
    Check(read?.MessageId == mail.MessageId && (await client.ListAsync(bot, "INBOX", true, null, 10, timeout, CancellationToken.None)).Count == 2, "mail_read reads and leaves it unread");
    using (var bytes = new MemoryStream(pdf))
    {
        await client.SendAsync(kim, new MailDraft([bot.Address], [], "With a file", "See there.") { Files = [new MailFile("Übersicht.pdf", "application/pdf", bytes)] }, timeout, CancellationToken.None);
    }

    await Task.Delay(500);
    var withFile = (await client.PollAsync(bot, "INBOX", poll.Cursor, 10, timeout, CancellationToken.None)).Messages.Single();
    var attached = await client.AttachmentsAsync(bot, "INBOX", withFile.Uid, timeout, CancellationToken.None);
    using (var bytes = new MemoryStream())
    {
        await attached!.Files.Single().Content.CopyToAsync(bytes);
        Check(withFile.Attachments.Single().Name == "Übersicht.pdf" && withFile.Attachments.Single().Size == pdf.Length && bytes.ToArray().SequenceEqual(pdf), "an attachment goes out and comes back byte by byte");
    }

    await client.SendAsync(bot, new MailDraft([kim.Address], [], "Re: Invoice 7", "Paid.", mail.MessageId, mail.References), timeout, CancellationToken.None);
    await Task.Delay(500);
    var answer = (await client.PollAsync(kim, "INBOX", "0:0", 10, timeout, CancellationToken.None)).Cursor;
    var kimsBox = await client.ListAsync(kim, "INBOX", false, "Paid", 10, timeout, CancellationToken.None);
    Check(kimsBox.Count == 1 && kimsBox[0].Subject == "Re: Invoice 7", "the reply arrives: " + answer);
    Check((await client.FoldersAsync(bot, timeout, CancellationToken.None)).Contains("INBOX"), "mail_folders lists the inbox");
    Check((await client.TestAsync(bot, timeout, CancellationToken.None)).StartsWith("IMAP: signed in", StringComparison.Ordinal), "the test signs in to both");
    var connector = new MailConnector(client);
    var credential = new UnlockedCredential(new Credential
    {
        Name = "bot", Kind = CredentialKind.Mailbox,
        Settings = $"{{\"provider\":\"other\",\"address\":\"{bot.Address}\",\"imapHost\":\"{bot.ImapHost}\",\"imapPort\":\"{bot.ImapPort}\",\"imapSecurity\":\"none\",\"smtpHost\":\"{bot.SmtpHost}\",\"smtpPort\":\"{bot.SmtpPort}\",\"smtpSecurity\":\"none\"}}",
    }, "x", null);
    var outcome = await connector.RunAsync(MailConnector.Read, credential, new JsonObject { ["id"] = mail.Uid }, new ToolContext(1, 1, timeout, 16_000), CancellationToken.None);
    Check(outcome.Status == ToolRunStatus.Done && outcome.Output.Contains("Subject: Invoice 7", StringComparison.Ordinal), "the connector's mail_read through the settings of another server");
}
else
{
    Console.WriteLine("Mail: left out (no --imap and --smtp)");
}

listener.Stop();
Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

static int Free()
{
    var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    socket.Start();
    var port = ((IPEndPoint)socket.LocalEndpoint).Port;
    socket.Stop();
    return port;
}

static Dictionary<string, string> Args(string[] args)
{
    var result = new Dictionary<string, string>();
    for (var i = 0; i + 1 < args.Length; i += 2)
    {
        result[args[i].TrimStart('-')] = args[i + 1];
    }

    return result;
}

/// <summary>The clients as MatAi registers them: the web through SafeWebHandler, the rest plain.</summary>
internal sealed class Factory : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
        => name == SafeWebHandler.ClientName ? new HttpClient(SafeWebHandler.Create(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan } : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
}
