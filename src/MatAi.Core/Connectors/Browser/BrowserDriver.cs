using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MatAi.Core.Connectors.Web;
using Microsoft.Extensions.Logging;
using PuppeteerSharp;

namespace MatAi.Core.Connectors.Browser;

/// <summary>A headless Chrome: its DevTools address (<c>http://chrome:9222</c>, or <c>ws://…</c> of browserless), its token, and where it may go.</summary>
public sealed record BrowserTarget(string Endpoint, string? Token, WebPolicy Policy);

/// <summary>Whose page it is: one page per connector, agent and conversation, so the steps of a turn work on the same page.</summary>
public sealed record BrowserSessionKey(long CredentialId, long AgentId, long? ConversationId);

/// <summary>Something on a page the agent can use: its number, what it is (link, button, input …) and its words.</summary>
public sealed record BrowserElement(int Ref, string Kind, string Label, string? Href);

/// <summary>A page as the agent sees it: its title, its address, its visible text and what it can click or type into.</summary>
public sealed record BrowserView(string Title, string Url, string Text, IReadOnlyList<BrowserElement> Elements, int? Status = null)
{
    public string Render(int limit)
    {
        var text = new StringBuilder();
        text.Append("Title: ").Append(Title.Length > 0 ? Title : "(none)").Append('\n').Append("Address: ").Append(Url).Append('\n');
        if (Status is >= 400)
        {
            text.Append("HTTP ").Append(Status).Append('\n');
        }

        text.Append('\n').Append(Text.Trim());
        if (Elements.Count > 0)
        {
            text.Append("\n\nWhat you can use (browser_click or browser_type with its ref):\n");
            foreach (var e in Elements)
            {
                text.Append('[').Append(e.Ref).Append("] ").Append(e.Kind);
                if (e.Label.Length > 0)
                {
                    text.Append(" \"").Append(e.Label).Append('"');
                }

                if (e.Href is { Length: > 0 } href)
                {
                    text.Append(" → ").Append(href);
                }

                text.Append('\n');
            }
        }

        var result = text.ToString();
        return result.Length <= limit ? result : result[..limit];
    }
}

/// <summary>A picture of a page (PNG); <see cref="Cut"/>: the page is higher than the picture may be.</summary>
public sealed record BrowserShot(string Title, string Url, byte[] Png, bool Cut = false);

/// <summary>The browser of the browser tools (a fake in the tests).</summary>
public interface IBrowserDriver
{
    Task<BrowserView> OpenAsync(BrowserSessionKey key, BrowserTarget target, Uri url, TimeSpan timeout, CancellationToken ct);

    /// <summary>The page as it is now (after a click, or after waiting).</summary>
    Task<BrowserView> ReadAsync(BrowserSessionKey key, BrowserTarget target, TimeSpan timeout, CancellationToken ct);

    /// <summary>A picture of the open page: what the window shows, or the whole page up to <see cref="CdpBrowserDriver.MaxShotHeight"/>.</summary>
    Task<BrowserShot> ScreenshotAsync(BrowserSessionKey key, BrowserTarget target, bool fullPage, TimeSpan timeout, CancellationToken ct);

    Task<BrowserView> ClickAsync(BrowserSessionKey key, BrowserTarget target, int reference, TimeSpan timeout, CancellationToken ct);

    Task<BrowserView> TypeAsync(BrowserSessionKey key, BrowserTarget target, int reference, string text, bool submit, TimeSpan timeout, CancellationToken ct);

    /// <summary>Connects and says which browser answered.</summary>
    Task<string> TestAsync(BrowserTarget target, TimeSpan timeout, CancellationToken ct);
}

/// <summary>The browser tools refused something (the address, a ref that is not on the page): the model reads the reason.</summary>
public sealed class BrowserRefusedException(string message) : Exception(message);

/// <summary>
/// Chrome over the DevTools protocol (PuppeteerSharp, no browser in MatAi's image: it connects to one). Each session is an incognito context with one page, kept
/// ten minutes after its last use (at most <see cref="MaxSessions"/>). Every navigation of the page is checked like the web tools (<see cref="WebGuard"/>, and the
/// address the name resolves to), so a page cannot lead the browser into the local network unless the connector allows it, nor show pictures or frames of it.
/// </summary>
public sealed class CdpBrowserDriver : IBrowserDriver, IAsyncDisposable
{
    public const int MaxSessions = 8;
    public static readonly TimeSpan IdleTime = TimeSpan.FromMinutes(10);

    /// <summary>The highest picture of a whole page, in pixels: a model gets it at most 2048 high, so a longer one could not be read.</summary>
    public const int MaxShotHeight = 4000;

    private const int MaxText = 60_000;
    private const int MaxElements = 150;

