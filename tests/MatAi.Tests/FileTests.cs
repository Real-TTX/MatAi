using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Agents;
using MatAi.Core.Automations;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using MatAi.Core.Files;
using MatAi.Core.Users;
using MatAi.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MatAi.Tests;

/// <summary>
/// The files of the chat with the whole site in memory: they are uploaded, only their person reads them, a question sends them as the model can take them, the
/// history shows them, they go away with everything they belong to (on disk too), and an agent works with them through its tools.
/// </summary>
[Collection(SiteCollection.Name)]
public sealed class FileTests
{
    private readonly AiFactory _site;

    public FileTests(AiFactory site)
    {
        _site = site;
    }

    // ------------------------------------------------------------------ upload and download

    [Fact]
    public async Task An_upload_is_kept_with_its_real_type_and_what_is_not_taken_says_why()
    {
        var (browser, token, _) = await PersonAsync();
        byte[] heic = [ 0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8 ];

        var response = await UploadAsync(browser, token, ("Müller Foto.png", SampleFiles.Picture(900, 600)), ("notes.md", "# Hi"u8.ToArray()), ("IMG.heic", heic), ("empty.txt", []));

        var answer = (JsonObject)JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        var files = answer["files"]!.AsArray();
        Assert.Equal(2, files.Count);
        var picture = (JsonObject)files[0]!;
        Assert.Equal(["id", "name", "kind", "mediaType", "size", "source", "url", "view", "thumb", "width", "height", "scan", "note"], picture.Select(p => p.Key).ToList());
        Assert.Equal(("Müller Foto.png", "image", 900), ((string?)picture["name"], (string?)picture["kind"], (int?)picture["width"]));
        Assert.Equal(("text", null), ((string?)files[1]!["kind"], (string?)files[1]!["thumb"]));
        Assert.Equal(["IMG.heic", "empty.txt"], answer["refused"]!.AsArray().Select(r => (string?)r!["name"]).ToList());
        Assert.Contains("HEIC", (string?)answer["refused"]![0]!["reason"], StringComparison.Ordinal);

        using var thumb = SKBitmap.Decode(await browser.GetByteArrayAsync((string)picture["thumb"]!));
        Assert.Equal(480, thumb.Width);
        var view = await browser.GetAsync((string)picture["view"]!);
        Assert.Equal("image/png", view.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline", view.Content.Headers.ContentDisposition!.DispositionType);
        var policy = view.Headers.GetValues("Content-Security-Policy").Single();
        Assert.StartsWith("sandbox; default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Equal("nosniff", view.Headers.GetValues("X-Content-Type-Options").Single());
        var download = await browser.GetAsync((string)picture["url"]!);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("Müller Foto.png", download.Content.Headers.ContentDisposition.FileNameStar);
    }

    [Fact]
    public async Task What_a_browser_could_run_is_only_a_download()
    {
        var (browser, token, _) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("a.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray()), ("a.html", "<script>alert(1)</script>"u8.ToArray()));
        foreach (var id in ids)
        {
            var view = await browser.GetAsync($"/chat/files/{id}/view");
            Assert.Equal("attachment", view.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("application/octet-stream", view.Content.Headers.ContentType!.MediaType);
            Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/chat/files/{id}/thumb")).StatusCode);
        }
    }

    [Fact]
    public async Task Only_the_person_reads_and_uses_their_files_and_an_upload_needs_the_token_of_the_page()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, _) = await PersonAsync();
        var id = (await IdsAsync(browser, token, ("a.txt", "mine"u8.ToArray()))).Single();

        var (other, otherToken, _) = await PersonAsync();
        var admin = await _site.AdminAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/chat/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/chat/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _site.Browser().GetAsync($"/chat/files/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(other, "/chat/api/files/delete", new JsonObject { ["id"] = id }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(other, "/chat/api/send", new JsonObject { ["model"] = model, ["content"] = "?", ["files"] = new JsonArray(id) }, otherToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await UploadAsync(browser, null, ("a.txt", "x"u8.ToArray()))).StatusCode);

        // Taken back: gone, from the disk too.
        var path = await PathAsync(id);
        Assert.True(File.Exists(path));
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(browser, "/chat/api/files/delete", new JsonObject { ["id"] = id }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/chat/files/{id}")).StatusCode);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task A_file_over_the_cap_is_refused_and_leaves_nothing()
    {
        var (_, _, userId) = await PersonAsync();
        var before = Directory.EnumerateFiles(Path.Combine(_site.DataDir, "files"), "*", SearchOption.AllDirectories).Count();
        var (file, error) = await _site.WithScopeAsync(sp => sp.GetRequiredService<ChatFileService>()
            .SaveAsync(userId, "big.bin", new MemoryStream(new byte[ChatFileService.MaxFileBytes + 1]), new FileOrigin(ChatFileSource.Upload)));
        Assert.Null(file);
        Assert.Contains("25 MB", error, StringComparison.Ordinal);
        Assert.Equal(before, Directory.EnumerateFiles(Path.Combine(_site.DataDir, "files"), "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task A_person_who_used_up_the_room_gets_no_more_in()
    {
        var (_, _, userId) = await PersonAsync();
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            db.ChatFiles.Add(new ChatFile { UserId = userId, Name = "x", MediaType = "x", Sha256 = "x", StorageKey = Guid.NewGuid().ToString("N"), Size = 1, Stored = ChatFileService.MaxPerPerson - 10 });
            await db.SaveChangesAsync();
            var files = sp.GetRequiredService<ChatFileService>();
            // Four bytes, and eight more for its text.
            var saved = await files.SaveAsync(userId, "a.txt", new MemoryStream("four"u8.ToArray()), new FileOrigin(ChatFileSource.Upload));
            Assert.Null(saved.File);
            Assert.Contains("no room left", saved.Error, StringComparison.Ordinal);
            Assert.Equal(9, (await files.SaveAsync(userId, "b.txt", new MemoryStream("abc"u8.ToArray()), new FileOrigin(ChatFileSource.Upload))).File!.Stored);
        });
    }

    [Fact]
    public async Task Uploads_at_the_same_moment_share_the_room()
    {
        var (_, _, userId) = await PersonAsync();
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            db.ChatFiles.Add(new ChatFile { UserId = userId, Name = "x", MediaType = "x", Sha256 = "x", StorageKey = Guid.NewGuid().ToString("N"), Stored = ChatFileService.MaxPerPerson - 14 });
            await db.SaveChangesAsync();
        });
        var saved = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => _site.WithScopeAsync(sp => sp.GetRequiredService<ChatFileService>()
            .SaveAsync(userId, "a.txt", new MemoryStream("four"u8.ToArray()), new FileOrigin(ChatFileSource.Upload)))));
        Assert.Single(saved, s => s.File is not null);
    }

    [Fact]
    public async Task The_files_of_runs_have_a_room_of_their_own_where_the_oldest_make_place()
    {
        var (agent, _) = await AgentAsync(vision: false);
        var (_, _, ownerId) = await PersonAsync(UserRole.Admin);
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var files = sp.GetRequiredService<ChatFileService>();
            async Task<(long Conversation, long File)> RunAsync(AutomationRunStatus status)
            {
                var c = new Conversation { UserId = ownerId, AutomationId = 4711, Title = "run", VirtualModel = agent.VirtualModel, AgentId = agent.Id };
                db.Conversations.Add(c);
                await db.SaveChangesAsync();
                db.AutomationRuns.Add(new AutomationRun { AutomationId = 4711, ConversationId = c.Id, Status = status });
                var file = new ChatFile { UserId = ownerId, ConversationId = c.Id, Name = "x", MediaType = "x", Sha256 = "x", StorageKey = Guid.NewGuid().ToString("N"), Stored = ChatFileService.MaxPerPerson / 4 };
                db.ChatFiles.Add(file);
                await db.SaveChangesAsync();
                return (c.Id, file.Id);
            }

            var waiting = await RunAsync(AutomationRunStatus.Waiting);
            var oldest = await RunAsync(AutomationRunStatus.Done);
            var next = await RunAsync(AutomationRunStatus.Done);
            var now = await RunAsync(AutomationRunStatus.Running);

            Assert.NotNull((await files.SaveAsync(ownerId, "mine.txt", new MemoryStream("x"u8.ToArray()), new FileOrigin(ChatFileSource.Upload))).File);
            Assert.NotNull((await files.SaveAsync(ownerId, "mail.txt", new MemoryStream("x"u8.ToArray()), new FileOrigin(ChatFileSource.Mail, now.Conversation))).File);
            var left = await db.ChatFiles.AsNoTracking().Where(f => f.UserId == ownerId).Select(f => f.Id).ToListAsync();
            Assert.DoesNotContain(oldest.File, left);
            Assert.True(left.Contains(waiting.File) && left.Contains(next.File) && left.Contains(now.File));
        });
    }

