using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using static MatAi.Core.Connectors.ConnectorTools;

namespace MatAi.Core.Connectors.Web;

/// <summary>
/// The web: <c>web_fetch</c> reads a page as text (headings, lists, numbered links), <c>web_search</c> searches through a SearXNG of one's own. Both only read; the
/// PDF, a picture or an office document becomes a file of the conversation, and its text begins the answer. The connector says where the agent may go (public sites only unless the local network is allowed, a list of sites, a list of blocked ones).
/// </summary>
public sealed class WebConnector : IConnector
{
    public const string Fetch = "web_fetch";
    public const string Search = "web_search";
    private const string Arg = "web";

    private readonly IWebReader _reader;

    public WebConnector(IWebReader reader) => _reader = reader;

    public CredentialKind Kind => CredentialKind.Web;

    public string Label => "Web";

    public string Summary => "Web: read pages as text, search with your SearXNG";

    public IReadOnlyList<string> Tools { get; } = [Fetch, Search];

    public IReadOnlyList<ConnectorField> Fields { get; } =
    [
        new("allowLocal", "May reach the local network", ConnectorFieldType.Check)
        {
            Hint = "Off: only public sites. On: also addresses such as 192.168.1.10 or nas.local, your router and your other apps.",
        },
        new("allowedSites", "Only these sites", ConnectorFieldType.Lines)
        {
            Hint = "One per line: example.com (with its sub-domains) or *.example.com. Empty: every site.", Mono = true, MaxLength = 2000, Placeholder = "wikipedia.org",
        },
        new("blockedSites", "Never these sites", ConnectorFieldType.Lines) { Hint = "One per line, as above.", Mono = true, MaxLength = 2000 },
        new("searxng", "Search (SearXNG)", ConnectorFieldType.Url)
        {
            Hint = "The address of your SearXNG for web_search; its settings.yml must allow JSON (search: formats: [html, json]). Empty: no search.",
            Mono = true, Placeholder = "http://searxng:8080",
        },
    ];

