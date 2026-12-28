using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using static MatAi.Core.Connectors.ConnectorTools;

namespace MatAi.Core.Connectors.Browser;

/// <summary>
/// A headless Chrome the agent uses like a person: <c>browser_open</c> and <c>browser_read</c> read a page (also one that needs JavaScript) with its text and the
/// numbered things on it; <c>browser_click</c> and <c>browser_type</c> act on the page and wait for a person unless the agent's list allows them. The page stays
/// <c>browser_screenshot</c> takes a picture of it. The page stays
/// open for the conversation (ten minutes after its last step). Where the browser may go is the connector's, as for the web tools.
/// </summary>
public sealed class BrowserConnector : IConnector
{
    public const string Open = "browser_open";
    public const string ReadPage = "browser_read";
    public const string Click = "browser_click";
    public const string Type = "browser_type";
    public const string Screenshot = "browser_screenshot";
    private const string Arg = "browser";

    private readonly IBrowserDriver _driver;

    public BrowserConnector(IBrowserDriver driver) => _driver = driver;

    public CredentialKind Kind => CredentialKind.Browser;

    public string Label => "Browser";

    public string Summary => "Browser: a headless Chrome to open, read and use pages (also with JavaScript)";

    public IReadOnlyList<string> Tools { get; } = [Open, ReadPage, Screenshot, Click, Type];

