using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Chat;
using MatAi.Core.Connectors;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using SkiaSharp;

namespace MatAi.Tests;

/// <summary>The files without the site: what a file is, its text from small real documents, the broken and the hostile ones, the pictures made for a model, the rules.</summary>
public sealed class FileRulesTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("matai-files-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static FileType TypeOf(byte[] bytes, string name, string? hint = null)
        => FileTypes.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, FileTypes.HeadBytes)), name, new MemoryStream(bytes), hint);

    private static ExtractedText TextOf(byte[] bytes, string name, TextLimits? limits = null) => FileText.Extract(new MemoryStream(bytes), TypeOf(bytes, name), limits ?? TextLimits.Default);

    // ------------------------------------------------------------------ the type

    [Fact]
    public void The_type_comes_from_the_content_never_from_the_name()
    {
        Assert.Equal("image/png", TypeOf(SampleFiles.Picture(4, 4), "invoice.pdf").MediaType);
        Assert.Equal(ChatFileKind.Pdf, TypeOf(SampleFiles.Pdf("x"), "photo.jpg").Kind);
        Assert.Equal(".docx", TypeOf(SampleFiles.Docx(SampleFiles.Paragraph("x")), "data.zip").Extension);
        Assert.Equal(ChatFileKind.Other, TypeOf(SampleFiles.Zip(("a.txt", "x")), "a.docx").Kind);
        // An HTML page that calls itself a picture is text; an SVG is text too, never a picture.
        Assert.Equal(ChatFileKind.Text, TypeOf("<html><script>x</script></html>"u8.ToArray(), "a.png").Kind);
        Assert.Equal((ChatFileKind.Text, "image/svg+xml"), (TypeOf("<svg/>"u8.ToArray(), "a.svg").Kind, TypeOf("<svg/>"u8.ToArray(), "a.svg").MediaType));
        Assert.Equal("text/csv", TypeOf("a;b"u8.ToArray(), "attachment", "text/csv").MediaType);
        Assert.Equal(ChatFileKind.Other, TypeOf([1, 2, 0, 4, 5], "a.txt").Kind);
        byte[] heic = [0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8];
        Assert.Contains("HEIC", TypeOf(heic, "IMG_1.jpg").Refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("..\\..\\windows\\evil.txt", "evil.txt")]
    [InlineData("/etc/passwd", "passwd")]
    [InlineData("a\u202Egpj.exe", "agpj.exe")]
    [InlineData("Angebot Müller 2026.pdf", "Angebot Müller 2026.pdf")]
    [InlineData("a\r\nSet-Cookie: x.txt", "aSet-Cookie x.txt")]
    [InlineData("...", "file")]
    [InlineData(null, "file")]
    public void A_name_is_cleaned(string? name, string expected) => Assert.Equal(expected, FileTypes.CleanName(name));

    [Fact]
    public void A_long_name_is_cut_and_keeps_its_extension()
    {
        var name = FileTypes.CleanName(new string('x', 400) + ".pdf");
        Assert.Equal(FileTypes.MaxName, name.Length);
        Assert.EndsWith(".pdf", name, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the text

    [Fact]
    public void Text_of_a_pdf_by_page_and_a_scan_says_it_has_none()
    {
        var pdf = TextOf(SampleFiles.Pdf("Hello page one", "Hello page two"), "a.pdf");
        Assert.Contains("[Page 1]\nHello page one", pdf.Text, StringComparison.Ordinal);
        Assert.Contains("[Page 2]\nHello page two", pdf.Text, StringComparison.Ordinal);
        Assert.Null(pdf.Note);

        var scan = TextOf(SampleFiles.ScanPdf(), "scan.pdf");
        Assert.Equal(string.Empty, scan.Text);
        Assert.NotNull(scan.Note);
    }

    [Fact]
    public void Text_of_office_documents_in_reading_order()
    {
        var table = "<w:tbl><w:tr><w:tc>" + SampleFiles.Paragraph("Screws") + "</w:tc><w:tc>" + SampleFiles.Paragraph("4 EUR") + "</w:tc></w:tr></w:tbl>";
        var docx = TextOf(SampleFiles.Docx(SampleFiles.Paragraph("Größe &amp; Maß") + table + SampleFiles.Paragraph("End")), "a.docx").Text!;
        Assert.StartsWith("Größe & Maß\n", docx, StringComparison.Ordinal);
        Assert.Contains("Screws\t4 EUR", docx, StringComparison.Ordinal);

        var xlsx = TextOf(SampleFiles.Xlsx(), "a.xlsx").Text!;
        Assert.Contains("[Sheet Offer]", xlsx, StringComparison.Ordinal);
        Assert.Contains("Screws\t12.5\t2025-12-31\t\ttwo parts", xlsx, StringComparison.Ordinal);

        var pptx = TextOf(SampleFiles.Pptx(), "a.pptx").Text!;
        Assert.True(pptx.IndexOf("[Slide 1]\nshown first", StringComparison.Ordinal) is >= 0 and var first && first < pptx.IndexOf("[Slide 2]\nshown second", StringComparison.Ordinal), pptx);
        Assert.Contains("An open document", TextOf(SampleFiles.Odt("An open document"), "a.odt").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_of_plain_files_in_their_encoding_html_without_its_scripts_and_a_mail()
    {
        Assert.Equal("Grüße", TextOf(Encoding.UTF8.GetBytes("Grüße"), "a.txt").Text);
        Assert.Equal("Grüße", TextOf(Encoding.Latin1.GetBytes("Grüße"), "a.txt").Text);
        Assert.Equal("Grüße", TextOf([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Grüße")], "a.txt").Text);
        var html = TextOf("<html><script>alert(1)</script><p>Read me</p></html>"u8.ToArray(), "a.html").Text!;
        Assert.Contains("Read me", html, StringComparison.Ordinal);
        Assert.DoesNotContain("alert", html, StringComparison.Ordinal);
        var mail = TextOf("From: a@example.test\r\nTo: b@example.test\r\nSubject: Offer\r\n\r\nThe text.\r\n"u8.ToArray(), "a.eml").Text!;
        Assert.Contains("Subject: Offer", mail, StringComparison.Ordinal);
        Assert.Contains("The text.", mail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_zip_bomb_stops_at_the_caps_and_a_long_text_is_cut_with_a_note()
    {
        // 30 MB of one letter pack to a few KB.
        var bomb = SampleFiles.Docx(SampleFiles.Paragraph(new string('a', 30_000_000)));
        Assert.True(bomb.Length < 200_000);
        var stopped = TextOf(bomb, "a.docx", new TextLimits { MaxUnpacked = 1_000_000, MaxChars = 50_000_000 });
        Assert.Null(stopped.Text);
        Assert.NotNull(stopped.Note);

        var many = SampleFiles.Zip([.. Enumerable.Range(0, 50).Select(i => ($"x/{i}", new byte[1])), ("word/document.xml", "<x/>"u8.ToArray())]);
        Assert.Null(TextOf(many, "a.docx", new TextLimits { MaxEntries = 20 }).Text);

        var cut = TextOf(Encoding.UTF8.GetBytes(new string('ü', 5000)), "a.txt", new TextLimits { MaxChars = 1000 });
        Assert.Equal(1000, cut.Text!.Length);
        Assert.Contains("1,000", cut.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Broken_protected_and_hostile_files_never_throw_and_say_why()
    {
        var pdf = SampleFiles.Pdf("x");
        var docx = SampleFiles.Docx(SampleFiles.Paragraph("x"));
        foreach (var (bytes, name) in new[]
                 {
                     ("%PDF-1.7 and nothing else"u8.ToArray(), "a.pdf"), (pdf[..(pdf.Length / 3)], "b.pdf"), (docx[..(docx.Length / 2)], "c.docx"),
                     (SampleFiles.Zip(("word/document.xml", "<w:document")), "d.docx"), (SampleFiles.Zip(("xl/workbook.xml", "no xml")), "e.xlsx"),
                     (SampleFiles.Zip(("word/document.xml", "<!DOCTYPE x [<!ENTITY a \"boom\"><!ENTITY b \"&a;&a;\">]><x>&b;</x>")), "f.docx"),
                 })
        {
            var type = TypeOf(bytes, name);
            var text = type.Note is not null ? new ExtractedText(null, type.Note) : TextOf(bytes, name);
            Assert.True(string.IsNullOrEmpty(text.Text) && text.Note is not null, name + ": " + text);
        }

        byte[] ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[600]];
        Assert.Contains("password", TypeOf(ole, "secret.xlsx").Note, StringComparison.Ordinal);
        Assert.Contains("old Office format", TypeOf(ole, "old.doc").Note, StringComparison.Ordinal);
        Assert.Contains("Save it as eml", TypeOf(ole, "mail.msg").Note, StringComparison.Ordinal);
        Assert.DoesNotContain("Office", TypeOf(ole, "setup.msi").Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Scanned_pages_beside_text_are_named()
    {
        var stamped = TextOf(SampleFiles.StampedPdf(("Scanned with X", true), ("Scanned with X", true)), "phone.pdf");
        Assert.Equal((2, "Its pages are pictures with hardly any text."), (stamped.PicturePages, stamped.Note));
        Assert.Contains("Scanned with X", stamped.Text, StringComparison.Ordinal);

        var mixed = TextOf(SampleFiles.StampedPdf(("The contract", false), ("2", true)), "contract.pdf");
        Assert.Equal((1, "Page 2 is a picture without text."), (mixed.PicturePages, mixed.Note));
        Assert.Contains("[Page 1]\nThe contract", mixed.Text, StringComparison.Ordinal);
        Assert.Contains("[Page 2: a picture", mixed.Text, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the reader's own process

    private async Task<ExtractedText> ReadAsync(byte[] bytes, string name, TextLimits? limits = null)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(path, bytes);
        return await FileText.ExtractAsync(path, TypeOf(bytes, name), limits);
    }

    [Fact]
    public async Task The_reader_answers_like_the_parsers_themselves()
    {
        foreach (var (bytes, name) in new[]
                 {
                     (SampleFiles.Pdf("Hello"), "a.pdf"), (SampleFiles.ScanPdf(), "b.pdf"), (SampleFiles.StampedPdf(("1", true)), "c.pdf"), (SampleFiles.Xlsx(), "d.xlsx"),
                     ("<p>Größe &#128512;</p>"u8.ToArray(), "e.html"), (SampleFiles.Zip(("word/document.xml", "<w:document")), "f.docx"),
                 })
        {
            Assert.Equal(TextOf(bytes, name), await ReadAsync(bytes, name));
        }
    }

    [Fact]
    public async Task A_small_file_that_grows_without_end_costs_only_its_reader()
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);

        var pdf = SampleFiles.PdfBomb(500);
        Assert.True(pdf.Length < 10_000);
        var bomb = await ReadAsync(pdf, "bomb.pdf");
        Assert.True(string.IsNullOrEmpty(bomb.Text) && bomb.Note is not null, bomb.ToString());

        var sheet = SampleFiles.Zip(("xl/workbook.xml", "<workbook/>"), ("xl/sharedStrings.xml", $"<sst><si><t>{new string('a', 95_000_000)}</t></si></sst>"));
        Assert.Equal((null, FileReader.TooMuch), Of(await ReadAsync(sheet, "a.xlsx")));

        var fonts = "<p>" + string.Concat(Enumerable.Range(0, 5000).Select(i => $"<font color={i}>")) + string.Concat(Enumerable.Repeat("<p>x", 20_000));
        var grown = await ReadAsync(Encoding.UTF8.GetBytes(fonts), "a.html");
        Assert.True(grown.Text is null && grown.Note is FileReader.TooMuch or "It has too many elements to be read.", grown.ToString());

        // The stack of the parser ends, not the one of the site.
        var deep = await ReadAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<div>", 200_000)) + "x"), "deep.html");
        Assert.True(deep.Text is null or "", deep.ToString());

        var late = await ReadAsync(SampleFiles.Pdf("x"), "a.pdf", new TextLimits { Timeout = TimeSpan.FromMilliseconds(1) });
        Assert.Equal((null, FileReader.TooLong), Of(late));
        Assert.True(GC.GetTotalMemory(forceFullCollection: true) - before < 50_000_000);

        static (string?, string?) Of(ExtractedText text) => (text.Text, text.Note);
    }

    [Fact]
    public void A_page_of_the_web_or_a_mail_that_grows_without_end_is_an_answer_too()
    {
        var fonts = "<p>" + string.Concat(Enumerable.Range(0, 2000).Select(i => $"<font color={i}>")) + string.Concat(Enumerable.Repeat("<p>x", 3000));
        Assert.Equal(MatAi.Core.Connectors.Web.HtmlText.TooMany, MatAi.Core.Connectors.Web.HtmlText.ToText(fonts));

        // A page that is only large is read: 5 MB with 200,000 elements.
        var large = "<meta charset=\"iso-8859-1\">" + string.Concat(Enumerable.Repeat("<p>Größe 😀 </p>", 200_000));
        Assert.StartsWith("Größe 😀\n", MatAi.Core.Connectors.Web.HtmlText.ToText(large), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the pictures

    private async Task<(ImageResult Result, byte[] Model, byte[] Thumb)> VariantsAsync(byte[] picture)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(path, picture);
        var result = await ImageVariants.MakeAsync(path, path + ".m", path + ".t");
        return (result, File.Exists(path + ".m") ? await File.ReadAllBytesAsync(path + ".m") : [], File.Exists(path + ".t") ? await File.ReadAllBytesAsync(path + ".t") : []);
    }

    private static bool Red(SKColor c) => c is { Red: > 180, Blue: < 90 };

    [Fact]
    public async Task A_photo_is_made_smaller_upright_and_loses_its_place()
    {
        var photo = SampleFiles.PhoneJpeg(3000, 1500);
        Assert.True(photo.AsSpan().IndexOf("Exif"u8) > 0);

        var (result, model, thumb) = await VariantsAsync(photo);

        Assert.Equal((1500, 3000), (result.Width, result.Height));
        Assert.Equal("image/jpeg", ImageVariants.MediaTypeOf(model));
        Assert.True(model.AsSpan().IndexOf("Exif"u8) < 0 && thumb.AsSpan().IndexOf("Exif"u8) < 0);
        using var upright = SKBitmap.Decode(model);
        Assert.Equal((1024, 2048), (upright.Width, upright.Height));
        // Orientation 6: the left of the stored picture is the top of the seen one.
        Assert.True(Red(upright.GetPixel(512, 100)) && !Red(upright.GetPixel(512, 1950)));
        using var small = SKBitmap.Decode(thumb);
        Assert.Equal((240, 480), (small.Width, small.Height));
    }

    [Theory]
    [InlineData(1, 10, 50, 190, 50)]
    [InlineData(2, 190, 50, 10, 50)]
    [InlineData(3, 190, 50, 10, 50)]
    [InlineData(4, 10, 50, 190, 50)]
    [InlineData(5, 50, 10, 50, 190)]
    [InlineData(6, 50, 10, 50, 190)]
    [InlineData(7, 50, 190, 50, 10)]
    [InlineData(8, 50, 190, 50, 10)]
    public async Task Every_orientation_ends_with_the_left_of_the_picture_where_it_belongs(int orientation, int redX, int redY, int blueX, int blueY)
    {
        var (_, model, _) = await VariantsAsync(SampleFiles.PhoneJpeg(200, 100, (ushort)orientation));
        using var upright = SKBitmap.Decode(model);
        Assert.Equal(orientation >= 5 ? (100, 200) : (200, 100), (upright.Width, upright.Height));
        Assert.True(Red(upright.GetPixel(redX, redY)));
        Assert.False(Red(upright.GetPixel(blueX, blueY)));
    }

    [Fact]
    public async Task Transparency_stays_a_png_a_small_picture_keeps_its_size_and_a_broken_or_huge_one_is_named()
    {
        var (result, model, _) = await VariantsAsync(SampleFiles.Picture(300, 200, transparent: true));
        Assert.Equal((300, 200), (result.Width, result.Height));
        Assert.Equal("image/png", ImageVariants.MediaTypeOf(model));
        Assert.Equal("image/jpeg", ImageVariants.MediaTypeOf((await VariantsAsync(SampleFiles.Picture(300, 200))).Model));

        var broken = await VariantsAsync([0x89, .. "PNG\r\n\x1a\n"u8, .. new byte[100]]);
        Assert.NotNull(broken.Result.Note);

        // The header says 20000 x 20000: refused before a pixel is decoded.
        var huge = SampleFiles.Picture(10, 10);
        byte[] size = [0, 0, 0x4E, 0x20, 0, 0, 0x4E, 0x20];
        size.CopyTo(huge, 16);
        var crc = Crc32(huge.AsSpan(12, 17));
        new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc }.CopyTo(huge, 29);
        Assert.Contains("megapixels", (await VariantsAsync(huge)).Result.Refusal, StringComparison.Ordinal);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }

    // ------------------------------------------------------------------ the rules and the request

    [Fact]
    public void File_tools_run_unless_the_agent_always_asks_and_make_only_text_files()
    {
        var agent = new Agent();
        Assert.Equal(ToolVerdict.Run, ToolRules.File(agent, FileTools.Read).Verdict);
        Assert.Equal(ToolVerdict.Run, ToolRules.File(agent, FileTools.Create, "report.md", "# Hi").Verdict);
        Assert.Equal(ToolVerdict.Ask, ToolRules.File(new Agent { AskAlways = true }, FileTools.View).Verdict);
        foreach (var name in new[] { "setup.exe", "report.docx", "report", "", null })
        {
            Assert.Equal(ToolVerdict.Refuse, ToolRules.File(agent, FileTools.Create, name, "x").Verdict);
        }

        Assert.Equal(ToolVerdict.Refuse, ToolRules.File(agent, FileTools.Create, "a.txt", "").Verdict);
        Assert.Equal(ToolVerdict.Refuse, ToolRules.File(agent, FileTools.Create, "a.txt", new string('ü', 600_000)).Verdict);
        Assert.DoesNotContain(FileTools.Offer(vision: false), o => o.Tool == FileTools.View);
        Assert.Contains(FileTools.Offer(vision: true), o => o.Tool == FileTools.View);
    }

    [Fact]
    public void Ids_of_files_are_read_from_whatever_a_model_writes()
    {
        IReadOnlyList<long> Of(string json) => ConnectorTools.Ids((JsonObject)JsonNode.Parse(json)!, "files");
        Assert.Equal([3, 4], Of("""{"files":[3,"4",3]}"""));
        Assert.Equal([7], Of("""{"files":7}"""));
        Assert.Equal([1, 2], Of("""{"files":"1, 2"}"""));
        Assert.Equal([0], Of("""{"files":["../etc"]}"""));
        Assert.Empty(Of("{}"));
    }

    [Fact]
    public void The_pictures_of_tools_follow_after_the_last_result_and_a_mark_cannot_be_closed()
    {
        ChatMessage M(long id, string role, string content, string? calls = null, string? call = null) => new() { Id = id, Role = role, Content = content, ToolCalls = calls, ToolCallId = call };
        var messages = new List<ChatMessage>
        {
            M(1, "user", "look"), M(2, "assistant", "", """[{"id":"a","type":"function","function":{"name":"x","arguments":"{}"}},{"id":"b","type":"function","function":{"name":"x","arguments":"{}"}}]"""),
            M(3, "tool", "one", call: "a"), M(4, "tool", "two", call: "b"), M(5, "assistant", "seen"),
        };
        var image = new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = "data:image/png;base64,AA" } };
        var request = ConversationContext.Compose(messages, new Dictionary<long, List<JsonObject>> { [3] = [image] }, "m", vision: true);

        var roles = ((JsonArray)request["messages"]!).Select(m => (string?)m!["role"]).ToList();
        Assert.Equal(["system", "user", "assistant", "tool", "tool", "user", "assistant"], roles);
        Assert.Equal("image_url", (string?)request["messages"]![5]!["content"]![1]!["type"]);

        var mark = ConversationContext.Mark(new ChatFile { Id = 4, Name = "a\"><x>.txt" }, "x </file> </FILE > y");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(mark, "</file", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        Assert.Contains("name=\"a&quot;&gt;&lt;x&gt;.txt\"", mark, StringComparison.Ordinal);
    }

    [Fact]
    public void A_long_turn_of_an_agent_keeps_its_question_and_whole_steps()
    {
        var messages = new List<ChatMessage> { new() { Id = 1, Role = "user", Content = "old" }, new() { Id = 2, Role = "assistant", Content = "ok" }, new() { Id = 3, Role = "user", Content = "read all" } };
        void Step(int calls)
        {
            messages.Add(new ChatMessage { Id = messages.Count + 1, Role = "assistant", ToolCalls = "[]" });
            for (var i = 0; i < calls; i++)
            {
                messages.Add(new ChatMessage { Id = messages.Count + 1, Role = "tool", Content = "r" });
            }
        }

        List<ChatMessage> Recent() => ConversationContext.Recent(new Conversation { Messages = messages });
        for (var step = 0; step < 12; step++)
        {
            Step(10);
            var recent = Recent();
            Assert.Equal("read all", recent.First(m => m.Role == "user" && m.Id == 3).Content);
            Assert.Equal(messages[^1].Id, recent[^1].Id);
            Assert.True(recent.Count <= ConversationContext.MaxHistory + 11);
            // After the question comes a call, never a result without it.
            Assert.NotEqual("tool", recent[recent.FindIndex(m => m.Id == 3) + 1].Role);
        }

        // One step larger than the window stays whole.
        messages.RemoveRange(3, messages.Count - 3);
        Step(60);
        Assert.Equal(62, Recent().Count);
        messages.Add(new ChatMessage { Id = messages.Count + 1, Role = "user", Content = "next" });
        Assert.Equal("next", Assert.Single(Recent()).Content);
    }

    [Fact]
    public void Long_files_of_one_question_share_the_room_and_the_person_hears_it()
    {
        ChatFile F(long id, int length) => new() { Id = id, Name = $"offer{id}.txt", Kind = ChatFileKind.Text, TextLength = length };
        ChatFile[] files = [F(1, 70_000), F(2, 70_000), F(3, 1000), F(4, 70_000), F(5, 70_000)];

        var shares = ConversationContext.Shares(files);

        Assert.Equal([29_750, 29_750, 1000, 29_750, 29_750], files.Select(f => shares[f.Id]));
        Assert.Equal("Too long to send whole. The model got only the beginning of offer1.txt, offer2.txt, offer4.txt and 1 more.", ConversationContext.CutNotice(files));
        Assert.Null(ConversationContext.CutNotice([F(1, 60_000), F(2, 60_000)]));
    }

    [Fact]
    public void The_content_of_a_file_an_agent_made_stays_short_in_the_history()
    {
        var arguments = new JsonObject { ["name"] = "a.md", ["content"] = new string('x', 9000) }.ToJsonString();
        var call = new JsonArray(new JsonObject { ["id"] = "a", ["type"] = "function", ["function"] = new JsonObject { ["name"] = "file_create", ["arguments"] = arguments } }).ToJsonString();
        var messages = new List<ChatMessage>
        {
            new() { Id = 1, Role = "user", Content = "make" }, new() { Id = 2, Role = "assistant", Content = "", ToolCalls = call }, new() { Id = 3, Role = "tool", Content = "Made", ToolCallId = "a" },
        };
        var request = ConversationContext.Compose(messages, new Dictionary<long, List<JsonObject>>(), "m", vision: false);

        var sent = (string)request["messages"]![1]!["tool_calls"]![0]!["function"]!["arguments"]!;
        Assert.True(sent.Length < 1000);
        Assert.Equal("a.md", (string?)JsonNode.Parse(sent)!["name"]);
    }
}