    public void Validate(ConnectorSettings settings, SecretState secrets, Credential? current, List<(string Field, string Message)> errors)
    {
        if (settings["searxng"] is { } searx && (!Uri.TryCreate(searx, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")))
        {
            errors.Add(("searxng", "Enter the address with http:// or https://."));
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
        var where = s.Lines("allowedSites") is { Count: > 0 } sites ? string.Join(", ", sites.Take(3)) + (sites.Count > 3 ? " …" : string.Empty)
            : s.Bool("allowLocal") ? "the web and the local network" : "the public web";
        return where + (s["searxng"] is { } searx ? " · search " + searx : string.Empty);
    }

    public static WebPolicy PolicyOf(Credential credential)
    {
        var s = ConnectorSettings.Of(credential);
        return new WebPolicy(s.Bool("allowLocal"), s.Lines("allowedSites"), s.Lines("blockedSites"));
    }

    public IEnumerable<ToolOffer> Offer(IReadOnlyList<Credential> granted)
    {
        var list = List(granted, TargetOf);
        yield return new ToolOffer(Fetch, Fetch, Function(Fetch,
            $"Read a web page as text: its title, its text with headings and lists, and its links numbered [n]. A PDF, a picture or an office document becomes a file of this conversation. Access: {list}. For a long page, read on with start.",
            new JsonObject
            {
                [Arg] = Connection(granted, "The web access to use."),
                ["url"] = String("The full address, https://…"),
                ["start"] = Integer("Optional: the character of the page's text to start at (to read on after a cut)."),
            },
            Arg, "url"), Kind: Kind, CredentialArg: Arg);

        var searching = granted.Where(c => ConnectorSettings.Of(c)["searxng"] is not null).ToList();
        if (searching.Count > 0)
        {
            yield return new ToolOffer(Search, Search, Function(Search,
                "Search the web and get the hits with their titles, addresses and snippets; then read a hit with web_fetch.",
                new JsonObject
                {
                    [Arg] = Connection(searching, "The web access to search with."),
                    ["query"] = String("What to search for."),
                    ["count"] = Integer("How many hits (1 to 20, default 8)."),
                },
                Arg, "query"), Kind: Kind, CredentialArg: Arg);
        }
    }

    public ConnectorPlan Plan(Agent agent, string tool, Credential credential, JsonObject args)
    {
        if (tool == Search)
        {
            var query = Text(args, "query").Trim();
            if (query.Length == 0)
            {
                return new ConnectorPlan(ToolDecision.Refuse("The search is empty."), query);
            }

            return ConnectorSettings.Of(credential)["searxng"] is { } searx
                ? new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read, query), Cut(query, 8000), searx)
                : new ConnectorPlan(ToolDecision.Refuse($"{credential.Name} has no search."), query);
        }

        var raw = Text(args, "url").Trim();
        Uri.TryCreate(raw, UriKind.Absolute, out var url);
        if (WebGuard.Check(url, PolicyOf(credential)) is { } refused)
        {
            return new ConnectorPlan(ToolDecision.Refuse(refused), Cut(raw, 8000));
        }

        return new ConnectorPlan(ToolRules.Connector(agent, tool, ToolEffect.Read, url!.ToString()), Cut(url.ToString(), 8000), url.ToString());
    }

    public async Task<ToolOutcome> RunAsync(string tool, UnlockedCredential credential, JsonObject args, ToolContext context, CancellationToken ct)
    {
        try
        {
            if (tool == Search)
            {
                var searx = new Uri(ConnectorSettings.Of(credential.Credential)["searxng"]!.TrimEnd('/') + "/");
                var hits = await _reader.SearchAsync(searx, Text(args, "query").Trim(), Math.Clamp(Int(args, "count") ?? 8, 1, 20), context.Timeout, ct);
                if (hits.Count == 0)
                {
                    return new ToolOutcome(ToolRunStatus.Done, "No hits.");
                }

                var text = new StringBuilder();
                var n = 0;
                foreach (var hit in hits)
                {
                    text.Append(++n).Append(". ").Append(hit.Title.Length > 0 ? hit.Title : hit.Url).Append('\n').Append("   ").Append(hit.Url).Append('\n');
                    if (hit.Snippet.Length > 0)
                    {
                        text.Append("   ").Append(Cut(hit.Snippet, 400)).Append('\n');
                    }
                }

                return Capped(text.ToString(), context.Limit, 200);
            }

            var page = await _reader.FetchAsync(new Uri(Text(args, "url").Trim()), PolicyOf(credential.Credential), context.Timeout, ct);
            var start = Math.Max(0, Int(args, "start") ?? 0);
            if (page.File is { } file)
            {
                return await FileAsync(page, file, start, context, ct);
            }

            var body = page.Page with { Text = start > 0 ? (start < page.Page.Text.Length ? "…" + page.Page.Text[start..] : "(the text ends before this point)") : page.Page.Text };
            var rendered = body.Render(page.Url.ToString(), context.Limit);
            var cut = rendered.Length >= context.Limit || page.Truncated;
            return new ToolOutcome(ToolRunStatus.Done, (page.Status >= 400 ? $"HTTP {page.Status}\n" : string.Empty) + rendered, page.Status, cut);
        }
        catch (WebRefusedException ex)
        {
            return new ToolOutcome(ToolRunStatus.Refused, ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ToolOutcome(ToolRunStatus.TimedOut, "The page did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            return ToolOutcome.Failed(ex.Message);
        }
    }

    /// <summary>The address was a file: it joins the conversation (once, also when it is read on), a text begins at once, a picture follows the result.</summary>
    private static async Task<ToolOutcome> FileAsync(WebPage page, WebFile found, int start, ToolContext context, CancellationToken ct)
    {
        using var content = new MemoryStream(found.Content, writable: false);
        var (file, error) = await ConnectorFiles.OnceAsync(context.Files, found.Name, content, ChatFileSource.Web, found.MediaType, ct);
        if (file is null)
        {
            return new ToolOutcome(ToolRunStatus.Failed, $"{page.Url} is a file ({found.MediaType}). {error}", page.Status);
        }

        var text = new StringBuilder("File: ").Append(file.Name).Append("\nAddress: ").Append(page.Url).Append('\n');
        if (file.Kind == ChatFileKind.Image || file.IsScan)
        {
            text.Append(ConnectorFiles.Seen(file, context.Vision));
        }
        else if (await context.Files.TextAsync(file, start, Math.Max(500, context.Limit - text.Length - 300), ct) is { } part)
        {
            text.Append(part.Next is { } next ? $"Characters {part.Offset} to {next} of {part.Total}; read on with file_read, offset {next}.\n\n" : "\n").Append(part.Text);
        }
        else
        {
            text.Append("Its text cannot be read. ").Append(file.TextNote);
        }

        return new ToolOutcome(ToolRunStatus.Done, text.ToString(), page.Status) { Files = [file.Id] };
    }

    public async Task<ConnectorTest> TestAsync(UnlockedCredential credential, CancellationToken ct)
    {
        try
        {
            if (ConnectorSettings.Of(credential.Credential)["searxng"] is { } searx)
            {
                var hits = await _reader.SearchAsync(new Uri(searx.TrimEnd('/') + "/"), "MatAi", 3, TimeSpan.FromSeconds(15), ct);
                return new ConnectorTest(true, $"The search answered with {hits.Count} hits.");
            }

            var policy = PolicyOf(credential.Credential);
            var probe = policy.AllowedHosts.Count > 0 ? "https://" + policy.AllowedHosts[0].TrimStart('*', '.') + "/" : "https://example.com/";
            var page = await _reader.FetchAsync(new Uri(probe), policy, TimeSpan.FromSeconds(15), ct);
            return new ConnectorTest(page.Status < 400, $"{page.Url} answered HTTP {page.Status}.");
        }
        catch (Exception ex) when (ex is WebRefusedException or HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return new ConnectorTest(false, ex is OperationCanceledException ? "No answer in time." : ex.Message);
        }
    }

    private static ToolOutcome Capped(string text, int limit, int? code = null)
        => text.Length <= limit ? new ToolOutcome(ToolRunStatus.Done, text, code) : new ToolOutcome(ToolRunStatus.Done, text[..limit], code, true);
}
