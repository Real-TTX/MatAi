using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Core.Connectors.WhatsApp;

/// <summary>A WhatsApp number of Meta's Cloud API with its token, for a tool or a reply.</summary>
public sealed record WhatsAppAccount(string ApiBase, string PhoneNumberId, string AccessToken);

/// <summary>What the Cloud API answered: the id of the message, or the error in Meta's words.</summary>
public sealed record WhatsAppResult(bool Ok, string? MessageId, string? Error, int Status);

/// <summary>What a message brought beside its text: Meta's id of it, what it is (image, document, audio, video, sticker), its type and, for a document, its name.</summary>
public sealed record WhatsAppMedia(string Id, string Type, string MediaType, string? FileName);

/// <summary>A message that came to the number (from the webhook): who wrote, their name, the text (or what it is, for a picture or a voice message), and its media.</summary>
public sealed record WhatsAppIncoming(string Id, string From, string? Name, string Text, DateTime SentUtc, string PhoneNumberId, WhatsAppMedia? Media = null);

/// <summary>A file to send: as a picture in the chat, or as a document with its name.</summary>
public sealed record WhatsAppFile(string Name, string MediaType, bool Picture, Stream Content);

/// <summary>Media fetched from Meta: the bytes, or why there are none.</summary>
public sealed record WhatsAppDownload(byte[]? Content, string? Error = null);

/// <summary>The Cloud API of WhatsApp (Meta's Graph API; a fake in the tests).</summary>
public interface IWhatsAppClient
{
    Task<WhatsAppResult> SendTextAsync(WhatsAppAccount account, string to, string text, TimeSpan timeout, CancellationToken ct);

    /// <summary>Sends a file with an optional caption (uploaded to Meta first).</summary>
    Task<WhatsAppResult> SendFileAsync(WhatsAppAccount account, string to, WhatsAppFile file, string? caption, TimeSpan timeout, CancellationToken ct);

    /// <summary>Fetches the media of a message by its id, at most <paramref name="maxBytes"/>.</summary>
    Task<WhatsAppDownload> DownloadAsync(WhatsAppAccount account, string mediaId, long maxBytes, TimeSpan timeout, CancellationToken ct);

    /// <summary>The number as Meta knows it (the Test button).</summary>
    Task<WhatsAppResult> DescribeAsync(WhatsAppAccount account, TimeSpan timeout, CancellationToken ct);

    /// <summary>Marks a message as read (the two blue ticks); a failure is only logged.</summary>
    Task MarkReadAsync(WhatsAppAccount account, string messageId, TimeSpan timeout, CancellationToken ct);
}

public sealed class WhatsAppClient : IWhatsAppClient
{
    public const string ClientName = "matai-whatsapp";

    /// <summary>The longest text WhatsApp takes in one message.</summary>
    public const int MaxText = 4096;

    /// <summary>The longest caption of a file.</summary>
    public const int MaxCaption = 1024;

    private readonly IHttpClientFactory _http;

    public WhatsAppClient(IHttpClientFactory http) => _http = http;

