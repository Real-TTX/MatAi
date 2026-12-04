using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MatAi.Core.Connectors.WhatsApp;

/// <summary>A WhatsApp number of Meta's Cloud API with its token, for a tool or a reply.</summary>
public sealed record WhatsAppAccount(string ApiBase, string PhoneNumberId, string AccessToken);

/// <summary>What the Cloud API answered: the id of the message, or the error in Meta's words.</summary>
public sealed record WhatsAppResult(bool Ok, string? MessageId, string? Error, int Status);

/// <summary>A message that came to the number (from the webhook): who wrote, their name, the text (or what it is, for a picture or a voice message).</summary>
public sealed record WhatsAppIncoming(string Id, string From, string? Name, string Text, DateTime SentUtc, string PhoneNumberId);

/// <summary>The Cloud API of WhatsApp (Meta's Graph API; a fake in the tests).</summary>
public interface IWhatsAppClient
{
    Task<WhatsAppResult> SendTextAsync(WhatsAppAccount account, string to, string text, TimeSpan timeout, CancellationToken ct);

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
        var answer = await SendAsync(account, HttpMethod.Post, $"{account.PhoneNumberId}/messages", body, timeout, ct);
        return answer.Ok ? answer with { MessageId = (string?)JsonNode.Parse(answer.MessageId ?? "{}")?["messages"]?[0]?["id"] } : answer;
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
            new JsonObject { ["messaging_product"] = "whatsapp", ["status"] = "read", ["message_id"] = messageId }, timeout, ct);

    /// <summary>One call of the Graph API; on success <see cref="WhatsAppResult.MessageId"/> carries the JSON of the answer for the caller.</summary>
    private async Task<WhatsAppResult> SendAsync(WhatsAppAccount account, HttpMethod method, string path, JsonObject? body, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var request = new HttpRequestMessage(method, account.ApiBase.TrimEnd('/') + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.AccessToken);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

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
            catch (System.Text.Json.JsonException)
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

    /// <summary>The messages of a delivery (statuses and other changes are left out); the text of a picture is its caption, of a voice message a note.</summary>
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
                result.Add(new WhatsAppIncoming(id, from, names.GetValueOrDefault(from), TextOf(message), sent, phoneNumberId));
            }
        }

        return result;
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
            "image" or "video" or "document" or "sticker" => $"[{type switch { "document" => ("a document " + (string?)message["document"]?["filename"]).Trim(), "image" => "a picture", _ => "a " + type }}{(caption is { Length: > 0 } ? ": " + caption : string.Empty)}]",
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