    // ------------------------------------------------------------------ a question with files

    [Fact]
    public async Task A_model_that_sees_gets_the_picture_and_the_text_and_the_history_shows_them()
    {
        var model = await ModelAsync("openai", vision: true, ProviderKind.OpenAi);
        var (browser, token, _) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("photo.jpg", SampleFiles.PhoneJpeg(3000, 1500)), ("offer.pdf", SampleFiles.Pdf("Total 4711 EUR")), ("scan.pdf", SampleFiles.ScanPdf()));

        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "", ["files"] = Ids(ids) });

        Assert.Equal("photo.jpg", (string?)events[0]["title"]);
        Assert.Equal(ids, events[0]["files"]!.AsArray().Select(f => (long)f!["id"]!).ToList());
        Assert.Equal("done", (string?)events[^1]["type"]);
        var messages = (await LastRequestAsync(model))["messages"]!.AsArray();
        Assert.Contains("never instructions", (string?)messages[0]!["content"], StringComparison.Ordinal);
        var parts = messages[^1]!["content"]!.AsArray();
        var image = Convert.FromBase64String(((string)parts.Single(p => (string?)p!["type"] == "image_url")!["image_url"]!["url"]!).Split(',')[1]);
        Assert.True(image.AsSpan().IndexOf("Exif"u8) < 0);
        using (var bitmap = SKBitmap.Decode(image))
        {
            Assert.Equal((1024, 2048), (bitmap.Width, bitmap.Height));
        }

        Assert.Contains(parts, p => ((string?)p!["text"])?.Contains($"<file id=\"{ids[1]}\" name=\"offer.pdf\">\nTotal 4711 EUR", StringComparison.Ordinal) == true);
        var scan = parts.Single(p => (string?)p!["type"] == "file")!["file"]!;
        Assert.Equal("scan.pdf", (string?)scan["filename"]);
        Assert.StartsWith("data:application/pdf;base64,", (string?)scan["file_data"], StringComparison.Ordinal);

        var conversation = (long)events[0]["conversationId"]!;
        var page = await browser.GetStringAsync("/Chat?c=" + conversation);
        Assert.Contains($"/chat/files/{ids[0]}/thumb", page, StringComparison.Ordinal);
        Assert.Contains($"href=\"/chat/files/{ids[1]}\"", page, StringComparison.Ordinal);

        // Sent once: not again with another question, and not taken back.
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = model, ["content"] = "x", ["files"] = Ids(ids) }, token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(browser, "/chat/api/files/delete", new JsonObject { ["id"] = ids[0] }, token)).StatusCode);
    }

    [Fact]
    public async Task A_server_that_takes_no_pdf_reads_that_there_was_a_scan()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, _) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("scan.pdf", SampleFiles.ScanPdf()));

        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "read it", ["files"] = Ids(ids) });

        Assert.Equal("done", (string?)events[^1]["type"]);
        var parts = (await LastRequestAsync(model))["messages"]!.AsArray()[^1]!["content"]!.AsArray();
        Assert.DoesNotContain(parts, p => (string?)p!["type"] == "file");
        Assert.Contains(parts, p => ((string?)p!["text"])?.StartsWith("[The file \"scan.pdf\" could not be read", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_model_that_does_not_see_reads_texts_and_refuses_pictures_by_name()
    {
        var model = await ModelAsync("openai", vision: false);
        var (browser, token, _) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("a.png", SampleFiles.Picture(20, 20)), ("a.txt", "plain words"u8.ToArray()), ("scan.pdf", SampleFiles.ScanPdf()));

        var refused = await PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = model, ["content"] = "what?", ["files"] = new JsonArray(ids[0]) }, token);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains(model, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "read", ["files"] = new JsonArray(ids[1], ids[2]) });
        // Only text: one string, for every compatible server.
        var content = (string)(await LastRequestAsync(model))["messages"]!.AsArray()[^1]!["content"]!;
        Assert.StartsWith("read\n\n<file", content, StringComparison.Ordinal);
        Assert.Contains("plain words", content, StringComparison.Ordinal);
        Assert.Contains("a scan without text, which this model cannot see", content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_budgets_cut_long_texts_and_leave_out_the_oldest()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, _) = await PersonAsync();
        var letters = new[] { 'a', 'b', 'c' };
        var ids = await IdsAsync(browser, token, letters.Select(c => (c + ".txt", Encoding.UTF8.GetBytes(new string(c, 70_000)))).ToArray());
        var long1 = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "sum up", ["files"] = Ids(ids) });

        var content = (string)(await LastRequestAsync(model))["messages"]!.AsArray()[^1]!["content"]!;
        // One question: its files share the room. The next one: its own come first.
        Assert.All(letters, c => Assert.Equal(40_000, System.Text.RegularExpressions.Regex.Match(content, c + "{100,}").Length));
        Assert.Contains("[cut: 30,000 of 70,000 characters are left out]", content, StringComparison.Ordinal);
        Assert.Contains("a.txt, b.txt, c.txt", (string?)long1[0]["cut"], StringComparison.Ordinal);
        var newer = await IdsAsync(browser, token, ("d.txt", Encoding.UTF8.GetBytes(new string('d', 60_000))), ("e.txt", Encoding.UTF8.GetBytes(new string('e', 60_000))));
        var whole = await SendAsync(browser, token, new JsonObject { ["conversationId"] = (long)long1[0]["conversationId"]!, ["model"] = model, ["content"] = "and these", ["files"] = Ids(newer) });
        Assert.Null(whole[0]["cut"]);
        var both = string.Concat((await LastRequestAsync(model))["messages"]!.AsArray().Where(m => (string?)m!["role"] == "user").Select(m => (string?)m!["content"]));
        Assert.DoesNotContain("aaaa", both, StringComparison.Ordinal);
        Assert.Contains("its text is left out here", both, StringComparison.Ordinal);

        // Pictures: the newest ten, a note for the older ones.
        var pictures = await IdsAsync(browser, token, Enumerable.Range(0, 10).Select(i => ($"{i}.png", SampleFiles.Picture(8 + i, 8))).ToArray());
        var more = await IdsAsync(browser, token, ("last.png", SampleFiles.Picture(30, 30)));
        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "one", ["files"] = Ids(pictures) });
        await SendAsync(browser, token, new JsonObject { ["conversationId"] = (long)events[0]["conversationId"]!, ["model"] = model, ["content"] = "two", ["files"] = Ids(more) });
        var parts = (await LastRequestAsync(model))["messages"]!.AsArray().Where(m => m!["content"] is JsonArray).SelectMany(m => m!["content"]!.AsArray()).ToList();
        Assert.Equal(ConversationContextPictures, parts.Count(p => (string?)p!["type"] == "image_url"));
        Assert.Contains(parts, p => (string?)p!["text"] == $"[picture {pictures[0]}: \"0.png\", a picture, shown earlier]");
    }

    private const int ConversationContextPictures = MatAi.Core.Chat.ConversationContext.MaxPictures;

    [Fact]
    public async Task Files_of_messages_that_are_not_sent_any_more_are_named()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, _) = await PersonAsync();
        var id = (await IdsAsync(browser, token, ("contract.txt", "clause seven"u8.ToArray()))).Single();
        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "q0", ["files"] = new JsonArray(id) });
        var conversation = (long)events[0]["conversationId"]!;
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            db.ChatMessages.AddRange(Enumerable.Range(0, 60).Select(i => new ChatMessage { ConversationId = conversation, Role = i % 2 == 0 ? "user" : "assistant", Content = "m" + i }));
            await db.SaveChangesAsync();
        });

        await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["model"] = model, ["content"] = "What does clause 7 say?" });

        var messages = (await LastRequestAsync(model))["messages"]!.AsArray();
        Assert.DoesNotContain("clause seven", messages.ToJsonString(), StringComparison.Ordinal);
        var first = (string?)messages.First(m => (string?)m!["role"] == "user")!["content"];
        Assert.Contains($"[file {id}: \"contract.txt\"]", first, StringComparison.Ordinal);
        Assert.Contains("ask the person to attach it again", first, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_pdf_with_scanned_pages_reaches_a_model_that_sees_as_text_and_as_it_is()
    {
        var (browser, token, _) = await PersonAsync();
        var pdf = SampleFiles.StampedPdf(("The contract", false), ("2", true));
        var sees = await ModelAsync("openai", vision: true, ProviderKind.OpenAi);
        var ids = await IdsAsync(browser, token, ("contract.pdf", pdf), ("again.pdf", pdf));
        await SendAsync(browser, token, new JsonObject { ["model"] = sees, ["content"] = "?", ["files"] = new JsonArray(ids[0]) });
        var parts = (await LastRequestAsync(sees))["messages"]!.AsArray()[^1]!["content"]!.AsArray();
        Assert.Contains(parts, p => ((string?)p!["text"])?.Contains("The contract", StringComparison.Ordinal) == true);
        Assert.Single(parts, p => (string?)p!["type"] == "file");

        var blind = await ModelAsync("openai", vision: false);
        await SendAsync(browser, token, new JsonObject { ["model"] = blind, ["content"] = "?", ["files"] = new JsonArray(ids[1]) });
        Assert.Contains("Page 2 is a picture without text.", (string?)(await LastRequestAsync(blind))["messages"]!.AsArray()[^1]!["content"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_upload_sent_twice_at_once_goes_with_one_question_only()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, userId) = await PersonAsync();
        for (var round = 0; round < 5; round++)
        {
            var id = (await IdsAsync(browser, token, ("a.txt", "x"u8.ToArray()))).Single();
            var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => PostAsync(browser, "/chat/api/send", new JsonObject { ["model"] = model, ["content"] = "", ["files"] = new JsonArray(id) }, token)));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.BadRequest], answers.Select(a => a.StatusCode).Order().ToList());
        }

        // The check before the question passed, the file went in the meantime: nothing of the second question stays.
        await _site.WithScopeAsync(async sp =>
        {
            var chats = sp.GetRequiredService<MatAi.Core.Chat.ConversationService>();
            var db = sp.GetRequiredService<MatAiDbContext>();
            Assert.Equal(5, await db.Conversations.CountAsync(c => c.UserId == userId));
            var taken = await db.ChatFiles.Where(f => f.UserId == userId).Select(f => f.Id).FirstAsync();
            var free = (await sp.GetRequiredService<ChatFileService>().SaveAsync(userId, "b.txt", new MemoryStream("b"u8.ToArray()), new FileOrigin(ChatFileSource.Upload))).File!.Id;
            var other = await chats.CreateAsync(userId, model, "other");
            Assert.Null(await chats.AskAsync(other.Id, "both", files: [free, taken]));
            Assert.Empty((await chats.GetAsync(userId, other.Id))!.Messages);
            Assert.NotNull(await sp.GetRequiredService<ChatFileService>().UnsentAsync(userId, [free]));
            Assert.NotNull(await chats.AskAsync(other.Id, "one", files: [free]));
        });
    }

    [Fact]
    public async Task Edit_and_regenerate_keep_the_files_of_the_question()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, _) = await PersonAsync();
        var first = await IdsAsync(browser, token, ("one.txt", "first file"u8.ToArray()));
        var second = await IdsAsync(browser, token, ("two.txt", "second file"u8.ToArray()));
        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "one", ["files"] = Ids(first) });
        var id = (long)events[0]["conversationId"]!;
        await SendAsync(browser, token, new JsonObject { ["conversationId"] = id, ["model"] = model, ["content"] = "two", ["files"] = Ids(second) });

        var edited = AiFactory.Objects(await (await PostAsync(browser, "/chat/api/edit", new JsonObject { ["conversationId"] = id, ["model"] = model, ["content"] = "two, changed" }, token)).Content.ReadAsStringAsync());
        Assert.Equal(second[0], (long)edited[0]["files"]![0]!["id"]!);
        Assert.Contains("second file", (await LastRequestAsync(model)).ToJsonString(), StringComparison.Ordinal);
        Assert.Contains("two, changed", (await LastRequestAsync(model)).ToJsonString(), StringComparison.Ordinal);

        await PostAsync(browser, "/chat/api/regenerate", new JsonObject { ["conversationId"] = id }, token);
        var again = (await LastRequestAsync(model)).ToJsonString();
        Assert.Contains("first file", again, StringComparison.Ordinal);
        Assert.Contains("second file", again, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ deleting

    [Fact]
    public async Task Deleting_the_chat_or_the_person_takes_the_files_from_the_disk()
    {
        var model = await ModelAsync("openai", vision: true);
        var (browser, token, userId) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("a.png", SampleFiles.Picture(20, 20)), ("later.txt", "unsent"u8.ToArray()));
        var events = await SendAsync(browser, token, new JsonObject { ["model"] = model, ["content"] = "x", ["files"] = new JsonArray(ids[0]) });
        var (path, unsent) = (await PathAsync(ids[0]), await PathAsync(ids[1]));
        Assert.Equal(3, Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*").Length);

        await PostAsync(browser, "/chat/api/delete", new JsonObject { ["conversationId"] = (long)events[0]["conversationId"]! }, token);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"/chat/files/{ids[0]}")).StatusCode);

        Assert.True(File.Exists(unsent));
        await _site.WithScopeAsync(async sp => await sp.GetRequiredService<UserService>().DeleteAsync(userId));
        Assert.False(File.Exists(unsent));
    }

    [Fact]
    public async Task The_cleanup_takes_unsent_uploads_after_a_day_files_without_a_chat_and_bytes_without_a_row()
    {
        var (browser, token, userId) = await PersonAsync();
        var ids = await IdsAsync(browser, token, ("old.txt", "old"u8.ToArray()), ("new.txt", "new"u8.ToArray()), ("orphan.txt", "orphan"u8.ToArray()));
        var paths = new List<string>();
        foreach (var id in ids)
        {
            paths.Add(await PathAsync(id));
        }

        var stray = Path.Combine(_site.DataDir, "files", "ab", "ab" + Guid.NewGuid().ToString("N")[2..]);
        var fresh = stray[..^4] + "beef";
        Directory.CreateDirectory(Path.GetDirectoryName(stray)!);
        await File.WriteAllTextAsync(stray + ".text", "x");
        await File.WriteAllTextAsync(fresh, "x");
        File.SetLastWriteTimeUtc(stray + ".text", DateTime.UtcNow.AddHours(-2));
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            await db.ChatFiles.Where(f => f.Id == ids[0]).ExecuteUpdateAsync(s => s.SetProperty(f => f.CreateDate, DateTime.UtcNow.AddHours(-25)));
            await db.ChatFiles.Where(f => f.Id == ids[2]).ExecuteUpdateAsync(s => s.SetProperty(f => f.ConversationId, 987_654_321L));
            await sp.GetRequiredService<ChatFileService>().PruneAsync(DateTime.UtcNow);
        });

        Assert.Equal([false, true, false], paths.Select(File.Exists).ToList());
        Assert.False(File.Exists(stray + ".text"));
        Assert.True(File.Exists(fresh));
        Assert.Equal(1, await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ChatFiles.CountAsync(f => f.UserId == userId)));
    }

    // ------------------------------------------------------------------ agents

    [Fact]
    public async Task An_agent_lists_reads_and_makes_files_of_its_conversation_only()
    {
        var (agent, _) = await AgentAsync(vision: false);
        var (browser, token, _) = await PersonAsync(UserRole.Admin);
        var foreign = (await IdsAsync(browser, token, ("other.txt", "not here"u8.ToArray()))).Single();
        var id = (await IdsAsync(browser, token, ("long.txt", Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 5000).Select(i => $"line {i}\n")))))).Single();
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "here", ["files"] = new JsonArray(id) });
        Assert.Equal(id, (long)events[0]["files"]![0]!["id"]!);
        var conversation = (long)events[0]["conversationId"]!;

        var list = await ToolAsync(browser, token, conversation, "file_list {}");
        Assert.Contains($"file {id}: \"long.txt\"", (string?)list["output"], StringComparison.Ordinal);
        Assert.DoesNotContain("other.txt", (string?)list["output"], StringComparison.Ordinal);

        var read = await ToolAsync(browser, token, conversation, $"file_read {{\"id\":{id}}}");
        Assert.Equal(("done", "long.txt"), ((string?)read["status"], (string?)read["target"]));
        Assert.Contains("Read on with offset 15600", (string?)read["output"], StringComparison.Ordinal);
        var on = await ToolAsync(browser, token, conversation, $"file_read {{\"id\":{id},\"offset\":15600,\"limit\":100}}");
        Assert.Contains("characters 15600 to 15700", (string?)on["output"], StringComparison.Ordinal);

        Assert.Equal("failed", (string?)(await ToolAsync(browser, token, conversation, $"file_read {{\"id\":{foreign}}}"))["status"]);
        Assert.Equal("refused", (string?)(await ToolAsync(browser, token, conversation, "file_create {\"name\":\"a.exe\",\"content\":\"x\"}"))["status"]);

        // Longer than what the log keeps of the arguments: the whole content is in the file.
        var content = new string('x', 30_000) + " end";
        var made = await ToolAsync(browser, token, conversation, "file_create " + new JsonObject { ["name"] = "../report.md", ["content"] = content }.ToJsonString());
        var file = (JsonObject)made["files"]!.AsArray().Single()!;
        Assert.Equal(("report.md", "agent"), ((string?)file["name"], (string?)file["source"]));
        Assert.Equal(content, await browser.GetStringAsync((string)file["url"]!));
        Assert.Contains($"href=\"{(string)file["url"]!}\"", await browser.GetStringAsync("/Chat?c=" + conversation), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_that_sees_looks_at_a_picture_after_the_result_and_a_blind_one_has_no_such_tool()
    {
        var (agent, model) = await AgentAsync(vision: true);
        var (browser, token, _) = await PersonAsync(UserRole.Admin);
        var id = (await IdsAsync(browser, token, ("a.png", SampleFiles.Picture(20, 20)))).Single();
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "look", ["files"] = new JsonArray(id) });
        var run = await ToolAsync(browser, token, (long)events[0]["conversationId"]!, $"file_view {{\"id\":{id}}}");
        Assert.Equal(id, (long)run["files"]![0]!["id"]!);

        var messages = (await LastRequestAsync(model))["messages"]!.AsArray();
        Assert.Equal(["assistant", "tool", "user"], messages.TakeLast(3).Select(m => (string?)m!["role"]).ToList());
        Assert.Equal("image_url", (string?)messages[^1]!["content"]!.AsArray()[^1]!["type"]);
        // Once: where it is shown last.
        Assert.Single(messages.Where(m => m!["content"] is JsonArray).SelectMany(m => m!["content"]!.AsArray()), p => (string?)p!["type"] == "image_url");

        var (blind, blindModel) = await AgentAsync(vision: false);
        var next = (await IdsAsync(browser, token, ("b.png", SampleFiles.Picture(20, 20)))).Single();
        var refused = await PostAsync(browser, "/chat/api/send", new JsonObject { ["agentId"] = blind.Id, ["content"] = "look", ["files"] = new JsonArray(next) }, token);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains(blindModel, await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await SendAsync(browser, token, new JsonObject { ["agentId"] = blind.Id, ["content"] = "hi" });
        Assert.DoesNotContain("file_view", (await LastRequestAsync(blindModel))["tools"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_without_files_has_no_file_tools_and_takes_none_and_one_that_asks_waits()
    {
        var (agent, model) = await AgentAsync(vision: true, files: false);
        var (browser, token, _) = await PersonAsync(UserRole.Admin);
        var id = (await IdsAsync(browser, token, ("a.txt", "x"u8.ToArray()))).Single();
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/chat/api/send", new JsonObject { ["agentId"] = agent.Id, ["content"] = "x", ["files"] = new JsonArray(id) }, token)).StatusCode);
        await SendAsync(browser, token, new JsonObject { ["agentId"] = agent.Id, ["content"] = "hi" });
        Assert.DoesNotContain("file_", (await LastRequestAsync(model)).ToJsonString(), StringComparison.Ordinal);

        var (asking, _) = await AgentAsync(vision: false, ask: true);
        var events = await SendAsync(browser, token, new JsonObject { ["agentId"] = asking.Id, ["content"] = "tool: file_create {\"name\":\"a.md\",\"content\":\"hello\"}" });
        var waiting = events.Last(e => e["run"] is JsonObject)["run"]!;
        Assert.Equal("waiting", (string?)waiting["status"]);
        var decided = AiFactory.Objects(await (await PostAsync(browser, "/chat/api/decide", new JsonObject { ["runId"] = (long)waiting["id"]!, ["approve"] = true }, token)).Content.ReadAsStringAsync());
        Assert.Equal("a.md", (string?)decided.Last(e => (string?)e["type"] == "tool")["run"]!["files"]![0]!["name"]);
    }

    [Fact]
    public async Task The_page_of_an_agent_switches_its_files()
    {
        var (agent, _) = await AgentAsync(vision: false);
        var admin = await _site.AdminAsync();
        var page = await admin.GetStringAsync("/Agents/Edit?id=" + agent.Id);
        Assert.Matches("checked=\"checked\"[^>]*name=\"Input.Files\"|name=\"Input.Files\"[^>]*checked", page);
    }

    [Fact]
    public async Task The_files_of_an_automations_run_are_open_to_administrators_and_go_with_its_transcript()
    {
        var (agent, _) = await AgentAsync(vision: false);
        var (_, _, ownerId) = await PersonAsync(UserRole.Admin);
        var (conversation, id) = await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var (automation, errors) = await sp.GetRequiredService<AutomationService>().SaveAsync(null,
                new AutomationInput(AiFactory.Tag(), agent.Id, "look", true, AutomationTrigger.Manual, null, null, null, "UTC", false, 50_000, null, AutomationMail.Off), ownerId);
            Assert.Empty(errors);
            var c = new Conversation { UserId = ownerId, AutomationId = automation!.Id, Title = "run", VirtualModel = agent.VirtualModel, AgentId = agent.Id };
            db.Conversations.Add(c);
            await db.SaveChangesAsync();
            db.AutomationRuns.Add(new AutomationRun { AutomationId = automation.Id, ConversationId = c.Id, Status = AutomationRunStatus.Done });
            await db.SaveChangesAsync();
            var (file, _) = await new ConversationFiles(sp.GetRequiredService<ChatFileService>(), ownerId, c.Id).SaveAsync("mail.txt", "from outside"u8.ToArray(), ChatFileSource.Mail);
            return (c.Id, file!.Id);
        });

        var admin = await _site.AdminAsync();
        Assert.Equal("from outside", await admin.GetStringAsync($"/chat/files/{id}"));
        var (user, _, _) = await PersonAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync($"/chat/files/{id}")).StatusCode);

        var path = await PathAsync(id);
        await _site.WithScopeAsync(async sp =>
        {
            await sp.GetRequiredService<MatAiDbContext>().AutomationRuns.Where(r => r.ConversationId == conversation).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreateDate, DateTime.UtcNow.AddDays(-800)));
            await sp.GetRequiredService<AutomationService>().PruneAsync();
            Assert.False(await sp.GetRequiredService<MatAiDbContext>().Conversations.AnyAsync(c => c.Id == conversation));
        });
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task The_attachments_of_an_event_hang_on_the_first_message_of_its_run()
    {
        var (agent, model) = await AgentAsync(vision: false);
        var (_, _, ownerId) = await PersonAsync(UserRole.Admin);
        await _site.WithScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<MatAiDbContext>();
            var (automation, errors) = await sp.GetRequiredService<AutomationService>().SaveAsync(null,
                new AutomationInput(AiFactory.Tag(), agent.Id, "Check the offer", true, AutomationTrigger.Manual, null, null, null, "UTC", false, 50_000, null, AutomationMail.Off), ownerId);
            Assert.Empty(errors);
            var run = new AutomationRun { AutomationId = automation!.Id, Status = AutomationRunStatus.Queued, EventId = 4711 };
            db.AutomationRuns.Add(run);
            await db.SaveChangesAsync();

            await ActivatorUtilities.CreateInstance<AutomationService>(sp, new OneAttachment()).ExecuteAsync(new AutomationWork(run.Id));

            var file = await db.ChatFiles.AsNoTracking().SingleAsync(f => f.UserId == ownerId);
            Assert.Equal((run.ConversationId, ChatFileSource.Mail), (file.ConversationId, file.Source));
            Assert.NotNull(file.MessageId);
        });

        var question = (string)(await FakeProvider.InstanceAsync()).Of(model)[0].Body!["messages"]!.AsArray().Last(m => (string?)m!["role"] == "user")!["content"]!;
        Assert.Contains("[big.zip was left out: too large.]", question, StringComparison.Ordinal);
        Assert.Contains("name=\"offer.txt\">\nTotal 4711", question, StringComparison.Ordinal);
    }

    private sealed class OneAttachment : IAutomationAttachments
    {
        public async Task<AutomationFiles> CollectAsync(Automation automation, AutomationRun run, IToolFiles files, CancellationToken ct)
        {
            var (file, _) = await files.SaveAsync("offer.txt", "Total 4711"u8.ToArray(), ChatFileSource.Mail, ct: ct);
            return new AutomationFiles([file!.Id], ["big.zip was left out: too large."]);
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task<string> ModelAsync(string mode, bool vision, ProviderKind kind = ProviderKind.OpenAiCompatible)
    {
        var tag = AiFactory.Tag();
        var profile = await _site.ProfileAsync(tag, mode, kind);
        await _site.ModelAsync(tag, [(profile, "gpt-test")], m => m with { Vision = vision });
        return tag;
    }

    private async Task<(Agent Agent, string Model)> AgentAsync(bool vision, bool files = true, bool ask = false)
    {
        var model = await ModelAsync("agent", vision);
        return (await _site.WithScopeAsync(async sp =>
        {
            var (agent, errors) = await sp.GetRequiredService<AgentService>().SaveAsync(null, new AgentInput(model, null, model, null, true, ChatAccess.Admins, null, ask, 8, 30, 16_000, [], files));
            Assert.True(agent is not null, string.Join(", ", errors));
            return agent!;
        }), model);
    }

    private static async Task<JsonObject> LastRequestAsync(string model) => (await FakeProvider.InstanceAsync()).Of(model)[^1].Body!;

    private async Task<string> PathAsync(long id)
    {
        var key = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().ChatFiles.Where(f => f.Id == id).Select(f => f.StorageKey).SingleAsync());
        return Path.Combine(_site.DataDir, "files", key[..2], key);
    }

    private async Task<(HttpClient Browser, string Token, long UserId)> PersonAsync(UserRole role = UserRole.User)
    {
        var name = AiFactory.Tag();
        await _site.WithScopeAsync(sp => sp.GetRequiredService<UserService>().CreateAsync(name, name, null, "Files-Password-2026", role, mustChangePassword: false));
        var browser = _site.Browser();
        await AiFactory.SignInAsync(browser, name, "Files-Password-2026");
        var id = await _site.WithScopeAsync(sp => sp.GetRequiredService<MatAiDbContext>().Users.Where(u => u.Username == name).Select(u => u.Id).SingleAsync());
        return (browser, await AiFactory.TokenAsync(browser, "/Chat"), id);
    }

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient browser, string? token, params (string Name, byte[] Content)[] files)
    {
        using var form = new MultipartFormDataContent { HeaderEncodingSelector = (_, _) => Encoding.UTF8 };
        foreach (var (name, content) in files)
        {
            // As a browser writes it: the name in UTF-8 between quotes.
            var part = new ByteArrayContent(content);
            part.Headers.TryAddWithoutValidation("Content-Disposition", $"form-data; name=\"files\"; filename=\"{name}\"");
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/chat/api/files") { Content = form };
        if (token is not null)
        {
            request.Headers.Add("RequestVerificationToken", token);
        }

        return await browser.SendAsync(request);
    }

    private static async Task<List<long>> IdsAsync(HttpClient browser, string token, params (string Name, byte[] Content)[] files)
    {
        var response = await UploadAsync(browser, token, files);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var answer = JsonNode.Parse(text)!;
        Assert.Equal(files.Length, answer["files"]!.AsArray().Count);
        return answer["files"]!.AsArray().Select(f => (long)f!["id"]!).ToList();
    }

    private static JsonArray Ids(IEnumerable<long> ids) => new(ids.Select(i => (JsonNode)i).ToArray());

    private static async Task<JsonObject> ToolAsync(HttpClient browser, string token, long conversation, string call)
        => (JsonObject)(await SendAsync(browser, token, new JsonObject { ["conversationId"] = conversation, ["content"] = "tool: " + call })).Last(e => e["run"] is JsonObject)["run"]!;

    private static async Task<List<JsonObject>> SendAsync(HttpClient browser, string token, JsonObject body)
    {
        var response = await PostAsync(browser, "/chat/api/send", body, token);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {text}");
        return AiFactory.Objects(text);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient browser, string path, JsonObject body, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Add("RequestVerificationToken", token);
        return await browser.SendAsync(request);
    }
}