    public async Task<WhatsAppResult> SendTextAsync(WhatsAppAccount account, string to, string text, TimeSpan timeout, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["messaging_product"] = "whatsapp",
            ["recipient_type"] = "individual",
            ["to"] = WhatsAppNumbers.Digits(to),
            ["type"] = "text",
            ["text"] = new JsonObject { ["preview_url"] = false, ["body"] = text.Length <= MaxText ? text : text[..(MaxText - 1)] + "…" },
        };
        return await MessageAsync(account, body, timeout, ct);
    }

    public async Task<WhatsAppResult> SendFileAsync(WhatsAppAccount account, string to, WhatsAppFile file, string? caption, TimeSpan timeout, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        Part(form, new StringContent("whatsapp"), "messaging_product");
        Part(form, new StringContent(file.MediaType), "type");
        var content = new StreamContent(file.Content);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(file.MediaType);
        // The name people see goes with the message below; this one only has to be a plain name.
        Part(form, content, "file", "file" + new string(Path.GetExtension(file.Name).Where(c => char.IsAsciiLetterOrDigit(c) || c == '.').ToArray()));
        var upload = await SendAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/media", form, timeout, ct);
        if (!upload.Ok)
        {
            return upload;
        }

        if (Text(Json(upload.MessageId)?["id"]) is not { Length: > 0 } id)
        {
            return new WhatsAppResult(false, null, "WhatsApp took the file but named no id for it.", upload.Status);
        }

        var media = new JsonObject { ["id"] = id };
        if (!string.IsNullOrWhiteSpace(caption))
        {
            media["caption"] = caption;
        }

        if (!file.Picture)
        {
            media["filename"] = file.Name;
        }

        var type = file.Picture ? "image" : "document";
        return await MessageAsync(account, new JsonObject
        {
            ["messaging_product"] = "whatsapp", ["recipient_type"] = "individual", ["to"] = WhatsAppNumbers.Digits(to), ["type"] = type, [type] = media,
        }, timeout, ct);
    }

    /// <summary>
    /// Two steps, as Meta wants it: the id gives an address that is good for a few minutes, the address the bytes. The token goes only to an address of Meta
    /// (<see cref="WhatsAppFiles.IsMeta"/>), and no redirect is followed.
    /// </summary>
    public async Task<WhatsAppDownload> DownloadAsync(WhatsAppAccount account, string mediaId, long maxBytes, TimeSpan timeout, CancellationToken ct)
    {
        if (mediaId.Length == 0 || !mediaId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return new WhatsAppDownload(null, "WhatsApp named no valid id for it.");
        }

        var about = await SendAsync(account, HttpMethod.Get, mediaId, null, timeout, ct);
        if (!about.Ok)
        {
            return new WhatsAppDownload(null, about.Error);
        }

        var json = Json(about.MessageId);
        if (!Uri.TryCreate(Text(json?["url"]), UriKind.Absolute, out var url) || !WhatsAppFiles.IsMeta(url, account.ApiBase))
        {
            return new WhatsAppDownload(null, "WhatsApp named an address for it that is not Meta's.");
        }

        var tooLarge = $"It is larger than {ChatFileService.Size(maxBytes)}.";
        if (long.TryParse(Text(json?["file_size"]), out var size) && size > maxBytes)
        {
            return new WhatsAppDownload(null, tooLarge);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
            request.Headers.UserAgent.ParseAdd("MatAi/1.0");
            using var response = await _http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new WhatsAppDownload(null, $"WhatsApp answered HTTP {(int)response.StatusCode}.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cts.Token)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                {
                    return new WhatsAppDownload(null, tooLarge);
                }

                buffer.Write(chunk, 0, read);
            }

            return new WhatsAppDownload(buffer.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WhatsAppDownload(null, "WhatsApp did not answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new WhatsAppDownload(null, "WhatsApp could not be reached: " + ex.Message);
        }
    }

    public async Task<WhatsAppResult> DescribeAsync(WhatsAppAccount account, TimeSpan timeout, CancellationToken ct)
    {
        var answer = await SendAsync(account, HttpMethod.Get, $"{account.PhoneNumberId}?fields=display_phone_number,verified_name,quality_rating", null, timeout, ct);
        if (!answer.Ok)
        {
            return answer;
        }

        var json = JsonNode.Parse(answer.MessageId ?? "{}");
        return answer with { MessageId = $"{(string?)json?["verified_name"]} {(string?)json?["display_phone_number"]}".Trim() };
    }

    public async Task MarkReadAsync(WhatsAppAccount account, string messageId, TimeSpan timeout, CancellationToken ct)
        => await SendAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/messages",
            Body(new JsonObject { ["messaging_product"] = "whatsapp", ["status"] = "read", ["message_id"] = messageId }), timeout, ct);

    /// <summary>Sends a message and reads its id.</summary>
    private async Task<WhatsAppResult> MessageAsync(WhatsAppAccount account, JsonObject body, TimeSpan timeout, CancellationToken ct)
    {
        var answer = await SendAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/messages", Body(body), timeout, ct);
        return answer.Ok ? answer with { MessageId = Text((Json(answer.MessageId)?["messages"] as JsonArray)?.FirstOrDefault()?["id"]) } : answer;
    }

    private static StringContent Body(JsonObject json) => new(json.ToJsonString(), Encoding.UTF8, "application/json");

    private static void Part(MultipartFormDataContent form, HttpContent content, string name, string? fileName = null)
    {
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = $"\"{name}\"", FileName = fileName is null ? null : $"\"{fileName}\"" };
        form.Add(content);
    }

    private static JsonObject? Json(string? text)
    {
        try
        {
            return JsonNode.Parse(text ?? "{}") as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node) => node is JsonValue v ? v.TryGetValue<string>(out var s) ? s : v.ToJsonString() : null;

    /// <summary>One call of the Graph API; on success <see cref="WhatsAppResult.MessageId"/> carries the JSON of the answer for the caller.</summary>
    private async Task<WhatsAppResult> SendAsync(WhatsAppAccount account, HttpMethod method, string path, HttpContent? body, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, account.ApiBase.TrimEnd('/') + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
        request.Content = body;

        try
        {
            using var response = await _http.CreateClient(ClientName).SendAsync(request, cts.Token);
            var text = await response.Content.ReadAsStringAsync(cts.Token);
            if (response.IsSuccessStatusCode)
            {
                return new WhatsAppResult(true, text, null, (int)response.StatusCode);
            }

            string? error = null;
            try
            {
                var json = JsonNode.Parse(text)?["error"];
                error = (string?)json?["error_data"]?["details"] ?? (string?)json?["message"];
            }
            catch (JsonException)
            {
                // Not Meta's JSON: the status says it.
            }

            return new WhatsAppResult(false, null, $"WhatsApp answered HTTP {(int)response.StatusCode}{(error is null ? "." : ": " + error)}", (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new WhatsAppResult(false, null, "WhatsApp did not answer in time.", 0);
        }
        catch (HttpRequestException ex)
        {
            return new WhatsAppResult(false, null, "WhatsApp could not be reached: " + ex.Message, 0);
        }
    }
}

/// <summary>The files of the Cloud API (pure, unit-tested): where Meta keeps them, and what WhatsApp takes.</summary>
public static class WhatsAppFiles
{
    /// <summary>The largest picture WhatsApp shows in the chat.</summary>
    public const long MaxPicture = 5L * 1024 * 1024;

    private static readonly string[] MetaHosts = ["facebook.com", "fbsbx.com", "fbcdn.net", "whatsapp.net"];

    /// <summary>
    /// Whether the token may go to an address Meta's answer names: https on a host of Meta, or the Graph API address the administrator entered (a proxy, a test).
    /// </summary>
    public static bool IsMeta(Uri url, string apiBase)
    {
        if (!string.IsNullOrEmpty(url.UserInfo))
        {
            return false;
        }

        if (Uri.TryCreate(apiBase, UriKind.Absolute, out var api) && (url.Scheme, url.IdnHost, url.Port) == (api.Scheme, api.IdnHost, api.Port))
        {
            return true;
        }

        var host = url.IdnHost.ToLowerInvariant();
        return url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && MetaHosts.Any(m => host == m || host.EndsWith("." + m, StringComparison.Ordinal));
    }

    /// <summary>How WhatsApp takes a file: a JPEG or PNG as a picture, a PDF, an Office document or a text as a document; the error for anything else.</summary>
    public static (bool Picture, string MediaType, string? Error) As(ChatFile file)
    {
        if (file.MediaType is "image/jpeg" or "image/png")
        {
            return (true, file.MediaType, file.Size <= MaxPicture ? null : $"{file.Name} is {ChatFileService.Size(file.Size)}; WhatsApp takes pictures up to {ChatFileService.Size(MaxPicture)}.");
        }

        if (file.Kind == ChatFileKind.Pdf || file.MediaType.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.Ordinal))
        {
            return (false, file.MediaType, null);
        }

        if (file.Kind == ChatFileKind.Text)
        {
            // Meta knows one type of text; the name keeps the ending.
            return (false, "text/plain", null);
        }

        var old = file.MediaType == "application/x-ole-storage" ? Path.GetExtension(file.Name).ToLowerInvariant() : null;
        return old switch
        {
            ".doc" => (false, "application/msword", null),
            ".xls" => (false, "application/vnd.ms-excel", null),
            ".ppt" => (false, "application/vnd.ms-powerpoint", null),
            _ => (false, file.MediaType, $"WhatsApp does not take {file.Name}: only JPEG and PNG pictures, PDFs, Office documents and texts."),
        };
    }
}

/// <summary>The webhook of the Cloud API (pure, unit-tested): Meta's signature and the messages of a delivery.</summary>
public static class WhatsAppWebhook
{
    /// <summary>
    /// Whether <paramref name="signature"/> (the header <c>X-Hub-Signature-256</c>, <c>sha256=</c> and the hex HMAC) is the app secret's signature of the body,
    /// compared in fixed time.
    /// </summary>
    public static bool IsSigned(ReadOnlySpan<byte> body, string? signature, string? appSecret)
    {
        if (string.IsNullOrEmpty(appSecret) || signature is null || !signature.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        byte[] given;
        try
        {
            given = Convert.FromHexString(signature.AsSpan(7));
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(appSecret), body);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }

    /// <summary>
    /// The messages of a delivery (statuses and other changes are left out); the text of a picture is a note what it is and its caption, of a voice message a note. Its
    /// media is only named (<see cref="WhatsAppIncoming.Media"/>).
    /// </summary>
    public static IReadOnlyList<WhatsAppIncoming> Messages(JsonNode? payload)
    {
        var result = new List<WhatsAppIncoming>();
        foreach (var change in (payload?["entry"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(e => (e["changes"] as JsonArray ?? []).OfType<JsonObject>()))
        {
            if ((string?)change["field"] != "messages" || change["value"] is not JsonObject value)
            {
                continue;
            }

            var phoneNumberId = (string?)value["metadata"]?["phone_number_id"] ?? string.Empty;
            var names = (value["contacts"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(c => c["wa_id"] is not null)
                .GroupBy(c => (string?)c["wa_id"] ?? string.Empty)
                .ToDictionary(g => g.Key, g => (string?)g.First()["profile"]?["name"]);
            foreach (var message in (value["messages"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var id = (string?)message["id"];
                var from = (string?)message["from"];
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(from))
                {
                    continue;
                }

                var sent = long.TryParse((string?)message["timestamp"], out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.UtcNow;
                result.Add(new WhatsAppIncoming(id, from, names.GetValueOrDefault(from), TextOf(message), sent, phoneNumberId, MediaOf(message)));
            }
        }

        return result;
    }

    private static WhatsAppMedia? MediaOf(JsonObject message)
    {
        var type = (string?)message["type"];
        return type is "image" or "document" or "audio" or "video" or "sticker" && message[type] is JsonObject media && (string?)media["id"] is { Length: > 0 } id
            ? new WhatsAppMedia(id, type, (string?)media["mime_type"] ?? string.Empty, type == "document" ? (string?)media["filename"] : null)
            : null;
    }

    private static string TextOf(JsonObject message)
    {
        var type = (string?)message["type"] ?? "unknown";
        var caption = (string?)message[type]?["caption"];
        return type switch
        {
            "text" => (string?)message["text"]?["body"] ?? string.Empty,
            "button" => (string?)message["button"]?["text"] ?? string.Empty,
            "interactive" => (string?)message["interactive"]?["button_reply"]?["title"] ?? (string?)message["interactive"]?["list_reply"]?["title"] ?? "[a choice]",
            "reaction" => $"[reacted with {(string?)message["reaction"]?["emoji"]}]",
            "location" => $"[a location: {(string?)message["location"]?["latitude"]}, {(string?)message["location"]?["longitude"]} {(string?)message["location"]?["name"]}]".Trim(),
            "image" or "video" or "document" or "sticker" => $"[{type switch { "document" => ("a document " + (string?)message["document"]?["filename"]).Trim(), "image" => "a picture", _ => "a " + type }}]{(caption is { Length: > 0 } ? "\n" + caption : string.Empty)}",
            "audio" => "[a voice message, which MatAi cannot listen to]",
            _ => $"[a message of the kind {type}]",
        };
    }
}

/// <summary>Phone numbers as WhatsApp writes them: digits only, with the country code, no plus.</summary>
public static class WhatsAppNumbers
{
    public static string Digits(string number) => new(number.Where(char.IsAsciiDigit).ToArray());

    /// <summary>Whether a number looks like one WhatsApp takes (8 to 15 digits; a leading 00 or + is dropped).</summary>
    public static bool IsNumber(string number)
    {
        var digits = Digits(number);
        if (number.TrimStart().StartsWith("00", StringComparison.Ordinal))
        {
            digits = digits[2..];
        }

        return digits.Length is >= 8 and <= 15 && number.All(c => char.IsAsciiDigit(c) || c is '+' or ' ' or '-' or '(' or ')' or '/');
    }

    /// <summary>The number in WhatsApp's form: digits, a leading 00 dropped.</summary>
    public static string Normalize(string number)
    {
        var digits = Digits(number);
        return number.TrimStart().StartsWith("00", StringComparison.Ordinal) && digits.Length > 2 ? digits[2..] : digits;
    }
}
