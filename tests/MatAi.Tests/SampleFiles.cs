using System.IO.Compression;
using System.Text;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MatAi.Tests;

/// <summary>Small real files, made here: pictures (with an EXIF block that turns them and names a place), PDFs, office documents.</summary>
public static class SampleFiles
{
    private const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
    private const string R = "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";

    /// <summary>A picture whose left half is red and right half blue.</summary>
    public static byte[] Picture(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png, bool transparent = false)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, transparent ? SKAlphaType.Premul : SKAlphaType.Opaque));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(transparent ? SKColors.Transparent : SKColors.Blue);
        using var red = new SKPaint { Color = SKColors.Red };
        canvas.DrawRect(0, 0, width / 2f, height, red);
        canvas.Flush();
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>A JPEG as a phone writes it: the pixels lie, orientation 6 stands them up, and a GPS block says where (51 degrees north).</summary>
    public static byte[] PhoneJpeg(int width, int height, ushort orientation = 6)
    {
        var tiff = new List<byte>();
        void Short(int v) => tiff.AddRange([(byte)(v >> 8), (byte)v]);
        void Long(int v) => tiff.AddRange([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
        tiff.AddRange("MM\0*"u8.ToArray());
        Long(8);
        Short(2);
        // Orientation.
        Short(0x0112); Short(3); Long(1); Short(orientation); Short(0);
        // The GPS block, right after this directory.
        Short(0x8825); Short(4); Long(1); Long(38);
        Long(0);
        Short(2);
        // GPSLatitudeRef "N", GPSLatitude 51.
        Short(1); Short(2); Long(2); tiff.AddRange("N\0\0\0"u8.ToArray());
        Short(2); Short(5); Long(3); Long(68);
        Long(0);
        foreach (var v in new[] { 51, 1, 30, 1, 0, 1 })
        {
            Long(v);
        }

        var exif = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var jpeg = Picture(width, height, SKEncodedImageFormat.Jpeg);
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)((exif.Length + 2) >> 8), (byte)(exif.Length + 2), .. exif, .. jpeg[2..]];
    }

    /// <summary>A PDF with a line of text on each page.</summary>
    public static byte[] Pdf(params string[] pages)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var text in pages)
        {
            var page = builder.AddPage(PageSize.A4);
            if (text.Length > 0)
            {
                page.AddText(text, 12, new PdfPoint(50, 700), font);
            }
        }

        return builder.Build();
    }

    /// <summary>A scan: a page that is only a picture.</summary>
    public static byte[] ScanPdf()
    {
        using var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4).AddJpeg(Picture(200, 300, SKEncodedImageFormat.Jpeg), new PdfRectangle(20, 20, 400, 600));
        return builder.Build();
    }

    public static byte[] Zip(params (string Name, string Content)[] entries) => Zip(entries.Select(e => (e.Name, Encoding.UTF8.GetBytes(e.Content))).ToArray());

    public static byte[] Zip((string Name, byte[] Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(content);
            }
        }

        return stream.ToArray();
    }

    public static byte[] Docx(string body) => Zip(("word/document.xml", $"<w:document {W}><w:body>{body}</w:body></w:document>"));

    public static string Paragraph(string text) => $"<w:p><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    /// <summary>A sheet "Offer" with a name, an amount, a date, and a gap before the last cell.</summary>
    public static byte[] Xlsx() => Zip(
        ("xl/workbook.xml", $"<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" {R}><sheets><sheet name=\"Offer\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
        ("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"worksheets/sheet1.xml\"/></Relationships>"),
        ("xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>Screws</t></si><si><r><t>two </t></r><r><t>parts</t></r></si></sst>"),
        ("xl/styles.xml", "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/></cellXfs></styleSheet>"),
        ("xl/worksheets/sheet1.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\"><v>12.5</v></c>"
            + "<c r=\"C1\" s=\"1\"><v>46022</v></c><c r=\"E1\" t=\"s\"><v>1</v></c></row></sheetData></worksheet>"));

    public static byte[] Pptx() => Zip(
        ("ppt/presentation.xml", $"<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" {R}><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/><p:sldId id=\"257\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
        ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Target=\"slides/slide1.xml\"/><Relationship Id=\"rId2\" Target=\"slides/slide2.xml\"/></Relationships>"),
        ("ppt/slides/slide1.xml", Slide("shown second")),
        ("ppt/slides/slide2.xml", Slide("shown first")));

    public static byte[] Odt(string text) => Zip(
        ("mimetype", "application/vnd.oasis.opendocument.text"),
        ("content.xml", "<office:document-content xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:text=\"urn:oasis:names:tc:opendocument:xmlns:text:1.0\"><office:body><office:text>"
            + $"<text:p>{text}</text:p></office:text></office:body></office:document-content>"));

    private static string Slide(string text) => "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:p><a:r><a:t>" + text + "</a:t></a:r></a:p></p:sld>";
}