    // Marks what can be used with numbers and lists it; the page's own scripts never see MatAi.
    private const string TagScript = """
        () => {
          document.querySelectorAll('[data-matai-ref]').forEach(e => e.removeAttribute('data-matai-ref'));
          const out = [];
          let n = 0;
          for (const e of document.querySelectorAll('a[href], button, input:not([type=hidden]), textarea, select, summary, [role=button], [role=link], [role=checkbox], [role=tab], [contenteditable=true]')) {
            const r = e.getBoundingClientRect();
            const st = getComputedStyle(e);
            if (r.width === 0 || r.height === 0 || st.visibility === 'hidden' || st.display === 'none' || e.disabled) continue;
            n++;
            e.setAttribute('data-matai-ref', String(n));
            const tag = e.tagName.toLowerCase();
            const kind = tag === 'a' ? 'link' : tag === 'input' ? 'input ' + (e.type || 'text') : (e.getAttribute('role') || tag);
            const label = (e.getAttribute('aria-label') || (tag === 'input' || tag === 'textarea' ? (e.labels && e.labels[0] ? e.labels[0].innerText : '') || e.placeholder || e.name : e.innerText) || e.value || e.title || '')
              .replace(/\s+/g, ' ').trim().slice(0, 100);
            out.push({ n, kind, label, href: tag === 'a' ? e.href : '' });
            if (n >= 150) break;
          }
          return { title: document.title || '', url: location.href, text: (document.body ? document.body.innerText : '').slice(0, 60000), elements: out };
        }
        """;

    private readonly ConcurrentDictionary<BrowserSessionKey, Session> _sessions = new();
    private readonly ILogger<CdpBrowserDriver> _logger;

    public CdpBrowserDriver(ILogger<CdpBrowserDriver> logger) => _logger = logger;

    public async Task<BrowserView> OpenAsync(BrowserSessionKey key, BrowserTarget target, Uri url, TimeSpan timeout, CancellationToken ct)
    {
        if (WebGuard.Check(url, target.Policy) is { } refused)
        {
            throw new BrowserRefusedException(refused);
        }

        var session = await SessionAsync(key, target, timeout, ct);
        await session.Lock.WaitAsync(ct);
        try
        {
            var response = await session.Page.GoToAsync(url.ToString(), new NavigationOptions
            {
                Timeout = (int)timeout.TotalMilliseconds,
                WaitUntil = [WaitUntilNavigation.Load],
            });
            await SettleAsync(session.Page);
            if (session.Refused is { } onward)
            {
                // The page sent the browser on to where the connector forbids (a script, a meta refresh).
                throw new BrowserRefusedException(onward);
            }

            return await ViewAsync(session.Page, response is null ? null : (int)response.Status);
        }
        catch (NavigationException ex)
        {
            throw new BrowserRefusedException(session.Refused ?? "The page did not open: " + ex.Message);
        }
        finally
        {
            session.Refused = null;
            session.Lock.Release();
        }
    }

    public async Task<BrowserView> ReadAsync(BrowserSessionKey key, BrowserTarget target, TimeSpan timeout, CancellationToken ct)
    {
        var session = Existing(key);
        await session.Lock.WaitAsync(ct);
        try
        {
            await SettleAsync(session.Page);
            if (session.Refused is { } refused)
            {
                // The page itself tried to go somewhere the connector forbids (a script, a meta refresh): the agent hears why it did not get there.
                throw new BrowserRefusedException(refused);
            }

            return await ViewAsync(session.Page);
        }
        finally
        {
            session.Refused = null;
            session.Lock.Release();
        }
    }

    public async Task<BrowserShot> ScreenshotAsync(BrowserSessionKey key, BrowserTarget target, bool fullPage, TimeSpan timeout, CancellationToken ct)
    {
        var session = Existing(key);
        await session.Lock.WaitAsync(ct);
        try
        {
            await SettleAsync(session.Page);
            if (session.Refused is { } refused)
            {
                throw new BrowserRefusedException(refused);
            }

            var options = new ScreenshotOptions { Type = ScreenshotType.Png };
            var cut = false;
            if (fullPage)
            {
                var height = await session.Page.EvaluateExpressionAsync<double>("Math.max(document.documentElement.scrollHeight, document.body ? document.body.scrollHeight : 0, innerHeight)");
                var width = await session.Page.EvaluateExpressionAsync<double>("innerWidth");
                cut = height > MaxShotHeight;
                options.Clip = new PuppeteerSharp.Media.Clip { X = 0, Y = 0, Width = (decimal)width, Height = (decimal)Math.Min(height, MaxShotHeight) };
                options.CaptureBeyondViewport = true;
            }

            var png = await session.Page.ScreenshotDataAsync(options);
            return new BrowserShot(await session.Page.GetTitleAsync(), session.Page.Url, png, cut);
        }
        finally
        {
            session.Refused = null;
            session.Lock.Release();
        }
    }

