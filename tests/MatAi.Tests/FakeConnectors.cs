using System.Collections.Concurrent;
using MatAi.Core.Connectors.Browser;
using MatAi.Core.Connectors.Mail;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Connectors.WhatsApp;

namespace MatAi.Tests;

/// <summary>
/// The mailboxes of the tests: no server. Each mailbox (by its address) has a folder of mails a test puts in (<see cref="Deliver"/>); sent mails are kept. A
/// password <c>wrong</c> is refused as a server would. The real <see cref="MailboxClient"/> runs in the browser check against a mail server.
/// </summary>
public sealed class FakeMailbox : IMailboxClient
{
    public static readonly FakeMailbox Instance = new();

    private readonly ConcurrentDictionary<string, List<MailMessage>> _boxes = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<(MailboxAccount Account, MailDraft Mail)> Sent { get; } = new();

    public ConcurrentQueue<(string Address, uint Uid, string Target)> Moved { get; } = new();

    /// <summary>The files that went with a sent mail.</summary>
    public ConcurrentQueue<(string Address, string Name, string MediaType, byte[] Content)> SentFiles { get; } = new();

    private readonly ConcurrentDictionary<string, byte[]> _attached = new();

    /// <summary>Puts a mail into the inbox of <paramref name="address"/> (the next UID); returns it.</summary>
    public MailMessage Deliver(string address, string from, string subject, string text, bool bulk = false, bool auto = false,
        params (string Name, string MediaType, byte[] Content, bool Inline)[] files)
    {
        var box = _boxes.GetOrAdd(address, _ => []);
        lock (box)
        {
            var uid = (uint)box.Count + 1;
            var mail = new MailMessage(uid, "INBOX", $"<{Guid.NewGuid():N}@test>", DateTimeOffset.UtcNow, from, "Sender " + uid, address, string.Empty, subject, text,
                files.Select((f, i) => new MailAttachment(i + 1, f.Name, f.MediaType, f.Content.Length, f.Inline)).ToList(), null, auto, bulk);
            for (var i = 0; i < files.Length; i++)
            {
                _attached[mail.MessageId + (i + 1)] = files[i].Content;
            }

            box.Add(mail);
            return mail;
        }
    }

    public IReadOnlyList<MailDraft> SentFrom(string address) => Sent.Where(s => s.Account.Address == address).Select(s => s.Mail).ToList();

    public Task<IReadOnlyList<string>> FoldersAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        return Task.FromResult<IReadOnlyList<string>>(["INBOX", "Archive", "Sent"]);
    }

    public Task<IReadOnlyList<MailSummary>> ListAsync(MailboxAccount account, string folder, bool unreadOnly, string? search, int count, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        IReadOnlyList<MailSummary> list = Box(account).Where(m => search is null || m.Subject.Contains(search, StringComparison.OrdinalIgnoreCase) || m.Text.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(m => m.Uid).Take(count).Select(m => new MailSummary(m.Uid, m.Date, m.From, m.To, m.Subject, false, false)).ToList();
        return Task.FromResult(list);
    }

    public Task<MailMessage?> ReadAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        return Task.FromResult(Box(account).FirstOrDefault(m => m.Uid == uid));
    }

    public Task<MailAttachments?> AttachmentsAsync(MailboxAccount account, string folder, uint uid, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        return Task.FromResult(Box(account).FirstOrDefault(m => m.Uid == uid) is { } mail
            ? new MailAttachments(mail.MessageId, mail.Attachments.Select(a => new MailAttachmentContent(a, new MemoryStream(_attached[mail.MessageId + a.Number]))).ToList())
            : null);
    }

    public Task SendAsync(MailboxAccount account, MailDraft mail, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        foreach (var file in mail.Files)
        {
            using var bytes = new MemoryStream();
            file.Content.CopyTo(bytes);
            SentFiles.Enqueue((account.Address, file.Name, file.MediaType, bytes.ToArray()));
        }

        Sent.Enqueue((account, mail));
        return Task.CompletedTask;
    }

    public Task<bool> MoveAsync(MailboxAccount account, string folder, uint uid, string target, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        Moved.Enqueue((account.Address, uid, target));
        return Task.FromResult(Box(account).Any(m => m.Uid == uid));
    }

    public Task<MailPoll> PollAsync(MailboxAccount account, string folder, string? cursor, int max, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        var mails = Box(account);
        var (validity, last) = MailboxClient.ParseCursor(cursor);
        if (validity != 1)
        {
            return Task.FromResult(new MailPoll($"1:{mails.Select(m => m.Uid).DefaultIfEmpty(0u).Max()}", []));
        }

        var newer = mails.Where(m => m.Uid > last).OrderBy(m => m.Uid).Take(max).ToList();
        return Task.FromResult(new MailPoll($"1:{(newer.Count > 0 ? newer[^1].Uid : last)}", newer));
    }

    public Task<string> TestAsync(MailboxAccount account, TimeSpan timeout, CancellationToken ct)
    {
        Check(account);
        return Task.FromResult($"IMAP: signed in to {account.ImapHost}, the inbox has {Box(account).Count} mails. SMTP: signed in to {account.SmtpHost}.");
    }

    private List<MailMessage> Box(MailboxAccount account)
    {
        var box = _boxes.GetOrAdd(account.Address, _ => []);
        lock (box)
        {
            return [.. box];
        }
    }

    private static void Check(MailboxAccount account)
    {
        if (account.Password == "wrong")
        {
            throw new MailKit.Security.AuthenticationException("bad password");
        }
    }
}

