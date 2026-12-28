using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using MatAi.Core.Connectors.Web;
using MatAi.Core.Entities;
using MimeKit;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace MatAi.Core.Files;

/// <summary>The text of a file; null when it cannot be read, with the reason in <paramref name="Note"/> (also what was left out of a long one).</summary>
/// <param name="PicturePages">The pages of a PDF with text that are (nearly) only a picture: a model that sees should get the PDF itself too. 0 when it has too many pages for that.</param>
public sealed record ExtractedText(string? Text, string? Note = null, int PicturePages = 0);

/// <summary>The caps of the text extraction: a file from outside must not cost more than this.</summary>
public sealed record TextLimits
{
    public static readonly TextLimits Default = new();

    public int MaxChars { get; init; } = 2_000_000;

    /// <summary>The files inside an office document (a zip).</summary>
    public int MaxEntries { get; init; } = 10_000;

    /// <summary>The bytes an office document may unpack to, counted while it is read (never what the zip says of itself).</summary>
    public long MaxUnpacked { get; init; } = 100L * 1024 * 1024;

    public int MaxPages { get; init; } = 2000;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The text of a file for a model: a PDF (PdfPig), office documents (their zip read with an <see cref="XmlReader"/>, no macro, no external part, no DTD), a mail,
/// HTML and plain text. A file that is broken, encrypted or too large never throws: it answers without text and with a note for the person.
/// </summary>
public static partial class FileText
{
    private const string Html = "text/html";
    private const string Broken = "The file is broken, so its text cannot be read.";

    /// <summary>The most pages of a PDF a provider takes whole.</summary>
    private const int MaxShownPages = 100;

    /// <summary>A page with a picture over half of it and fewer characters than this (the stamp of a scanner app, a page number) is a picture.</summary>
    private const int MaxCaption = 100;

    /// <summary>Two at a time: a large document takes a core and some memory.</summary>
    private static readonly SemaphoreSlim Slots = new(2);

    static FileText()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    /// <summary>The text of the file at <paramref name="path"/>: plain text here, whatever needs a parser in a process of its own (<see cref="FileReader"/>) within the timeout.</summary>
    public static async Task<ExtractedText> ExtractAsync(string path, FileType type, TextLimits? limits = null, CancellationToken ct = default)
    {
        limits ??= TextLimits.Default;
        if (type.Note is not null || type.Kind is ChatFileKind.Image or ChatFileKind.Other)
        {
            return new ExtractedText(null, type.Note);
        }

        await Slots.WaitAsync(ct);
        try
        {
            if (type.Kind != ChatFileKind.Text || type.MediaType == Html)
            {
                return await FileReader.ReadAsync(path, type, limits, ct);
            }

            return await Task.Run(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return Extract(stream, type, limits, ct);
            }, ct);
        }
        finally
        {
            Slots.Release();
        }
    }

    /// <summary>The text of a file by its type; only a cancellation throws.</summary>
    public static ExtractedText Extract(Stream stream, FileType type, TextLimits limits, CancellationToken ct = default)
    {
        try
        {
            stream.Position = 0;
            var text = new CappedText(limits.MaxChars);
            string? note = null;
            var pictures = 0;
            try
            {
                note = type.Extension switch
                {
                    _ when type.Kind == ChatFileKind.Pdf => Pdf(stream, text, limits, out pictures, ct),
                    ".docx" => Docx(new Package(stream, limits, ct), text),
                    ".xlsx" => Xlsx(new Package(stream, limits, ct), text),
                    ".pptx" => Pptx(new Package(stream, limits, ct), text),
                    ".odt" or ".ods" or ".odp" => OpenDocument(new Package(stream, limits, ct), text),
                    ".eml" => Mail(stream, text, ct),
                    _ => Plain(stream, type, text, limits),
                };
            }
            catch (FullException)
            {
                // The cap of the characters: what is there counts.
            }

            var result = text.ToString();
            return new ExtractedText(result, text.Full ? $"Only its first {limits.MaxChars.ToString("N0", CultureInfo.InvariantCulture)} characters are read." : note, pictures);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TooLargeException ex)
        {
            return new ExtractedText(null, ex.Message);
        }
        catch (OutOfMemoryException)
        {
            return new ExtractedText(null, FileReader.TooMuch);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new ExtractedText(null, "It is protected with a password.");
        }
        catch (Exception)
        {
            // A file from outside can break a parser in any way; the person hears that it is broken, not how.
            return new ExtractedText(null, Broken);
        }
    }