    public async Task<BrowserView> ClickAsync(BrowserSessionKey key, BrowserTarget target, int reference, TimeSpan timeout, CancellationToken ct)
    {
        var session = Existing(key);
        await session.Lock.WaitAsync(ct);
        try
        {
            var element = await ElementAsync(session.Page, reference);
            await element.ClickAsync();
            await SettleAsync(session.Page);
            if (session.Refused is { } refused)
            {
                throw new BrowserRefusedException(refused);
            }

            return await ViewAsync(session.Page);
        }
        finally
        {
            session.Refused = null;
            session.Lock.Release();
        }
    }

    public async Task<BrowserView> TypeAsync(BrowserSessionKey key, BrowserTarget target, int reference, string text, bool submit, TimeSpan timeout, CancellationToken ct)
    {
        var session = Existing(key);
        await session.Lock.WaitAsync(ct);
        try
        {
            var element = await ElementAsync(session.Page, reference);
            await element.ClickAsync(new PuppeteerSharp.Input.ClickOptions { Count = 3 });
            await element.EvaluateFunctionAsync("e => { if ('value' in e) { e.value = ''; e.dispatchEvent(new Event('input', { bubbles: true })); } }");
            await element.TypeAsync(text, new PuppeteerSharp.Input.TypeOptions { Delay = 5 });
            if (submit)
            {
                await element.PressAsync("Enter");
            }

            await SettleAsync(session.Page);
            if (session.Refused is { } refused)
            {
                throw new BrowserRefusedException(refused);
            }

            return await ViewAsync(session.Page);
        }
        finally
        {
            session.Refused = null;
            session.Lock.Release();
        }
    }

    public async Task<string> TestAsync(BrowserTarget target, TimeSpan timeout, CancellationToken ct)
    {
        var browser = await ConnectAsync(target, timeout, ct);
        try
        {
            return await browser.GetVersionAsync();
        }
        finally
        {
            browser.Disconnect();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in _sessions.Keys.ToList())
        {
            await CloseAsync(key);
        }
    }

    private Session Existing(BrowserSessionKey key)
    {
        if (!_sessions.TryGetValue(key, out var session) || session.Page.IsClosed)
        {
            throw new BrowserRefusedException("No page is open in this conversation: open one with browser_open first.");
        }

        session.LastUsedUtc = DateTime.UtcNow;
        return session;
    }

    private async Task<Session> SessionAsync(BrowserSessionKey key, BrowserTarget target, TimeSpan timeout, CancellationToken ct)
    {
        await SweepAsync();
        if (_sessions.TryGetValue(key, out var existing) && !existing.Page.IsClosed && existing.Browser.IsConnected)
        {
            existing.LastUsedUtc = DateTime.UtcNow;
            return existing;
        }

        await CloseAsync(key);
        while (_sessions.Count >= MaxSessions && _sessions.OrderBy(s => s.Value.LastUsedUtc).Select(s => s.Key).FirstOrDefault() is { } oldest)
        {
            await CloseAsync(oldest);
        }

        var browser = await ConnectAsync(target, timeout, ct);
        var context = await browser.CreateBrowserContextAsync();
        var page = await context.NewPageAsync();
        await page.SetViewportAsync(new ViewPortOptions { Width = 1280, Height = 900 });
        page.DefaultNavigationTimeout = (int)timeout.TotalMilliseconds;
        page.DefaultTimeout = (int)timeout.TotalMilliseconds;
        var session = new Session(browser, context, page) { LastUsedUtc = DateTime.UtcNow };
        await page.SetRequestInterceptionAsync(true);
        page.Request += async (_, e) => await GuardAsync(session, target.Policy, e.Request);
        page.Popup += async (_, e) => await e.PopupPage.CloseAsync();
        _sessions[key] = session;
        return session;
    }

