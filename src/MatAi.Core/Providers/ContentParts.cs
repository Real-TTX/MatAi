using System.Text.Json.Nodes;

namespace MatAi.Core.Providers;

/// <summary>A PDF of a message: its name and its Base64 data.</summary>
public sealed record PdfPart(string Name, string Data)
{
    public const string MediaType = "application/pdf";

    public const string DefaultName = "document.pdf";

    /// <summary>The PDF as a data URL, the way OpenAI takes it.</summary>
    public string DataUrl => $"data:{MediaType};base64,{Data}";
}

/// <summary>
/// The parts of an OpenAI message that are not text, read once for every adapter: <c>image_url</c> and <c>file</c>
/// (<c>{"type":"file","file":{"filename":"…","file_data":"data:application/pdf;base64,…"}}</c>, which OpenAI's chat completions take for PDFs only).
/// </summary>
internal static class ContentParts
{
    /// <summary>The address of an <c>image_url</c> part: OpenAI's object with <c>url</c>, or the plain string some clients send.</summary>
    public static string? ImageUrl(JsonObject part) => part["image_url"] is JsonObject image ? Text(image["url"]) : Text(part["image_url"]);

    /// <summary>The PDF of a <c>file</c> part; anything else (no data, no data URL, another type) is the request's fault, said in words.</summary>
    public static PdfPart Pdf(JsonObject part)
    {
        var file = part["file"] as JsonObject;
        var name = Name(part);
        if (Text(file?["file_data"]) is not { Length: > 0 } fileData)
        {
            throw new ProviderException(
                Text(file?["file_id"]) is { Length: > 0 }
                    ? "This provider does not know the file_id of a file at OpenAI: send the PDF itself as file_data."
                    : $"The file '{name}' has no file_data.",
                400);
        }

        if (ProviderHttp.DataUrl(fileData) is not { } data)
        {
            throw new ProviderException($"The file '{name}' must be a data URL (data:{PdfPart.MediaType};base64,…).", 400);
        }

        // The type may carry parameters (application/pdf;name=x.pdf).
        var type = data.MediaType.Split(';')[0].Trim();
        if (!type.Equals(PdfPart.MediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException($"Only PDF files can be sent to a model, '{name}' is {(type.Length == 0 ? "of no known type" : ProviderHttp.Cut(type, 100))}.", 400);
        }

        return data.Data.Length == 0 ? throw new ProviderException($"The file '{name}' is empty.", 400) : new PdfPart(name, data.Data);
    }

    /// <summary>Whether a <c>file</c> part names a file kept at OpenAI (<c>file_id</c>) instead of bringing its data.</summary>
    public static bool IsFileId(JsonObject part)
        => part["file"] is JsonObject file && Text(file["file_data"]) is not { Length: > 0 } && Text(file["file_id"]) is { Length: > 0 };

    /// <summary>What a model that takes no PDF reads in the place of one.</summary>
    public static JsonObject Unreadable(JsonObject part) => new()
    {
        ["type"] = "text",
        ["text"] = $"[The file \"{Name(part)}\" could not be read: this model takes no PDF files. Say so instead of guessing what is in it.]",
    };

    /// <summary>
    /// A copy of messages for the prompt log: every data URL (a picture, a PDF) only as its type and its size. The log keeps words; the pictures of a person do not
    /// belong into it, and one alone would fill it.
    /// </summary>
    public static JsonNode? WithoutData(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, WithoutData(p.Value)))),
        JsonArray a => new JsonArray(a.Select(WithoutData).ToArray()),
        _ when Text(node) is { } text && ProviderHttp.DataUrl(text) is { } data => JsonValue.Create($"[{ProviderHttp.Cut(data.MediaType, 100)}, {(data.Data.Length * 3L / 4 / 1024) + 1} KB]"),
        _ => node?.DeepClone(),
    };

    /// <summary>The name of the file on one short line and without quotes: it goes into a sentence and a title, and must not break out of them.</summary>
    private static string Name(JsonObject part)
    {
        var name = Text((part["file"] as JsonObject)?["filename"]) ?? string.Empty;
        name = new string(name.Select(c => char.IsControl(c) || c is '"' or '[' or ']' or '<' or '>' or '\u2028' or '\u2029' ? ' ' : c).ToArray()).Trim();
        return name.Length == 0 ? PdfPart.DefaultName : ProviderHttp.Cut(name, 200);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