    /// <summary>Bytes as text: by their byte order mark, else UTF-8 when they are, else Windows-1252.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes, bool cut = false)
    {
        if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            return Encoding.UTF8.GetString(bytes[3..]);
        }

        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE }))
        {
            return Encoding.Unicode.GetString(bytes[2..(bytes.Length - (bytes.Length % 2))]);
        }

        if (bytes.StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            return Encoding.BigEndianUnicode.GetString(bytes[2..(bytes.Length - (bytes.Length % 2))]);
        }

        if (cut)
        {
            // The cut may be inside a character: back to its first byte.
            var end = bytes.Length;
            for (var i = 1; i <= Math.Min(4, bytes.Length); i++)
            {
                if ((bytes[^i] & 0xC0) != 0x80)
                {
                    end = bytes[^i] >= 0xC0 ? bytes.Length - i : bytes.Length;
                    break;
                }
            }

            bytes = bytes[..end];
        }

        return System.Text.Unicode.Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : Encoding.GetEncoding(1252).GetString(bytes);
    }

    // ------------------------------------------------------------------ plain text, HTML, a mail

    private static string? Plain(Stream stream, FileType type, CappedText text, TextLimits limits)
    {
        // At most four bytes a character; what is beyond would be cut anyway.
        var max = (int)Math.Min(stream.Length, (limits.MaxChars * 4L) + 4);
        var bytes = new byte[max];
        stream.ReadExactly(bytes);
        var content = Decode(bytes, max < stream.Length).Replace("\r\n", "\n").Replace("\0", string.Empty);
        text.Append(type.MediaType == Html ? OfHtml(content) : content);
        return null;
    }

    private static string OfHtml(string html) => HtmlText.ToText(html) is var text && text == HtmlText.TooMany ? throw new TooLargeException(text) : text;

    private static string? Mail(Stream stream, CappedText text, CancellationToken ct)
    {
        var mail = MimeMessage.Load(stream, ct);
        text.Append($"From: {mail.From}\nTo: {mail.To}\n{(mail.Cc.Count > 0 ? $"Cc: {mail.Cc}\n" : string.Empty)}Date: {mail.Date:yyyy-MM-dd HH:mm zzz}\nSubject: {mail.Subject}\n\n");
        text.Append(mail.TextBody ?? (mail.HtmlBody is { } html ? OfHtml(html) : string.Empty));
        var attachments = mail.Attachments.Select(a => a.ContentDisposition?.FileName ?? a.ContentType.Name ?? a.ContentType.MimeType).ToList();
        if (attachments.Count > 0)
        {
            text.Append("\n\nAttachments (not read): " + string.Join(", ", attachments));
        }

        return null;
    }

    // ------------------------------------------------------------------ PDF

    private static string? Pdf(Stream stream, CappedText text, TextLimits limits, out int pictures, CancellationToken ct)
    {
        pictures = 0;
        using var pdf = PdfDocument.Open(stream, new ParsingOptions { UseLenientParsing = true });
        var pages = new List<string>();
        var length = 0;
        var failed = 0;
        var scanned = new List<int>();
        for (var n = 1; n <= Math.Min(pdf.NumberOfPages, limits.MaxPages) && length <= limits.MaxChars; n++)
        {
            ct.ThrowIfCancellationRequested();
            var page = string.Empty;
            try
            {
                var content = pdf.GetPage(n);
                page = ContentOrderTextExtractor.GetText(content).Trim();
                if (page.Length < MaxCaption && IsPicture(content))
                {
                    scanned.Add(n);
                }
            }
            catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
            {
                // One broken page does not cost the others.
                failed++;
            }

            pages.Add(page);
            length += page.Length;
        }

        if (length == 0)
        {
            // No text at all: a scan. The empty text says so (ChatFile.IsScan), the marks of the pages would hide it.
            if (failed > 0)
            {
                throw new InvalidDataException("No page could be read.");
            }

            return "The PDF holds pictures of pages, no text.";
        }

        for (var i = 0; i < pages.Count; i++)
        {
            var mark = scanned.Contains(i + 1) ? $"[Page {i + 1}: a picture, only this text beside it]" : $"[Page {i + 1}]";
            text.Append(pdf.NumberOfPages > 1 || scanned.Count > 0 ? $"{mark}\n{pages[i]}\n\n" : pages[i]);
        }

        var notes = new List<string>();
        if (scanned.Count > 0)
        {
            pictures = pdf.NumberOfPages <= MaxShownPages ? scanned.Count : 0;
            notes.Add(scanned.Count == pdf.NumberOfPages ? "Its pages are pictures with hardly any text."
                : $"{(scanned.Count == 1 ? "Page" : "Pages")} {string.Join(", ", scanned.Take(10))}{(scanned.Count > 10 ? $" and {scanned.Count - 10} more" : string.Empty)} {(scanned.Count == 1 ? "is a picture" : "are pictures")} without text.");
        }

        if (failed > 0)
        {
            notes.Add($"{failed} of its {pdf.NumberOfPages} pages could not be read.");
        }

        if (pdf.NumberOfPages > limits.MaxPages)
        {
            notes.Add($"Only its first {limits.MaxPages} pages are read.");
        }

        return notes.Count > 0 ? string.Join(' ', notes) : null;
    }

    /// <summary>A picture covers at least half of the page.</summary>
    private static bool IsPicture(UglyToad.PdfPig.Content.Page page)
        => page.NumberOfImages > 0 && page.GetImages().Any(i => Math.Abs(i.BoundingBox.Width * i.BoundingBox.Height) >= page.Width * page.Height / 2);

    // ------------------------------------------------------------------ Office (a zip of XML)

    private static string? Docx(Package package, CappedText text)
    {
        foreach (var part in new[] { "word/document.xml", "word/footnotes.xml", "word/endnotes.xml" })
        {
            using var xml = package.Open(part);
            if (xml is null)
            {
                continue;
            }

            var cells = 0;
            while (Next(xml, package))
            {
                var end = xml.NodeType == XmlNodeType.EndElement;
                switch (xml.LocalName)
                {
                    case "Fallback" when !end:
                        // The same content once more for old programs.
                        Skip(xml);
                        break;
                    case "t" when !end:
                        text.Append(Content(xml));
                        break;
                    case "tab" when !end && xml.AttributeCount == 0:
                        text.Append("\t");
                        break;
                    case "br" or "cr" when !end:
                        text.Append(cells > 0 ? " " : "\n");
                        break;
                    case "p" when end || xml.IsEmptyElement:
                        text.Append(cells > 0 ? " " : "\n");
                        break;
                    case "tc":
                        cells += end ? -1 : xml.IsEmptyElement ? 0 : 1;
                        if (end)
                        {
                            text.TrimSpace();
                            text.Append("\t");
                        }

                        break;
                    case "tr" when end:
                        text.Append(cells > 0 ? " " : "\n");
                        break;
                }
            }
        }

        return null;
    }

    private static string? Pptx(Package package, CappedText text)
    {
        var slides = References(package, "ppt/presentation.xml", "sldId").Select(r => r.Target).ToList();
        for (var i = 0; i < slides.Count; i++)
        {
            using var xml = package.Open(slides[i]);
            if (xml is null)
            {
                continue;
            }

            text.Append($"[Slide {i + 1}]\n");
            while (Next(xml, package))
            {
                if (xml.LocalName == "Fallback" && xml.NodeType == XmlNodeType.Element)
                {
                    Skip(xml);
                }
                else if (xml.LocalName == "t" && xml.NodeType == XmlNodeType.Element)
                {
                    text.Append(Content(xml));
                }
                else if ((xml.LocalName == "p" && xml.NodeType == XmlNodeType.EndElement) || (xml.LocalName == "br" && xml.NodeType == XmlNodeType.Element))
                {
                    text.Append("\n");
                }
            }

            text.Append("\n");
        }

        return null;
    }

    private static string? Xlsx(Package package, CappedText text)
    {
        var shared = SharedStrings(package);
        var dates = DateStyles(package, out var from1904);
        foreach (var (name, target) in References(package, "xl/workbook.xml", "sheet"))
        {
            using var xml = package.Open(target);
            if (xml is null)
            {
                continue;
            }

            text.Append($"[Sheet {name}]\n");
            var column = 0;
            var at = 0;
            string? type = null;
            var date = false;
            var value = string.Empty;
            while (Next(xml, package))
            {
                var end = xml.NodeType == XmlNodeType.EndElement;
                switch (xml.LocalName)
                {
                    case "row" when !end:
                        column = 0;
                        at = 0;
                        break;
                    case "row":
                        text.Append("\n");
                        break;
                    case "c" when !end:
                        type = xml.GetAttribute("t");
                        date = type is null or "n" && int.TryParse(xml.GetAttribute("s"), out var style) && dates.Contains(style);
                        at = ColumnOf(xml.GetAttribute("r")) ?? at + 1;
                        value = string.Empty;
                        break;
                    case "v" or "t" when !end:
                        value += Content(xml);
                        break;
                    case "c" when value.Length > 0:
                        // Empty cells before it keep their place (a gap of a wide sheet is shortened).
                        text.Append(new string('\t', Math.Clamp(at - Math.Max(column, 1), 0, 50)));
                        column = at;
                        text.Append(type switch
                        {
                            "s" => int.TryParse(value, out var index) && index >= 0 && index < shared.Count ? shared[index] : string.Empty,
                            "b" => value == "1" ? "TRUE" : "FALSE",
                            _ when date => Date(value, from1904),
                            _ => value.Replace('\n', ' '),
                        });
                        break;
                }
            }

            text.Append("\n");
        }

        return null;
    }

    private static string? OpenDocument(Package package, CappedText text)
    {
        using (var manifest = package.Open("META-INF/manifest.xml"))
        {
            while (manifest is not null && Next(manifest, package))
            {
                if (manifest.LocalName == "encryption-data")
                {
                    throw new TooLargeException("It is protected with a password.");
                }
            }
        }

        using var xml = package.Open("content.xml") ?? throw new InvalidDataException("No content.");
        var cells = 0;
        var slide = 0;
        while (xml.Read())
        {
            package.Step();
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace)
            {
                text.Append(xml.Value);
                continue;
            }

            if (xml.NodeType is not (XmlNodeType.Element or XmlNodeType.EndElement))
            {
                continue;
            }

            var end = xml.NodeType == XmlNodeType.EndElement;
            switch (xml.LocalName)
            {
                case "automatic-styles" or "font-face-decls" or "tracked-changes" when !end:
                    Skip(xml);
                    break;
                case "table" when !end && xml.GetAttribute("name", xml.NamespaceURI) is { Length: > 0 } name:
                    text.Append($"[Table {name}]\n");
                    break;
                case "page" when !end:
                    text.Append($"[Slide {++slide}]\n");
                    break;
                case "p" or "h" when end || xml.IsEmptyElement:
                    text.Append(cells > 0 ? " " : "\n");
                    break;
                case "tab" when !end:
                    text.Append("\t");
                    break;
                case "s" when !end:
                    text.Append(" ");
                    break;
                case "line-break" when !end:
                    text.Append(cells > 0 ? " " : "\n");
                    break;
                case "table-cell" or "covered-table-cell" when !end:
                    if (xml.IsEmptyElement)
                    {
                        // An empty cell; the thousands that fill a row up to its end stay out.
                        var repeated = int.TryParse(xml.GetAttribute("number-columns-repeated", xml.NamespaceURI), out var r) ? r : 1;
                        text.Append(repeated > 50 ? string.Empty : new string('\t', repeated));
                    }
                    else
                    {
                        cells++;
                    }

                    break;
                case "table-cell" or "covered-table-cell":
                    cells--;
                    text.TrimSpace();
                    text.Append("\t");
                    break;
                case "table-row" when end:
                    text.Append("\n");
                    break;
            }
        }

        return null;
    }

    /// <summary>The parts a workbook or a presentation names, in its order: the name of a sheet and the path of its part.</summary>
    private static List<(string Name, string Target)> References(Package package, string part, string element)
    {
        var folder = part[..(part.LastIndexOf('/') + 1)];
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var rels = package.Open(folder + "_rels/" + part[folder.Length..] + ".rels"))
        {
            while (rels is not null && Next(rels, package))
            {
                if (rels.LocalName == "Relationship" && rels.NodeType == XmlNodeType.Element && rels.GetAttribute("Id") is { } id && rels.GetAttribute("Target") is { } target
                    && rels.GetAttribute("TargetMode") != "External")
                {
                    targets[id] = target.StartsWith('/') ? target[1..] : folder + target;
                }
            }
        }

        var result = new List<(string, string)>();
        using var xml = package.Open(part) ?? throw new InvalidDataException("No " + part);
        while (Next(xml, package))
        {
            if (xml.LocalName == element && xml.NodeType == XmlNodeType.Element
                && xml.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships") is { } id && targets.TryGetValue(id, out var target))
            {
                result.Add((xml.GetAttribute("name") ?? string.Empty, target));
            }
        }

        return result;
    }

    private static List<string> SharedStrings(Package package)
    {
        var result = new List<string>();
        using var xml = package.Open("xl/sharedStrings.xml");
        var current = new StringBuilder();
        while (xml is not null && Next(xml, package))
        {
            if (xml.LocalName == "rPh" && xml.NodeType == XmlNodeType.Element)
            {
                Skip(xml);
            }
            else if (xml.LocalName == "t" && xml.NodeType == XmlNodeType.Element)
            {
                current.Append(Content(xml));
            }
            else if (xml.LocalName == "si" && (xml.NodeType == XmlNodeType.EndElement || xml.IsEmptyElement))
            {
                result.Add(current.Replace('\n', ' ').ToString());
                current.Clear();
            }
        }

        return result;
    }

    /// <summary>The cell formats that are dates (Excel keeps a date as a number).</summary>
    private static HashSet<int> DateStyles(Package package, out bool from1904)
    {
        from1904 = false;
        using (var workbook = package.Open("xl/workbook.xml"))
        {
            while (workbook is not null && Next(workbook, package))
            {
                if (workbook.LocalName == "workbookPr" && workbook.NodeType == XmlNodeType.Element)
                {
                    from1904 = workbook.GetAttribute("date1904") is "1" or "true";
                    break;
                }
            }
        }

        var result = new HashSet<int>();
        var formats = new HashSet<int>(Enumerable.Range(14, 9).Concat([45, 46, 47]));
        using var xml = package.Open("xl/styles.xml");
        var inCells = false;
        var n = 0;
        while (xml is not null && Next(xml, package))
        {
            var start = xml.NodeType == XmlNodeType.Element;
            if (xml.LocalName == "numFmt" && start && int.TryParse(xml.GetAttribute("numFmtId"), out var id)
                && NotAFormat().Replace(xml.GetAttribute("formatCode") ?? string.Empty, string.Empty).IndexOfAny(['y', 'Y', 'd', 'D', 'h', 'H']) >= 0)
            {
                formats.Add(id);
            }
            else if (xml.LocalName == "cellXfs")
            {
                inCells = start;
            }
            else if (xml.LocalName == "xf" && start && inCells)
            {
                if (int.TryParse(xml.GetAttribute("numFmtId"), out var used) && formats.Contains(used))
                {
                    result.Add(n);
                }

                n++;
            }
        }

        return result;
    }

    private static string Date(string value, bool from1904)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var days) || days is < 0 or > 2_900_000)
        {
            return value;
        }

        var time = DateTime.FromOADate(Math.Round((from1904 ? days + 1462 : days) * 86400) / 86400);
        return days < 1 ? time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : time.ToString(time.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>The column of a cell's address (<c>C7</c> is 3).</summary>
    private static int? ColumnOf(string? address)
    {
        var column = 0;
        foreach (var c in address ?? string.Empty)
        {
            if (c is < 'A' or > 'Z' || column > 20_000)
            {
                break;
            }

            column = (column * 26) + (c - 'A' + 1);
        }

        return column == 0 ? null : column;
    }

    /// <summary>The next start or end of an element.</summary>
    private static bool Next(XmlReader xml, Package package)
    {
        while (xml.Read())
        {
            package.Step();
            if (xml.NodeType is XmlNodeType.Element or XmlNodeType.EndElement)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The text of the element the reader is on; it then stands on the element's end.</summary>
    private static string Content(XmlReader xml)
    {
        if (xml.IsEmptyElement)
        {
            return string.Empty;
        }

        var depth = xml.Depth;
        var text = new StringBuilder();
        while (xml.Read() && xml.Depth > depth)
        {
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                text.Append(xml.Value);
            }
        }

        return text.ToString();
    }

    /// <summary>Over the element the reader is on; it then stands on the element's end.</summary>
    private static void Skip(XmlReader xml)
    {
        var depth = xml.Depth;
        while (!xml.IsEmptyElement && xml.Read() && xml.Depth > depth)
        {
        }
    }

    /// <summary>Quoted texts, colours and conditions of a number format, which may hold any letter.</summary>
    [GeneratedRegex(@"""[^""]*""|\[[^\]]*\]|\\.")]
    private static partial Regex NotAFormat();

    /// <summary>The parts of an office document; what they unpack to is counted together.</summary>
    private sealed class Package
    {
        private readonly ZipArchive _zip;
        private readonly TextLimits _limits;
        private readonly CancellationToken _ct;
        private long _unpacked;
        private int _steps;

        public Package(Stream stream, TextLimits limits, CancellationToken ct)
        {
            _zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            _limits = limits;
            _ct = ct;
            if (_zip.Entries.Count > limits.MaxEntries)
            {
                throw new TooLargeException("It holds too many parts to be read.");
            }
        }

        public XmlReader? Open(string part)
            => _zip.GetEntry(part) is { } entry
                ? XmlReader.Create(new CountedStream(entry.Open(), this), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true })
                : null;

        /// <summary>Looks at the timeout now and then.</summary>
        public void Step()
        {
            if ((++_steps & 0xFFF) == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }
        }

        private void Count(int bytes)
        {
            _ct.ThrowIfCancellationRequested();
            if ((_unpacked += bytes) > _limits.MaxUnpacked)
            {
                throw new TooLargeException("Unpacked it is too large to be read.");
            }
        }

        private sealed class CountedStream(Stream inner, Package package) : Stream
        {
            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = inner.Read(buffer, offset, count);
                package.Count(n);
                return n;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    /// <summary>The text as it grows, up to its cap.</summary>
    private sealed class CappedText(int max)
    {
        private readonly StringBuilder _text = new();

        public bool Full { get; private set; }

        public void Append(string text)
        {
            var room = max - _text.Length;
            if (text.Length <= room)
            {
                _text.Append(text);
                return;
            }

            _text.Append(text, 0, room);
            if (_text.Length > 0 && char.IsHighSurrogate(_text[^1]))
            {
                _text.Length--;
            }

            Full = true;
            throw new FullException();
        }

        /// <summary>The space the last paragraph of a cell left behind.</summary>
        public void TrimSpace()
        {
            while (_text.Length > 0 && _text[^1] == ' ')
            {
                _text.Length--;
            }
        }

        public override string ToString() => _text.ToString().Trim();
    }

    private sealed class FullException : Exception;

    /// <summary>A document that is not read, with the reason for the person.</summary>
    private sealed class TooLargeException(string message) : Exception(message);
}