    /// <summary>
    /// Lets a request go unless it leads where the connector may not go (the address, and what its name resolves to). What a page embeds is checked too, because a
    /// screenshot shows it: a picture of the router in a public page would otherwise reach the model. Only the list of allowed sites is about the pages alone (a page
    /// gets its scripts and pictures from other hosts); what is refused there is simply missing.
    /// </summary>
    private async Task GuardAsync(Session session, WebPolicy policy, IRequest request)
    {
        try
        {
            if (Uri.TryCreate(request.Url, UriKind.Absolute, out var url) && url.Scheme is not ("data" or "about" or "blob"))
            {
                var refused = WebGuard.Check(url, request.IsNavigationRequest ? policy : policy with { AllowedHosts = [] });
                if (refused is null && !policy.AllowLocal)
                {
                    var addresses = IPAddress.TryParse(url.Host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(url.Host);
                    if (addresses.Length == 0 || addresses.Any(a => !WebGuard.IsPublic(a)))
                    {
                        refused = $"{url.Host} resolves to an address of the local network, which this connector may not reach.";
                    }
                }

                if (refused is not null)
                {
                    if (request.IsNavigationRequest)
                    {
                        session.Refused = refused;
                    }

                    await request.AbortAsync(RequestAbortErrorCode.BlockedByClient);
                    return;
                }
            }

            await request.ContinueAsync();
        }
        catch (Exception ex)
        {
            // The page went away meanwhile, or the name did not resolve: the request ends, the tool says what happened.
            _logger.LogDebug(ex, "A request of the browser could not be decided");
            try
            {
                await request.AbortAsync();
            }
            catch (Exception)
            {
                // Already handled or gone.
            }
        }
    }

    private static async Task<IBrowser> ConnectAsync(BrowserTarget target, TimeSpan timeout, CancellationToken ct)
    {
        var endpoint = new Uri(target.Endpoint);
        var options = new ConnectOptions { ProtocolTimeout = (int)Math.Max(timeout.TotalMilliseconds, 30_000), DefaultViewport = null };
        if (endpoint.Scheme is "ws" or "wss")
        {
            var builder = new UriBuilder(endpoint);
            if (!string.IsNullOrEmpty(target.Token))
            {
                builder.Query = (builder.Query.TrimStart('?') is { Length: > 0 } q ? q + "&" : string.Empty) + "token=" + Uri.EscapeDataString(target.Token);
            }

            options.BrowserWSEndpoint = builder.Uri.ToString();
        }
        else
        {
            // Chrome answers its /json/version only to a Host that is an address or localhost: the name is resolved here.
            var host = endpoint.Host;
            if (!IPAddress.TryParse(host.Trim('[', ']'), out _) && host != "localhost")
            {
                var address = (await Dns.GetHostAddressesAsync(host, ct)).OrderBy(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 0 : 1).First();
                host = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
            }

            options.BrowserURL = new UriBuilder(endpoint) { Host = host }.Uri.ToString().TrimEnd('/');
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return await Puppeteer.ConnectAsync(options).WaitAsync(cts.Token);
    }

    private static async Task<IElementHandle> ElementAsync(IPage page, int reference)
    {
        var element = await page.QuerySelectorAsync($"[data-matai-ref=\"{reference}\"]");
        return element ?? throw new BrowserRefusedException($"There is no [{reference}] on the page now: read it again with browser_read.");
    }

    /// <summary>Waits a moment for what a step started: a navigation, the network calming down.</summary>
    private static async Task SettleAsync(IPage page)
    {
        try
        {
            await page.WaitForNetworkIdleAsync(new WaitForNetworkIdleOptions { IdleTime = 500, Timeout = 5000 });
        }
        catch (Exception ex) when (ex is TimeoutException or PuppeteerException)
        {
            // A page that keeps loading (a live feed): what is there is read.
        }
    }

    private static async Task<BrowserView> ViewAsync(IPage page, int? status = null)
    {
        var data = await page.EvaluateFunctionAsync<PageData>(TagScript);
        return new BrowserView(
            data.Title ?? string.Empty,
            data.Url ?? page.Url,
            (data.Text ?? string.Empty).Length > MaxText ? data.Text![..MaxText] : data.Text ?? string.Empty,
            (data.Elements ?? []).Take(MaxElements).Select(e => new BrowserElement(e.N, e.Kind ?? "element", e.Label ?? string.Empty, string.IsNullOrEmpty(e.Href) ? null : e.Href)).ToList(),
            status);
    }

    private async Task SweepAsync()
    {
        var now = DateTime.UtcNow;
        foreach (var (key, session) in _sessions.ToList())
        {
            if (now - session.LastUsedUtc > IdleTime || !session.Browser.IsConnected)
            {
                await CloseAsync(key);
            }
        }
    }

    private async Task CloseAsync(BrowserSessionKey key)
    {
        if (!_sessions.TryRemove(key, out var session))
        {
            return;
        }

        try
        {
            await session.Context.CloseAsync();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "A browser context did not close");
        }

        session.Browser.Disconnect();
    }

    private sealed class Session(IBrowser browser, IBrowserContext context, IPage page)
    {
        public IBrowser Browser { get; } = browser;

        public IBrowserContext Context { get; } = context;

        public IPage Page { get; } = page;

        public SemaphoreSlim Lock { get; } = new(1, 1);

        public DateTime LastUsedUtc { get; set; }

        /// <summary>Why the guard stopped the last navigation (the tool reports it).</summary>
        public string? Refused { get; set; }
    }

    private sealed class PageData
    {
        public string? Title { get; set; }

        public string? Url { get; set; }

        public string? Text { get; set; }

        public List<ElementData>? Elements { get; set; }
    }

    private sealed class ElementData
    {
        public int N { get; set; }

        public string? Kind { get; set; }

        public string? Label { get; set; }

        public string? Href { get; set; }
    }
}