/// <summary>Meta's Cloud API of the tests: it keeps what was sent; a number that starts with 999 is refused (outside the 24 hours).</summary>
public sealed class FakeWhatsApp : IWhatsAppClient
{
    public static readonly FakeWhatsApp Instance = new();

    public ConcurrentQueue<(WhatsAppAccount Account, string To, string Text)> Sent { get; } = new();

    public ConcurrentQueue<string> Read { get; } = new();

    public ConcurrentQueue<(string To, string Name, string MediaType, bool Picture, string? Caption, long Size)> SentFiles { get; } = new();

    /// <summary>What Meta keeps by its id; any other id is gone.</summary>
    public ConcurrentDictionary<string, byte[]> Media { get; } = new();

    public Task<WhatsAppResult> SendTextAsync(WhatsAppAccount account, string to, string text, TimeSpan timeout, CancellationToken ct)
    {
        if (to.StartsWith("999", StringComparison.Ordinal))
        {
            return Task.FromResult(new WhatsAppResult(false, null, "WhatsApp answered HTTP 400: Re-engagement message", 400));
        }

        Sent.Enqueue((account, to, text));
        return Task.FromResult(new WhatsAppResult(true, "wamid.sent" + Sent.Count, null, 200));
    }

    public Task<WhatsAppResult> SendFileAsync(WhatsAppAccount account, string to, WhatsAppFile file, string? caption, TimeSpan timeout, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        file.Content.CopyTo(bytes);
        SentFiles.Enqueue((to, file.Name, file.MediaType, file.Picture, caption, bytes.Length));
        return Task.FromResult(new WhatsAppResult(true, "wamid.file" + SentFiles.Count, null, 200));
    }

