using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Core.Connectors.Web;

/// <summary>A page as the web tools read it: the status, the address it ended at (after redirects), its type and its text.</summary>
public sealed record WebPage(int Status, Uri Url, string ContentType, PageText Page, bool Truncated)
{
    /// <summary>The address is no page but a file MatAi can use: a PDF, a picture, an office document.</summary>
    public WebFile? File { get; init; }
}

/// <summary>A file found on the web: its name (from the answer or the address), the type of its bytes, the bytes.</summary>
public sealed record WebFile(string Name, string MediaType, byte[] Content);

/// <summary>A hit of a search.</summary>
public sealed record SearchHit(string Title, string Url, string Snippet);

/// <summary>Reading pages and searching for the web tools (a fake in the tests).</summary>
public interface IWebReader
{
    /// <summary>
    /// Reads a page: redirects are followed (at most five, each checked by the policy), at most <see cref="WebReader.MaxBytes"/> are read. A PDF, a picture or an office
    /// document comes as it is (<see cref="WebPage.File"/>, at most <see cref="ChatFileService.MaxFileBytes"/>).
    /// </summary>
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
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            if (!IsText(type))
            {
                return await FileAsync(response, stream, status, current, type, cts.Token);
            }

            using var buffer = new MemoryStream();
            var truncated = await FillAsync(stream, buffer, MaxBytes, cts.Token);
            var body = buffer.ToArray();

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
           // Not the office types, whose name only holds "openxmlformats".
           || type.EndsWith("xml", StringComparison.OrdinalIgnoreCase) || type.Contains("javascript", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// An answer that is no text by its type: the first bytes say what it is, and only a file MatAi can use is read to its end (never a film or a program).
    /// </summary>
    private static async Task<WebPage> FileAsync(HttpResponseMessage response, Stream stream, int status, Uri url, string type, CancellationToken ct)
    {
        WebPage Not(string why) => new(status, url, type, new PageText(string.Empty, why, []), false);
        var unread = $"The address is {type}; MatAi reads pages, texts, PDFs, pictures and office documents.";
        if (status >= 400 || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
        {
            return Not(unread);
        }

        using var buffer = new MemoryStream();
        await FillAsync(stream, buffer, FileTypes.HeadBytes, ct);
        var name = NameOf(response, url);
        var first = FileTypes.Detect(Head(buffer), name, hint: type);
        if (first.Refusal is { } refusal)
        {
            return Not(refusal);
        }

        if (first is { Kind: ChatFileKind.Other, MediaType: not "application/zip" })
        {
            return Not(unread);
        }

        if (first.Kind == ChatFileKind.Text)
        {
            var cut = await FillAsync(stream, buffer, MaxBytes, ct);
            return new WebPage(status, url, type, new PageText(string.Empty, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), []), cut);
        }

        if (response.Content.Headers.ContentLength > ChatFileService.MaxFileBytes || await FillAsync(stream, buffer, (int)ChatFileService.MaxFileBytes + 1, ct))
        {
            return Not($"The file is larger than {ChatFileService.Size(ChatFileService.MaxFileBytes)}.");
        }

        var found = FileTypes.Detect(Head(buffer), name, buffer, type);
        if (found.Kind == ChatFileKind.Other)
        {
            return Not(unread);
        }

        // /download.php?id=7 is a PDF all the same: the name says so.
        var ending = Path.GetExtension(name).ToLowerInvariant();
        name = FileTypes.CleanName(ending == found.Extension || (ending, found.Extension) is (".jpeg", ".jpg") ? name : name + found.Extension);
        return new WebPage(status, url, found.MediaType, new PageText(name, string.Empty, []), false) { File = new WebFile(name, found.MediaType, buffer.ToArray()) };
    }

    private static ReadOnlySpan<byte> Head(MemoryStream buffer) => buffer.GetBuffer().AsSpan(0, (int)Math.Min(buffer.Length, FileTypes.HeadBytes));

    /// <summary>The name the answer gives, else the last part of the address, else the site.</summary>
    private static string NameOf(HttpResponseMessage response, Uri url)
    {
        var given = response.Content.Headers.ContentDisposition;
        var name = given?.FileNameStar ?? given?.FileName?.Trim('"');
        return FileTypes.CleanName(string.IsNullOrWhiteSpace(name) ? Uri.UnescapeDataString(url.Segments[^1].Trim('/')) is { Length: > 0 } last ? last : url.Host.Replace('.', '-') : name);
    }

    /// <summary>Reads on until <paramref name="buffer"/> holds <paramref name="max"/> bytes (true: there may be more) or the answer ends.</summary>
    private static async Task<bool> FillAsync(Stream stream, MemoryStream buffer, int max, CancellationToken ct)
    {
        var chunk = new byte[16 * 1024];
        while (buffer.Length < max)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, max - buffer.Length)), ct);
            if (read == 0)
            {
                return false;
            }

            buffer.Write(chunk, 0, read);
        }

        return true;
    }
}

/// <summary>The web tools refused an address (the policy, too many redirects): the model reads the reason.</summary>
public sealed class WebRefusedException(string message) : Exception(message);
