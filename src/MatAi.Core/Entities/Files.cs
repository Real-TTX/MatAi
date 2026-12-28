namespace MatAi.Core.Entities;

/// <summary>What a file is for the chat: how it is shown and what a model gets of it.</summary>
public enum ChatFileKind
{
    /// <summary>A picture MatAi can decode (PNG, JPEG, GIF, WebP, BMP).</summary>
    Image = 0,

    Pdf = 1,

    /// <summary>An office document or a mail whose text MatAi takes out (docx, xlsx, pptx, odt, ods, odp, eml).</summary>
    Document = 2,

    /// <summary>Text as it is: md, csv, json, source code, also html and svg.</summary>
    Text = 3,

    /// <summary>Anything else: it is kept and can be downloaded or passed on, a model does not read it.</summary>
    Other = 4,
}

/// <summary>Where a file came from.</summary>
public enum ChatFileSource
{
    /// <summary>A person attached it.</summary>
    Upload = 0,

    /// <summary>An agent made it (<c>file_create</c>).</summary>
    Agent = 1,

    Mail = 2,
    WhatsApp = 3,
    Web = 4,
    Browser = 5,
}

/// <summary>
/// A file of the chat: attached by a person, brought by a tool or made by an agent. The bytes are on disk under <see cref="StorageKey"/> (a random name, never the
/// person's), the text taken out of them beside it; the database holds only what is known about it. Content: really deleted with its conversation.
/// </summary>
public class ChatFile : AuditableEntity
{
    /// <summary>Whose it is: the person of the conversation (of an automation: its owner).</summary>
    public long UserId { get; set; }

    /// <summary>The conversation; null while an upload is not sent yet.</summary>
    public long? ConversationId { get; set; }

    /// <summary>The message it hangs on: the question it was sent with, or the result of the tool that brought it.</summary>
    public long? MessageId { get; set; }

    /// <summary>The name as people see it (cleaned: no path, no control characters).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The type MatAi found in the bytes and the name; what the sender said is never trusted.</summary>
    public string MediaType { get; set; } = "application/octet-stream";

    public ChatFileKind Kind { get; set; }

    public long Size { get; set; }

    /// <summary>What it takes on disk: itself, the text taken out of it and the pictures made from it. This counts against the room of its person.</summary>
    public long Stored { get; set; }

    public string Sha256 { get; set; } = string.Empty;

    /// <summary>The name on disk (random).</summary>
    public string StorageKey { get; set; } = string.Empty;

    public ChatFileSource Source { get; set; }

    /// <summary>The characters of its text; 0 for a file without text (a scanned PDF), null when MatAi cannot read it as text.</summary>
    public int? TextLength { get; set; }

    /// <summary>Why there is no text or not all of it, in words for a person (encrypted, broken, cut).</summary>
    public string? TextNote { get; set; }

    /// <summary>A PDF with text: how many of its pages are only a picture (a model that sees gets the document itself beside the text); 0 when it is too long for that.</summary>
    public int PicturePages { get; set; }

    /// <summary>A picture: its size in pixels, upright.</summary>
    public int? Width { get; set; }

    public int? Height { get; set; }

    /// <summary>A PDF of pictures only: its text cannot be read, but a model that sees can read the document itself.</summary>
    public bool IsScan => Kind == ChatFileKind.Pdf && TextLength == 0;

    /// <summary>There is something to see in it that its text does not say: a picture, a scan, a PDF with pictures of pages.</summary>
    public bool IsVisual => Kind == ChatFileKind.Image || IsScan || PicturePages > 0;
}
