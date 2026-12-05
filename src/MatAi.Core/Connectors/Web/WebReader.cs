using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace MatAi.Core.Connectors.Web;

/// <summary>A page as the web tools read it: the status, the address it ended at (after redirects), its type and its text.</summary>
public sealed record WebPage(int Status, Uri Url, string ContentType, PageText Page, bool Truncated);

/// <summary>A hit of a search.</summary>
public sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>Reading pages and searching for the web tools (a fake in the tests).</summary>
public interface IWebReader
{
    /// <summary>Reads a page: redirects are followed (at most five, each checked by the policy), at most <see cref="WebReader.MaxBytes"/> are read.</summary>
    Task<WebPage> FetchAsync(Uri url, WebPolicy policy, TimeSpan timeout, CancellationToken ct);

    /// <summary>Searches through a SearXNG (its JSON API).</summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(Uri searx, string query, int count, TimeSpan timeout, CancellationToken ct);
}

public sealed class WebReader : IWebReader
{
    public const int MaxBytes = 3 * 1024 * 1024;
    public const int MaxRedirects = 5;
    public const string UserAgent = "Mozilla/5.0 (compatible; MatAi/1.0; +https://github.com/Real-TTX/MatAi)";

    private readonly IHttpClientFactory _http;

    public WebReader(IHttpClientFactory http) => _http = http;

    public async Task<WebPage> FetchAsync(Uri url, WebPolicy policy, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var client = _http.CreateClient(SafeWebHandler.ClientName);
        var current = url;
        for (var hop = 0; ; hop++)
        {
            if (WebGuard.Check(current, policy) is { } refused)
            {
                throw new WebRefusedException(refused);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Options.Set(SafeWebHandler.PolicyKey, policy);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,text/plain;q=0.9,application/json;q=0.8,*/*;q=0.5");
            request.Headers.AcceptLanguage.ParseAdd("de,en;q=0.8");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (hop >= MaxRedirects)
                {
                    throw new WebRefusedException("The page redirects too often.");
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var (body, truncated) = await ReadAsync(response.Content, cts.Token);
            if (!IsText(type))
            {
                return new WebPage(status, current, type, new PageText(string.Empty, $"The page is {type} ({body.Length:N0} bytes read); MatAi reads only HTML and text.", []), truncated);
            }

            var charset = response.Content.Headers.ContentType?.CharSet;
            var encoding = Encoding.UTF8;
            try
            {
                if (!string.IsNullOrEmpty(charset))
                {
                    encoding = Encoding.GetEncoding(charset.Trim('"'));
                }
            }
            catch (ArgumentException)
            {
                // An unknown charset: UTF-8 is the best guess.
            }

            var text = encoding.GetString(body);
            var page = type.Contains("html", StringComparison.OrdinalIgnoreCase) ? HtmlText.Extract(text, current) : new PageText(string.Empty, text, []);
            return new WebPage(status, current, type, page, truncated);
        }
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(Uri searx, string query, int count, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var client = _http.CreateClient(SafeWebHandler.ClientName);
        var address = new Uri(searx, "search?format=json&q=" + Uri.EscapeDataString(query));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        // The administrator entered the search's address: it may be in the local network.
        request.Options.Set(SafeWebHandler.PolicyKey, new WebPolicy(true, [], []));
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var response = await client.SendAsync(request, cts.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new WebRefusedException($"The search answered HTTP {(int)response.StatusCode}" + ((int)response.StatusCode == 403 ? " (is JSON switched on in its settings.yml: search.formats: [html, json]?)." : "."));
        }

        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token));
        return (json?["results"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(r => new SearchHit(((string?)r["title"] ?? string.Empty).Trim(), (string?)r["url"] ?? string.Empty, ((string?)r["content"] ?? string.Empty).Trim()))
            .Where(h => h.Url.Length > 0)
            .Take(count)
            .ToList();
    }

    private static bool IsText(string type)
        => type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.Contains("json", StringComparison.OrdinalIgnoreCase)
           || type.Contains("xml", StringComparison.OrdinalIgnoreCase) || type.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    private static async Task<(byte[] Body, bool Truncated)> ReadAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                return (buffer.ToArray(), false);
            }

            buffer.Write(chunk, 0, Math.Min(read, MaxBytes - (int)buffer.Length));
            if (buffer.Length >= MaxBytes)
            {
                return (buffer.ToArray(), true);
            }
        }
    }
}

/// <summary>The web tools refused an address (the policy, too many redirects): the model reads the reason.</summary>
public sealed class WebRefusedException(string message) : Exception(message);