    public Task<WhatsAppDownload> DownloadAsync(WhatsAppAccount account, string mediaId, long maxBytes, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(Media.TryGetValue(mediaId, out var bytes) ? new WhatsAppDownload(bytes) : new WhatsAppDownload(null, "WhatsApp answered HTTP 404."));

    public Task<WhatsAppResult> DescribeAsync(WhatsAppAccount account, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(account.AccessToken == "wrong"
            ? new WhatsAppResult(false, null, "WhatsApp answered HTTP 401: Invalid OAuth access token.", 401)
            : new WhatsAppResult(true, "Test Shop +49 170 0000000", null, 200));

    public Task MarkReadAsync(WhatsAppAccount account, string messageId, TimeSpan timeout, CancellationToken ct)
    {
        Read.Enqueue(messageId);
        return Task.CompletedTask;
    }
}

/// <summary>The web of the tests: a page's text says its address, a search its words. The policy is checked as the real reader does (before any request).</summary>
public sealed class FakeWeb : IWebReader
{
    public static readonly FakeWeb Instance = new();

    public ConcurrentQueue<string> Fetched { get; } = new();

    /// <summary>Addresses that are files instead of pages.</summary>
    public ConcurrentDictionary<string, WebFile> Files { get; } = new();

    public Task<WebPage> FetchAsync(Uri url, WebPolicy policy, TimeSpan timeout, CancellationToken ct)
    {
        if (WebGuard.Check(url, policy) is { } refused)
        {
            throw new WebRefusedException(refused);
        }

        Fetched.Enqueue(url.ToString());
        if (Files.TryGetValue(url.ToString(), out var file))
        {
            return Task.FromResult(new WebPage(200, url, file.MediaType, new PageText(file.Name, string.Empty, []), false) { File = file });
        }

        var page = HtmlText.Extract($"<html><head><title>Page {url.Host}</title></head><body><h1>Hello</h1><p>The page at {url}.</p><a href=\"/next\">Next</a></body></html>", url);
        return Task.FromResult(new WebPage(200, url, "text/html", page, false));
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(Uri searx, string query, int count, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SearchHit>>([new SearchHit("A hit for " + query, "https://example.org/" + Uri.EscapeDataString(query), "Snippet")]);
}

/// <summary>The browser of the tests: one page per session key, a button [1] and a field [2]; a click says so on the page. Addresses are checked by the policy.</summary>
public sealed class FakeBrowser : IBrowserDriver
{
    public static readonly FakeBrowser Instance = new();

    private readonly ConcurrentDictionary<BrowserSessionKey, (string Url, List<string> Done)> _pages = new();

    public Task<BrowserView> OpenAsync(BrowserSessionKey key, BrowserTarget target, Uri url, TimeSpan timeout, CancellationToken ct)
    {
        if (WebGuard.Check(url, target.Policy) is { } refused)
        {
            throw new BrowserRefusedException(refused);
        }

        _pages[key] = (url.ToString(), []);
        return Task.FromResult(View(key));
    }

    public Task<BrowserView> ReadAsync(BrowserSessionKey key, BrowserTarget target, TimeSpan timeout, CancellationToken ct) => Task.FromResult(View(key));

    public Task<BrowserShot> ScreenshotAsync(BrowserSessionKey key, BrowserTarget target, bool fullPage, TimeSpan timeout, CancellationToken ct)
        => Task.FromResult(new BrowserShot("Fake page", View(key).Url, SampleFiles.Picture(64, fullPage ? 400 : 40), fullPage));

    public Task<BrowserView> ClickAsync(BrowserSessionKey key, BrowserTarget target, int reference, TimeSpan timeout, CancellationToken ct)
    {
        View(key);
        _pages[key].Done.Add($"clicked [{reference}]");
        return Task.FromResult(View(key));
    }

    public Task<BrowserView> TypeAsync(BrowserSessionKey key, BrowserTarget target, int reference, string text, bool submit, TimeSpan timeout, CancellationToken ct)
    {
        View(key);
        _pages[key].Done.Add($"typed '{text}' into [{reference}]{(submit ? " and sent" : string.Empty)}");
        return Task.FromResult(View(key));
    }

    public Task<string> TestAsync(BrowserTarget target, TimeSpan timeout, CancellationToken ct) => Task.FromResult("HeadlessChrome/131.0");

    private BrowserView View(BrowserSessionKey key)
    {
        if (!_pages.TryGetValue(key, out var page))
        {
            throw new BrowserRefusedException("No page is open in this conversation: open one with browser_open first.");
        }

        return new BrowserView("Fake page", page.Url, "Text of " + page.Url + (page.Done.Count > 0 ? "\n" + string.Join('\n', page.Done) : string.Empty),
            [new BrowserElement(1, "button", "Send", null), new BrowserElement(2, "input text", "Search", null)]);
    }
}
