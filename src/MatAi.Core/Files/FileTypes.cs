using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using MatAi.Core.Entities;

namespace MatAi.Core.Files;

/// <summary>What a file is, by its bytes and its name: its kind, its type and, for a file MatAi does not take, why (<see cref="Refusal"/>).</summary>
/// <param name="Note">It is taken, but its text cannot be read: why.</param>
public sealed record FileType(ChatFileKind Kind, string MediaType, string Extension, string? Refusal = null, string? Note = null);

/// <summary>
/// The type of a file comes from its content (the first bytes, a zip's entries) and then from its name; what the sender says it is never counts. Also the cleaning
/// of a name: it is shown and sent, never used as a path.
/// </summary>
public static partial class FileTypes
{
    public const int HeadBytes = 8192;
    public const int MaxName = 200;

    /// <summary>The text formats by their extension; another file whose bytes are text is plain text.</summary>
    private static readonly Dictionary<string, string> TextTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown", [".markdown"] = "text/markdown", [".csv"] = "text/csv", [".tsv"] = "text/tab-separated-values",
        [".json"] = "application/json", [".jsonl"] = "application/json", [".xml"] = "application/xml", [".yaml"] = "application/yaml", [".yml"] = "application/yaml",
        [".html"] = "text/html", [".htm"] = "text/html", [".svg"] = "image/svg+xml", [".css"] = "text/css", [".js"] = "text/javascript", [".mjs"] = "text/javascript", [".ics"] = "text/calendar", [".vcf"] = "text/vcard",
    };

    /// <summary>Source code and settings an agent may also make (their type is plain text).</summary>
    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".tsx", ".jsx", ".py", ".cs", ".csproj", ".java", ".kt", ".swift", ".go", ".rs", ".c", ".h", ".cpp", ".hpp", ".rb", ".php", ".pl", ".lua", ".r", ".sql", ".sh", ".ps1",
        ".toml", ".ini", ".conf", ".cfg", ".properties", ".tex", ".scss", ".less", ".vue", ".graphql", ".proto", ".diff", ".patch", ".srt", ".vtt", ".tf", ".gradle",
    };

    private static readonly Dictionary<string, (string Entry, string MediaType)> Office = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = ("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        [".xlsx"] = ("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        [".pptx"] = ("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
    };

    private static readonly Dictionary<string, string> OpenDocument = new(StringComparer.OrdinalIgnoreCase)
    {
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        [".odp"] = "application/vnd.oasis.opendocument.presentation",
    };

    /// <summary>The pictures a browser may show in the page (never SVG).</summary>
    public static bool IsRaster(string mediaType) => mediaType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp";

    /// <summary>Whether an agent may make a file with this extension: text formats only.</summary>
    public static bool IsTextExtension(string extension) => TextTypes.ContainsKey(extension) || CodeExtensions.Contains(extension);

    /// <summary>
    /// The type of the file: <paramref name="head"/> its first bytes, <paramref name="content"/> the whole file (a zip is looked into). <paramref name="hint"/> is the
    /// type somebody named; it only chooses among the text formats when the name has no extension.
    /// </summary>
    public static FileType Detect(ReadOnlySpan<byte> head, string name, Stream? content = null, string? hint = null)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (head.Length > 8 && head[0] == 0x89 && head[1..4].SequenceEqual("PNG"u8))
        {
            return new FileType(ChatFileKind.Image, "image/png", ".png");
        }

        if (head.Length > 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            return new FileType(ChatFileKind.Image, "image/jpeg", ".jpg");
        }

        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
        {
            return new FileType(ChatFileKind.Image, "image/gif", ".gif");
        }

        if (head.Length > 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8))
        {
            return new FileType(ChatFileKind.Image, "image/webp", ".webp");
        }

        if (head.Length > 26 && head.StartsWith("BM"u8) && head[6..10].SequenceEqual(new byte[4]) && head[14] is 12 or 40 or 108 or 124)
        {
            return new FileType(ChatFileKind.Image, "image/bmp", ".bmp");
        }

        if (head.Length > 12 && head[4..8].SequenceEqual("ftyp"u8))
        {
            // Skia has no decoder for them; the page turns a HEIC into a JPEG when the browser can.
            var brand = Encoding.ASCII.GetString(head[8..12]);
            if (brand is "heic" or "heix" or "heim" or "heis" or "hevc" or "hevx" or "mif1" or "msf1" or "avif" or "avis")
            {
                var avif = brand is "avif" or "avis" || extension == ".avif";
                return new FileType(ChatFileKind.Other, avif ? "image/avif" : "image/heic", avif ? ".avif" : ".heic", $"MatAi cannot read {(avif ? "AVIF" : "HEIC")} pictures. Save it as JPEG or PNG.");
            }

            return Other(extension is ".m4a" ? "audio/mp4" : "video/mp4", extension.Length > 0 ? extension : ".mp4");
        }

        if (head.StartsWith("II*\0"u8) || head.StartsWith("MM\0*"u8))
        {
            return new FileType(ChatFileKind.Other, "image/tiff", ".tif", "MatAi cannot read TIFF pictures. Save it as JPEG, PNG or PDF.");
        }

        if (head[..Math.Min(head.Length, 1024)].IndexOf("%PDF-"u8) >= 0)
        {
            return new FileType(ChatFileKind.Pdf, "application/pdf", ".pdf");
        }

        if (head.StartsWith("PK\x03\x04"u8) || head.StartsWith("PK\x05\x06"u8))
        {
            return Zip(content, extension);
        }

        if (head.StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }))
        {
            // The old container of Office; a new document with a password is wrapped in it as well.
            return Office.TryGetValue(extension, out var locked)
                ? new FileType(ChatFileKind.Document, locked.MediaType, extension, Note: "It is protected with a password.")
                : extension == ".msg" ? Other("application/vnd.ms-outlook", extension, "It is a mail in Outlook's own format. Save it as eml or PDF.")
                : extension is "" or ".doc" or ".dot" or ".xls" or ".xlt" or ".ppt" or ".pps" or ".pot"
                    ? Other("application/x-ole-storage", extension.Length > 0 ? extension : ".doc", "It is in an old Office format. Save it as docx, xlsx or pptx.")
                : Other("application/x-ole-storage", extension);
        }

        if (LooksLikeText(head))
        {
            if (extension == ".eml" || (extension.Length == 0 && hint == "message/rfc822"))
            {
                return new FileType(ChatFileKind.Document, "message/rfc822", ".eml");
            }

            if (TextTypes.TryGetValue(extension, out var known))
            {
                return new FileType(ChatFileKind.Text, known, extension);
            }

            var named = extension.Length == 0 ? TextTypes.FirstOrDefault(t => t.Value == hint) : default;
            return named.Key is null ? new FileType(ChatFileKind.Text, "text/plain", extension.Length > 0 ? extension : ".txt") : new FileType(ChatFileKind.Text, named.Value, named.Key);
        }

        return head.StartsWith("ID3"u8) || (head.Length > 1 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0) ? Other("audio/mpeg", ".mp3")
            : head.StartsWith("OggS"u8) ? Other("audio/ogg", ".ogg")
            : Other("application/octet-stream", extension);
    }

    /// <summary>
    /// A name as it is kept and shown: the last part of a path, without control characters, invisible marks that turn the direction of the text and the characters no
    /// file system takes, at most <see cref="MaxName"/> long with its extension. <paramref name="extension"/> is added when it has none.
    /// </summary>
    public static string CleanName(string? name, string extension = "")
    {
        var text = (name ?? string.Empty).Replace('\\', '/');
        text = Bad().Replace(text[(text.LastIndexOf('/') + 1)..], string.Empty).Trim().TrimEnd('.');
        if (text.Trim('.', ' ').Length == 0)
        {
            text = "file";
        }

        var own = Path.GetExtension(text);
        if (own.Length is < 2 or > 12)
        {
            own = string.Empty;
        }

        if (own.Length == 0 && extension.Length > 0)
        {
            text += extension;
            own = extension;
        }

        if (text.Length > MaxName)
        {
            text = text[..(MaxName - own.Length)];
            text = (char.IsHighSurrogate(text[^1]) ? text[..^1] : text) + own;
        }

        return text;
    }

    private static FileType Other(string mediaType, string extension, string? note = null)
        => new(ChatFileKind.Other, mediaType, extension, Note: note ?? "MatAi cannot read this kind of file.");

    private static FileType Zip(Stream? content, string extension)
    {
        try
        {
            if (content is not null)
            {
                content.Position = 0;
                using var zip = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
                foreach (var (ending, (entry, mediaType)) in Office)
                {
                    if (zip.GetEntry(entry) is not null)
                    {
                        return new FileType(ChatFileKind.Document, mediaType, ending);
                    }
                }

                if (zip.GetEntry("mimetype") is { Length: < 200 } mime)
                {
                    using var reader = new StreamReader(mime.Open());
                    var buffer = new char[200];
                    var type = new string(buffer, 0, reader.ReadBlock(buffer)).Trim();
                    if (OpenDocument.FirstOrDefault(o => o.Value == type) is { Key: { } odf })
                    {
                        return new FileType(ChatFileKind.Document, type, odf);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            var broken = Office.TryGetValue(extension, out var o) ? o.MediaType : OpenDocument.GetValueOrDefault(extension);
            return broken is null
                ? Other("application/zip", extension.Length > 0 ? extension : ".zip", "The file is broken.")
                : new FileType(ChatFileKind.Document, broken, extension, Note: "The file is broken, so its text cannot be read.");
        }

        return Other("application/zip", extension.Length > 0 ? extension : ".zip");
    }

    /// <summary>Text: a byte order mark, or no zero byte and hardly any control character.</summary>
    private static bool LooksLikeText(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) || head.StartsWith(new byte[] { 0xFF, 0xFE }) || head.StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            return true;
        }

        var odd = 0;
        foreach (var b in head)
        {
            if (b == 0)
            {
                return false;
            }

            if (b < 32 && b is not (9 or 10 or 12 or 13 or 27))
            {
                odd++;
            }
        }

        return odd <= head.Length / 200;
    }

    [GeneratedRegex(@"[\p{Cc}\p{Zl}\p{Zp}<>:""|?*\u200B-\u200F\u202A-\u202E\u2060-\u2069\uFEFF]")]
    private static partial Regex Bad();
}