    public IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new("endpoint", "DevTools address", ConnectorFieldType.Url)
        {
            Required = true, Mono = true, Placeholder = "http://chrome:9222",
            Hint = "A headless Chrome: http://<host>:9222 of a Chrome started with --remote-debugging-port, or ws://<host>:3000 of browserless.",
        },
        new("token", "Token", ConnectorFieldType.Secret) { SecretSlot = 1, Hint = "Only for browserless (its TOKEN). Encrypted, never shown again." },
        new("allowLocal", "May reach the local network", ConnectorFieldType.Check)
        {
            Hint = "Off: only public sites. On: also your router, your NAS and your other apps.",
        },
        new("allowedSites", "Only these sites", ConnectorFieldType.Lines) { Hint = "One per line: example.com or *.example.com. Empty: every site.", Mono = true, MaxLength = 2000 },
        new("blockedSites", "Never these sites", ConnectorFieldType.Lines) { Hint = "One per line, as above.", Mono = true, MaxLength = 2000 },
    ];

    public void Validate(ConnectorSettings settings, SecretState secrets, Credential? current, List<(string Field, string Message)> errors)
    {
        if (!Uri.TryCreate(settings["endpoint"], UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https" or "ws" or "wss") || !string.IsNullOrEmpty(url.UserInfo))
        {
            errors.Add(("endpoint", "Enter the address with http:// or ws:// (no user name)."));
        }

        foreach (var key in new[] { "allowedSites", "blockedSites" })
        {
            if (settings.Lines(key).FirstOrDefault(l => l.Contains(' ') || l.Contains('/') && !l.Contains("://", StringComparison.Ordinal)) is { } bad)
            {
                errors.Add((key, $"'{bad}' is not a site: write example.com or *.example.com."));
            }
        }
    }

    public string TargetOf(Credential credential)
    {
        var s = ConnectorSettings.Of(credential);
        return s.Get("endpoint", "?") + (s.Bool("allowLocal") ? " (also the local network)" : string.Empty);
    }

    public static BrowserTarget TargetFor(UnlockedCredential credential)
    {
        var s = ConnectorSettings.Of(credential.Credential);
        return new BrowserTarget(s.Get("endpoint", string.Empty), credential.Secret, new WebPolicy(s.Bool("allowLocal"), s.Lines("allowedSites"), s.Lines("blockedSites")));
    }

    public IEnumerable<ToolOffer> Offer(IReadOnlyList<Credential> granted)
    {
        var browsers = ConnectorTools.List(granted, TargetOf);
        var which = Connection(granted, "The browser.");
        yield return Make(Open, $"Open a page in a real browser (it runs JavaScript) and get its visible text and the numbered links, buttons and fields on it. Browsers: {browsers}. The page stays open for the next steps.",
            new JsonObject { [Arg] = which.DeepClone(), ["url"] = String("The full address, https://…") }, "url");
        yield return Make(ReadPage, "Read the open page again as it is now (after a click, or when it loaded more).", new JsonObject { [Arg] = which.DeepClone() });
        yield return Make(Screenshot, "Take a picture of the open page as it looks now; it becomes a file of this conversation.",
            new JsonObject { [Arg] = which.DeepClone(), ["full_page"] = Boolean($"The whole page (at most {CdpBrowserDriver.MaxShotHeight:N0} pixels high), not only the part in the window.") }) with { NeedsFiles = true };
        yield return Make(Click, "Click a link, button or other element of the open page by its ref number; then you get the page as it is after the click. Waits for a person unless allowed.",
            new JsonObject { [Arg] = which.DeepClone(), ["ref"] = Integer("The number in [ ] from the last view of the page.") }, "ref");
        yield return Make(Type, "Type text into a field of the open page by its ref number (what is in it is replaced), and press Enter if submit is true. Waits for a person unless allowed.",
            new JsonObject
            {
                [Arg] = which.DeepClone(),
                ["ref"] = Integer("The number of the field."),
                ["text"] = String("What to type."),
                ["submit"] = Boolean("Press Enter afterwards (to send a search or a form)."),
            }, "ref", "text");
    }

    private ToolOffer Make(string name, string description, JsonObject properties, params string[] required)
        => new(name, name, Function(name, description, properties, [Arg, .. required]), Kind: Kind, CredentialArg: Arg);

    public ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args)
    {
        var target = TargetOf(credential);
        switch (tool)
        {
            case Open:
                var raw = Text(args, "url").Trim();
                Uri.TryCreate(raw, UriKind.Absolute, out var url);
                var s = ConnectorSettings.Of(credential);
                if (WebGuard.Check(url, new WebPolicy(s.Bool("allowLocal"), s.Lines("allowedSites"), s.Lines("blockedSites"))) is { } refused)
                {
                    return new ConnectorPlan(ToolDecision.Refuse(refused), Cut(raw, 8000), target);
                }

                return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read, url!.ToString()), Cut(url.ToString(), 8000), url.ToString());
            case ReadPage:
                return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read), "the open page", target);
            case Screenshot:
                return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read), Bool(args, "full_page") ? "the whole open page" : "the open page", target);
        }

        if (Int(args, "ref") is not { } reference || reference < 1)
        {
            return new ConnectorPlan(ToolDecision.Refuse("Name the element by its ref number from the last view of the page."), tool, target);
        }

        if (tool == Click)
        {
            return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Change, reference.ToString(System.Globalization.CultureInfo.InvariantCulture)), $"[{reference}]", target);
        }

        var text = Text(args, "text");
        var input = $"[{reference}] ← {text}{(Bool(args, "submit") ? " ⏎" : string.Empty)}";
        return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Change, reference.ToString(System.Globalization.CultureInfo.InvariantCulture)), Cut(input, 8000), target);
    }

    public async Task<ToolOutcome> RunAsync(string tool, UnlockedCredential credential, JsonObject args, ToolContext context, CancellationToken ct)
    {
        var key = new BrowserSessionKey(credential.Credential.Id, context.AgentId, context.ConversationId);
        var target = TargetFor(credential);
        try
        {
            if (tool == Screenshot)
            {
                return await ScreenshotAsync(await _driver.ScreenshotAsync(key, target, Bool(args, "full_page"), context.Timeout, ct), context, ct);
            }

            var view = tool switch
            {
                Open => await _driver.OpenAsync(key, target, new Uri(Text(args, "url").Trim()), context.Timeout, ct),
                ReadPage => await _driver.ReadAsync(key, target, context.Timeout, ct),
                Click => await _driver.ClickAsync(key, target, Int(args, "ref") ?? 0, context.Timeout, ct),
                Type => await _driver.TypeAsync(key, target, Int(args, "ref") ?? 0, Text(args, "text"), Bool(args, "submit"), context.Timeout, ct),
                _ => throw new BrowserRefusedException("Unknown tool."),
            };
            var rendered = view.Render(context.Limit);
            return new ToolOutcome(ToolRunStatus.Done, rendered, view.Status, rendered.Length >= context.Limit);
        }
        catch (BrowserRefusedException ex)
        {
            return new ToolOutcome(ToolRunStatus.Refused, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, "The browser did not finish in time.");
        }
        catch (Exception ex) when (ex is PuppeteerSharp.PuppeteerException or HttpRequestException or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException or TimeoutException)
        {
            return ToolOutcome.Failed("The browser: " + ex.Message);
        }
    }

    private static async Task<ToolOutcome> ScreenshotAsync(BrowserShot shot, ToolContext context, CancellationToken ct)
    {
        var site = Uri.TryCreate(shot.Url, UriKind.Absolute, out var url) && url.Host.Length > 0 ? url.Host : "page";
        var (file, error) = await context.Files.SaveAsync($"screenshot-{site}.png", shot.Png, ChatFileSource.Browser, "image/png", ct);
        return file is null
            ? ToolOutcome.Failed("The picture could not be kept. " + error)
            : new ToolOutcome(ToolRunStatus.Done, $"Title: {shot.Title}\nAddress: {shot.Url}\n{(shot.Cut ? "The page is longer; only its top is in the picture. " : string.Empty)}{ConnectorFiles.Seen(file, context.Vision)}")
            {
                Files = [file.Id],
            };
    }

    public async Task<ConnectorTest> TestAsync(UnlockedCredential credential, CancellationToken ct)
    {
        try
        {
            return new ConnectorTest(true, "The browser answered: " + await _driver.TestAsync(TargetFor(credential), TimeSpan.FromSeconds(15), ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new ConnectorTest(false, ex is OperationCanceledException ? "The browser did not answer in time." : "The browser did not answer: " + ex.Message);
        }
    }
}
