using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;

namespace MatAi.Core.Connectors.Web;

/// <summary>A link of a page: its number in the text (<c>[3]</c>), its words and its address.</summary>
public sealed record PageLink(int Number, string Text, string Url);

/// <summary>What a model reads of a page: its title, its text with headings, lists and the numbers of its links, and the links.</summary>
public sealed record PageText(string Title, string Text, IReadOnlyList<PageLink> Links)
{
    /// <summary>The page as one text for a tool's result: the title, the text, then the links.</summary>
    public string Render(string url, int limit)
    {
        var text = new StringBuilder();
        text.Append("Title: ").Append(Title.Length > 0 ? Title : "(none)").Append('\n').Append("Address: ").Append(url).Append("\n\n").Append(Text.Trim());
        if (Links.Count > 0)
        {
            text.Append("\n\nLinks:\n");
            foreach (var link in Links)
            {
                text.Append('[').Append(link.Number).Append("] ").Append(link.Text).Append(" → ").Append(link.Url).Append('\n');
            }
        }

        var result = text.ToString();
        return result.Length <= limit ? result : result[..limit];
    }
}

/// <summary>
/// HTML into text for a model (pure, unit-tested): scripts, styles and hidden parts go, headings become <c>#</c>, list items <c>-</c>, a link keeps its words and
/// a number (<c>words [3]</c>) that the list of links resolves. The main part of a page (<c>main</c>, <c>article</c>, <c>[role=main]</c>) is preferred when it
/// holds most of the text. Also the HTML of a mail.
/// </summary>
public static partial class HtmlText
{
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "template", "svg", "canvas", "iframe", "object", "embed", "head", "link", "meta", "button", "select", "option", "dialog",
    };

    private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "main", "header", "footer", "nav", "aside", "ul", "ol", "table", "tr", "form", "fieldset", "figure", "figcaption",
        "blockquote", "pre", "address", "dl", "dt", "dd", "hr", "body", "details", "summary",
    };

    /// <summary>The whole text of a page that <see cref="Guarded"/> stopped.</summary>
    public const string TooMany = "It has too many elements to be read.";

    public static PageText Extract(string html, Uri? baseUrl, int maxLinks = 60)
    {
        IHtmlDocument parsed;
        try
        {
            using var source = new Guarded(html);
            parsed = new HtmlParser().ParseDocument(source);
        }
        catch (InvalidDataException)
        {
            // An answer, never an exception: a mail like this must not stop the look into its mailbox.
            return new PageText(string.Empty, TooMany, []);
        }

        using var document = parsed;
        var title = Clean(document.Title ?? document.QuerySelector("h1")?.TextContent ?? string.Empty);
        IElement? root = document.Body;
        var main = document.QuerySelector("main, [role=main], article");
        if (main is not null && root is not null && main.TextContent.Trim().Length * 2 >= root.TextContent.Trim().Length)
        {
            root = main;
        }

        var links = new List<PageLink>();
        var text = new StringBuilder();
        if (root is not null)
        {
            Walk(root, text, links, baseUrl, maxLinks);
        }

        return new PageText(title, Tidy(text.ToString()), links);
    }

    /// <summary>
    /// A page in small pieces: a small one with open marks before many paragraphs grows to millions of elements while it is parsed, and the parser itself knows no end.
    /// Before each piece it is looked at what the parser took so far. UTF-8 with its mark, so no <c>meta</c> changes the encoding.
    /// </summary>
    private sealed class Guarded(string html) : MemoryStream([.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(html)], writable: false)
    {
        private const int Piece = 64;

        private const long MaxAllocated = 768L * 1024 * 1024;

        private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(20);

        private readonly long _allocated = GC.GetAllocatedBytesForCurrentThread();

        private readonly Stopwatch _time = Stopwatch.StartNew();

        // Reads into a span come here too: a MemoryStream that is derived from sends them this way.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (GC.GetAllocatedBytesForCurrentThread() - _allocated > MaxAllocated || _time.Elapsed > MaxTime)
            {
                throw new InvalidDataException(TooMany);
            }

            return base.Read(buffer, offset, Math.Min(Piece, count));
        }
    }

    /// <summary>Only the text (a mail's HTML part).</summary>
    public static string ToText(string html) => Extract(html, null, 0).Text;

    private static void Walk(INode node, StringBuilder text, List<PageLink> links, Uri? baseUrl, int maxLinks)
    {
        // Nested deeper than the stack is: what is further inside stays out (the end of the stack would be the end of MatAi).
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return;
        }

        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case IText t:
                    text.Append(WhiteSpace().Replace(t.Data, " "));
                    break;
                case IElement e:
                    Element(e, text, links, baseUrl, maxLinks);
                    break;
            }
        }
    }

    private static void Element(IElement e, StringBuilder text, List<PageLink> links, Uri? baseUrl, int maxLinks)
    {
        var name = e.LocalName;
        if (Skip.Contains(name) || e.HasAttribute("hidden") || e.GetAttribute("aria-hidden") == "true"
            || (e.GetAttribute("style") ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Contains("display:none", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        switch (name)
        {
            case "br":
                text.Append('\n');
                return;
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                text.Append("\n\n").Append('#', name[1] - '0').Append(' ').Append(Clean(e.TextContent)).Append("\n\n");
                return;
            case "li":
                text.Append("\n- ");
                Walk(e, text, links, baseUrl, maxLinks);
                return;
            case "td" or "th":
                Walk(e, text, links, baseUrl, maxLinks);
                text.Append(" | ");
                return;
            case "img":
                if (e.GetAttribute("alt") is { Length: > 0 } alt)
                {
                    text.Append("[image: ").Append(Clean(alt)).Append(']');
                }

                return;
            case "input" or "textarea":
                var label = e.GetAttribute("placeholder") ?? e.GetAttribute("aria-label") ?? e.GetAttribute("name");
                if (e.GetAttribute("type") is not ("hidden" or "submit" or "button") && label is { Length: > 0 })
                {
                    text.Append("[field: ").Append(Clean(label)).Append(']');
                }

                return;
            case "a":
                var before = text.Length;
                Walk(e, text, links, baseUrl, maxLinks);
                var words = Clean(text.ToString(before, text.Length - before));
                if (maxLinks > 0 && links.Count < maxLinks && Href(e, baseUrl) is { } href && words.Length > 0)
                {
                    var known = links.FirstOrDefault(l => l.Url == href);
                    var number = known?.Number ?? links.Count + 1;
                    if (known is null)
                    {
                        links.Add(new PageLink(number, words.Length <= 120 ? words : words[..120], href));
                    }

                    text.Append(" [").Append(number).Append(']');
                }

                return;
        }

        var block = Blocks.Contains(name);
        if (block)
        {
            text.Append('\n');
        }

        Walk(e, text, links, baseUrl, maxLinks);
        if (block)
        {
            text.Append('\n');
        }
    }

    private static string? Href(IElement a, Uri? baseUrl)
    {
        var raw = a.GetAttribute("href")?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Uri? url = baseUrl is not null && Uri.TryCreate(baseUrl, raw, out var resolved) ? resolved : Uri.TryCreate(raw, UriKind.Absolute, out var absolute) ? absolute : null;
        return url is { Scheme: "http" or "https" or "mailto" } ? url.ToString() : null;
    }

    private static string Clean(string text) => WhiteSpace().Replace(text, " ").Trim();

    /// <summary>Spaces at the ends of lines go, at most one empty line in a row.</summary>
    private static string Tidy(string text)
    {
        var lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n').Select(l => Spaces().Replace(l, " ").Trim().TrimEnd('|').Trim());
        var result = new StringBuilder();
        var empty = 0;
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                empty++;
                continue;
            }

            if (result.Length > 0)
            {
                result.Append(empty > 0 ? "\n\n" : "\n");
            }

            result.Append(line);
            empty = 0;
        }

        return result.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();

    [GeneratedRegex(@"[ \t ]+")]
    private static partial Regex Spaces();
}
