using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MatAi.Core.Configuration;
using MatAi.Core.Data;
using MatAi.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MatAi.Core.Files;

/// <summary>A file that was saved, or the sentence why it was not taken.</summary>
public sealed record FileSaved(ChatFile? File, string? Error = null);

/// <summary>A piece of a file's text and where it is in the whole.</summary>
public sealed record FileTextPart(string Text, int Offset, int Total)
{
    /// <summary>Where the next piece starts; null at the end.</summary>
    public int? Next => Offset + Text.Length < Total ? Offset + Text.Length : null;
}

/// <summary>What a new file belongs to beside its person.</summary>
/// <param name="Hint">The type its sender named; it only helps to name a text file without an extension.</param>
public sealed record FileOrigin(ChatFileSource Source, long? ConversationId = null, string? Hint = null);

/// <summary>
/// The files of the chat: the bytes on disk under a random name (<see cref="AppPaths.FilesPath"/>), beside them the text taken out of them and the two pictures made
/// from a picture; the database holds what is known about them. Every method for a person takes the person, so nobody reaches another's file. Deleting is real, on
/// disk too; what a crash left behind goes with <see cref="PruneAsync"/>.
/// </summary>
public sealed class ChatFileService
{
    public const long MaxFileBytes = 25L * 1024 * 1024;
    public const int MaxPerMessage = 10;
    public const long MaxPerPerson = 1024L * 1024 * 1024;

    /// <summary>How long an upload waits for its question.</summary>
    public static readonly TimeSpan KeepUnsent = TimeSpan.FromHours(24);

    private const string TextEnding = ".text";
    private const string ModelEnding = ".model";
    private const string ThumbEnding = ".thumb";

    /// <summary>What lies on disk for a file: itself, its text, its two pictures.</summary>
    private static readonly string[] Endings = [string.Empty, TextEnding, ModelEnding, ThumbEnding];

    private static readonly SemaphoreSlim Room = new(1);

    private readonly MatAiDbContext _db;
    private readonly AppPaths _paths;
    private readonly ILogger<ChatFileService> _logger;

    public ChatFileService(MatAiDbContext db, AppPaths paths, ILogger<ChatFileService> logger)
    {
        _db = db;
        _paths = paths;
        _logger = logger;
    }

    // ------------------------------------------------------------------ saving

    /// <summary>
    /// Saves a file: its bytes (read up to the cap), its type by its content, its text or its pictures. Never throws because of the file; the error is a sentence
    /// for the person.
    /// </summary>
    public async Task<FileSaved> SaveAsync(long userId, string name, Stream content, FileOrigin origin, CancellationToken ct = default)
    {
        // The files of an automation's run have a room of their own: what comes in from outside never takes the room of the chat, and there the oldest make place.
        var ofRun = origin.ConversationId is { } conversation && await _db.Conversations.AnyAsync(c => c.Id == conversation && c.AutomationId != null, ct);
        if (!ofRun && await UsedAsync(userId, ct: ct) >= MaxPerPerson)
        {
            return new FileSaved(null, Full);
        }

        var file = new ChatFile
        {
            UserId = userId,
            ConversationId = origin.ConversationId,
            Source = origin.Source,
            StorageKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
        };
        var path = PathOf(file);
        var saved = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var head = await CopyAsync(content, path, file, ct);
            if (head is null)
            {
                return new FileSaved(null, $"The file is larger than {Size(MaxFileBytes)}.");
            }

            if (file.Size == 0)
            {
                return new FileSaved(null, "The file is empty.");
            }

            FileType type;
            await using (var stream = File.OpenRead(path))
            {
                type = FileTypes.Detect(head, name, stream, origin.Hint);
            }

            if (type.Refusal is { } refusal)
            {
                return new FileSaved(null, refusal);
            }

            file.Name = FileTypes.CleanName(name, type.Extension);
            file.MediaType = type.MediaType;
            file.Kind = type.Kind;
            if (type.Kind == ChatFileKind.Image)
            {
                var image = await ImageVariants.MakeAsync(path, path + ModelEnding, path + ThumbEnding, ct);
                if (image.Refusal is { } tooLarge)
                {
                    return new FileSaved(null, tooLarge);
                }

                if (image.Note is { } note)
                {
                    file.Kind = ChatFileKind.Other;
                    file.TextNote = note;
                }
                else
                {
                    (file.Width, file.Height) = (image.Width, image.Height);
                }
            }
            else
            {
                var text = await FileText.ExtractAsync(path, type, ct: ct);
                file.TextNote = text.Note;
                file.PicturePages = text.PicturePages;
                if (text.Note == FileReader.NotStarted)
                {
                    _logger.LogWarning("The reader of files did not start (it needs dotnet above the runtime and MatAi.Web.dll in {Folder})", AppContext.BaseDirectory);
                }

                if (text.Text is { } t)
                {
                    file.TextLength = t.Length;
                    // UTF-16: a piece of the text is read by its place, without the rest.
                    await File.WriteAllBytesAsync(path + TextEnding, Encoding.Unicode.GetBytes(t), ct);
                }
            }

            file.Stored = Endings.Select(e => new FileInfo(path + e)).Where(f => f.Exists).Sum(f => f.Length);
            // The room is counted and taken in one go: uploads at the same moment would all see the same room.
            await Room.WaitAsync(ct);
            try
            {
                if (ofRun)
                {
                    await MakeRoomAsync(userId, origin.ConversationId!.Value, file.Stored, ct);
                }

                if (await UsedAsync(userId, ofRun, ct) + file.Stored > MaxPerPerson)
                {
                    return new FileSaved(null, ofRun ? "There is no room left for the files of automations." : Full);
                }

                _db.ChatFiles.Add(file);
                await _db.SaveChangesAsync(ct);
            }
            finally
            {
                Room.Release();
            }

            saved = true;
            return new FileSaved(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "A file could not be stored");
            return new FileSaved(null, "The file could not be stored.");
        }
        finally
        {
            if (!saved)
            {
                _db.Entry(file).State = EntityState.Detached;
                DeleteBytes(file.StorageKey);
            }
        }
    }

    // ------------------------------------------------------------------ reading

    /// <summary>The person's own file; for an administrator (<paramref name="admin"/>) also one of an automation's run.</summary>
    public async Task<ChatFile?> GetAsync(long userId, long id, bool admin = false, CancellationToken ct = default)
    {
        var file = await _db.ChatFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct);
        return file is null || file.UserId == userId ? file
            : admin && file.ConversationId is { } conversation && await _db.Conversations.AnyAsync(c => c.Id == conversation && c.AutomationId != null, ct) ? file
            : null;
    }

    /// <summary>The files of a conversation, the oldest first.</summary>
    public Task<List<ChatFile>> OfConversationAsync(long conversationId, CancellationToken ct = default)
        => _db.ChatFiles.AsNoTracking().Where(f => f.ConversationId == conversationId).OrderBy(f => f.Id).ToListAsync(ct);

    /// <summary>
    /// The files of each message of a conversation, by the message's id: those a question was sent with, and for the result of a tool those it brought, made or
    /// showed (<see cref="ToolRun.FileIds"/>).
    /// </summary>
    public async Task<Dictionary<long, IReadOnlyList<ChatFile>>> ByMessageAsync(Conversation conversation, CancellationToken ct = default)
    {
        var files = await OfConversationAsync(conversation.Id, ct);
        if (files.Count == 0)
        {
            return [];
        }

        var runs = await _db.ToolRuns.AsNoTracking().Where(r => r.ConversationId == conversation.Id && r.FileIds != null).ToDictionaryAsync(r => r.Id, ct);
        var result = new Dictionary<long, IReadOnlyList<ChatFile>>();
        foreach (var message in conversation.Messages)
        {
            var ids = message.ToolRunId is { } run && runs.TryGetValue(run, out var r) ? r.FileList : [];
            var mine = files.Where(f => f.MessageId == message.Id || ids.Contains(f.Id)).ToList();
            if (mine.Count > 0)
            {
                result[message.Id] = mine;
            }
        }

        return result;
    }

    /// <summary>The files a tool call brought, made or showed.</summary>
    public async Task<IReadOnlyList<ChatFile>> OfRunAsync(ToolRun run, CancellationToken ct = default)
    {
        var ids = run.FileList;
        return ids.Count == 0 ? [] : await _db.ChatFiles.AsNoTracking().Where(f => ids.Contains(f.Id) && f.ConversationId == run.ConversationId).OrderBy(f => f.Id).ToListAsync(ct);
    }

    /// <summary>The bytes as they were sent; null when they are gone from the disk.</summary>
    public Stream? Open(ChatFile file) => OpenRead(PathOf(file));

    /// <summary>The small picture of a picture and its type; null for any other file.</summary>
    public (Stream Stream, string MediaType)? OpenThumb(ChatFile file) => OpenVariant(file, ThumbEnding);

    /// <summary>The picture a model gets, as a data URL: upright, at most 2048 pixels, without the data of the camera; null for any other file.</summary>
    public async Task<string?> ModelImageAsync(ChatFile file, CancellationToken ct = default)
    {
        if (OpenVariant(file, ModelEnding) is not { } variant)
        {
            return null;
        }

        await using var stream = variant.Stream;
        return $"data:{variant.MediaType};base64," + Convert.ToBase64String(await ReadAsync(stream, ct));
    }

    /// <summary>The file itself as a data URL (a scanned PDF for a model that sees).</summary>
    public async Task<string?> DataUrlAsync(ChatFile file, CancellationToken ct = default)
    {
        await using var stream = Open(file);
        return stream is null ? null : $"data:{file.MediaType};base64," + Convert.ToBase64String(await ReadAsync(stream, ct));
    }

    /// <summary>A piece of the file's text; null when it has none that MatAi can read.</summary>
    public async Task<FileTextPart?> TextAsync(ChatFile file, int offset, int limit, CancellationToken ct = default)
    {
        if (file.TextLength is not { } total)
        {
            return null;
        }

        offset = Math.Clamp(offset, 0, total);
        await using var stream = OpenRead(PathOf(file) + TextEnding);
        if (stream is null)
        {
            return null;
        }

        var bytes = new byte[Math.Clamp(limit, 0, total - offset) * 2];
        stream.Position = offset * 2L;
        await stream.ReadExactlyAsync(bytes, ct);
        var text = Encoding.Unicode.GetString(bytes);
        // Never half a character at the end: the next piece brings it whole.
        return new FileTextPart(text.Length > 1 && offset + text.Length < total && char.IsHighSurrogate(text[^1]) ? text[..^1] : text, offset, total);
    }

    /// <summary>The bytes a person's files take on disk: those of their chat, or (<paramref name="ofRuns"/>) those of the runs of their automations.</summary>
    public async Task<long> UsedAsync(long userId, bool ofRuns = false, CancellationToken ct = default)
        => await Of(userId, ofRuns).SumAsync(f => (long?)f.Stored, ct) ?? 0;

    private IQueryable<ChatFile> Of(long userId, bool ofRuns)
        => _db.ChatFiles.Where(f => f.UserId == userId && _db.Conversations.Any(c => c.Id == f.ConversationId && c.AutomationId != null) == ofRuns);

    /// <summary>The oldest files of ended runs go until <paramref name="bytes"/> fit; those of this conversation and of a run that is still open stay.</summary>
    private async Task MakeRoomAsync(long userId, long conversationId, long bytes, CancellationToken ct)
    {
        var over = await UsedAsync(userId, true, ct) + bytes - MaxPerPerson;
        if (over <= 0)
        {
            return;
        }

        var old = await Of(userId, true)
            .Where(f => f.ConversationId != conversationId && !_db.AutomationRuns.Any(r => r.ConversationId == f.ConversationId
                && (r.Status == AutomationRunStatus.Queued || r.Status == AutomationRunStatus.Running || r.Status == AutomationRunStatus.Waiting)))
            .OrderBy(f => f.Id).Select(f => new { f.Id, f.Stored }).ToListAsync(ct);
        var ids = new List<long>();
        foreach (var file in old.TakeWhile(_ => over > 0))
        {
            ids.Add(file.Id);
            over -= file.Stored;
        }

        foreach (var part in ids.Chunk(500))
        {
            await DeleteAsync(_db.ChatFiles.Where(f => part.Contains(f.Id)), ct);
        }

        _logger.LogInformation("{Count} old files of automation runs made room for new ones", ids.Count);
    }

    /// <summary>How many files there are and what they take (the originals).</summary>
    public async Task<(int Count, long Bytes)> TotalsAsync(CancellationToken ct = default)
        => (await _db.ChatFiles.CountAsync(ct), await _db.ChatFiles.SumAsync(f => (long?)f.Size, ct) ?? 0);

    // ------------------------------------------------------------------ a question and its files

    /// <summary>The person's uploads that are not sent yet, in the order of <paramref name="ids"/>; null when one of them is not theirs, gone or used already.</summary>
    public async Task<IReadOnlyList<ChatFile>?> UnsentAsync(long userId, IReadOnlyCollection<long> ids, CancellationToken ct = default)
    {
        var wanted = ids.Distinct().ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var files = await _db.ChatFiles.AsNoTracking().Where(f => wanted.Contains(f.Id) && f.UserId == userId && f.ConversationId == null && f.MessageId == null).ToListAsync(ct);
        return files.Count == wanted.Count ? files.OrderBy(f => wanted.IndexOf(f.Id)).ToList() : null;
    }

    /// <summary>
    /// Hangs files of the person on a message: uploads that wait, or files of this conversation that hang on none. One that belongs elsewhere stays where it is.
    /// </summary>
    public Task<int> AttachAsync(long userId, long conversationId, long messageId, IReadOnlyCollection<long> ids, CancellationToken ct = default)
        => ids.Count == 0
            ? Task.FromResult(0)
            : _db.ChatFiles.Where(f => ids.Contains(f.Id) && f.UserId == userId && f.MessageId == null && (f.ConversationId == null || f.ConversationId == conversationId))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.ConversationId, conversationId).SetProperty(f => f.MessageId, messageId), ct);

    // ------------------------------------------------------------------ deleting

    /// <summary>Takes back an upload that was not sent; false when there is none of the person's.</summary>
    public async Task<bool> DeleteUnsentAsync(long userId, long id, CancellationToken ct = default)
        => await DeleteAsync(_db.ChatFiles.Where(f => f.Id == id && f.UserId == userId && f.ConversationId == null && f.MessageId == null), ct) > 0;

    /// <summary>Everything of a conversation that is deleted.</summary>
    public Task<int> DeleteOfConversationAsync(long conversationId, CancellationToken ct = default)
        => DeleteAsync(_db.ChatFiles.Where(f => f.ConversationId == conversationId), ct);

    /// <summary>Everything of a person who is deleted.</summary>
    public Task<int> DeleteOfUserAsync(long userId, CancellationToken ct = default)
        => DeleteAsync(_db.ChatFiles.Where(f => f.UserId == userId), ct);

    /// <summary>
    /// Before the messages from <paramref name="fromMessageId"/> on go away: the files of that message (the question that is asked again) are kept and hang on none
    /// until its next version, those of the later ones are deleted. Returns the kept ones.
    /// </summary>
    public async Task<IReadOnlyList<long>> ReleaseAsync(long conversationId, long fromMessageId, CancellationToken ct = default)
    {
        await DeleteAsync(_db.ChatFiles.Where(f => f.ConversationId == conversationId && f.MessageId > fromMessageId), ct);
        var kept = await _db.ChatFiles.Where(f => f.ConversationId == conversationId && f.MessageId == fromMessageId).OrderBy(f => f.Id).Select(f => f.Id).ToListAsync(ct);
        if (kept.Count > 0)
        {
            await _db.ChatFiles.Where(f => kept.Contains(f.Id)).ExecuteUpdateAsync(s => s.SetProperty(f => f.MessageId, (long?)null), ct);
        }

        return kept;
    }

    /// <summary>
    /// The cleanup: uploads nobody sent within a day, files whose conversation is gone, and bytes on disk without a row (a crash between the two). A new file has its
    /// bytes before its row, so only bytes older than an hour count as left behind.
    /// </summary>
    public async Task<int> PruneAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        var before = nowUtc - KeepUnsent;
        var removed = await DeleteAsync(_db.ChatFiles.Where(f => f.ConversationId == null && f.CreateDate < before), ct);
        removed += await DeleteAsync(_db.ChatFiles.Where(f => f.ConversationId != null && !_db.Conversations.Any(c => c.Id == f.ConversationId)), ct);
        if (!Directory.Exists(_paths.FilesPath))
        {
            return removed;
        }

        foreach (var folder in Directory.EnumerateDirectories(_paths.FilesPath))
        {
            var keys = Directory.EnumerateFiles(folder).Where(p => File.GetLastWriteTimeUtc(p) < nowUtc.AddHours(-1)).Select(p => Path.GetFileName(p).Split('.')[0]).Distinct().ToList();
            if (keys.Count == 0)
            {
                continue;
            }

            var prefix = Path.GetFileName(folder);
            var known = (await _db.ChatFiles.Where(f => f.StorageKey.StartsWith(prefix)).Select(f => f.StorageKey).ToListAsync(ct)).ToHashSet();
            foreach (var key in keys.Where(k => !known.Contains(k)))
            {
                foreach (var path in Directory.EnumerateFiles(folder, key + "*"))
                {
                    DeletePath(path);
                }
            }
        }

        return removed;
    }

    /// <summary>The rows first, then the bytes: a file without bytes never shows, bytes without a row go with the cleanup.</summary>
    private async Task<int> DeleteAsync(IQueryable<ChatFile> files, CancellationToken ct)
    {
        var found = await files.AsNoTracking().Select(f => new { f.Id, f.StorageKey }).ToListAsync(ct);
        foreach (var part in found.Chunk(500))
        {
            var ids = part.Select(f => f.Id).ToList();
            await _db.ChatFiles.Where(f => ids.Contains(f.Id)).ExecuteDeleteAsync(ct);
            foreach (var file in part)
            {
                DeleteBytes(file.StorageKey);
            }
        }

        return found.Count;
    }

    // ------------------------------------------------------------------ what the pages and the events say

    /// <summary>
    /// A file as the chat's script gets it: <c>{id, name, kind, mediaType, size, source, url, view, thumb, width, height, scan, note}</c>; <c>view</c> and <c>thumb</c> only
    /// for a picture, <c>scan</c> for a PDF that only a model that sees can read, <c>note</c> when a model cannot read (all of) it.
    /// </summary>
    public static JsonObject Describe(ChatFile file)
    {
        var url = $"/chat/files/{file.Id.ToString(CultureInfo.InvariantCulture)}";
        var picture = file.Kind == ChatFileKind.Image;
        return new JsonObject
        {
            ["id"] = file.Id,
            ["name"] = file.Name,
            ["kind"] = file.Kind.ToString().ToLowerInvariant(),
            ["mediaType"] = file.MediaType,
            ["size"] = file.Size,
            ["source"] = file.Source.ToString().ToLowerInvariant(),
            ["url"] = url,
            ["view"] = picture ? url + "/view" : null,
            ["thumb"] = picture ? url + "/thumb" : null,
            ["width"] = file.Width,
            ["height"] = file.Height,
            ["scan"] = file.IsScan,
            ["note"] = file.TextNote,
        };
    }

    public static JsonArray Describe(IEnumerable<ChatFile> files) => new(files.Select(f => (JsonNode)Describe(f)).ToArray());

    /// <summary>A size in words: <c>820 bytes</c>, <c>12 KB</c>, <c>1.4 MB</c>.</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{(bytes + 512) / 1024} KB",
        _ => (bytes / (1024d * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
    };

    // ------------------------------------------------------------------ the disk

    private static string Full => $"There is no room left: the files of a person may take {Size(MaxPerPerson)}. Delete old chats with files.";

    private string PathOf(ChatFile file) => Path.Combine(_paths.FilesPath, file.StorageKey[..2], file.StorageKey);

    /// <summary>Writes the bytes with their hash and returns the first ones; null when there are more than <see cref="MaxFileBytes"/>.</summary>
    private static async Task<byte[]?> CopyAsync(Stream content, string path, ChatFile file, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        var head = new MemoryStream(FileTypes.HeadBytes);
        int read;
        while ((read = await content.ReadAsync(buffer, ct)) > 0)
        {
            if ((file.Size += read) > MaxFileBytes)
            {
                return null;
            }

            if (head.Length < FileTypes.HeadBytes)
            {
                head.Write(buffer, 0, (int)Math.Min(read, FileTypes.HeadBytes - head.Length));
            }

            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
        }

        file.Sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
        return head.ToArray();
    }

    private (Stream Stream, string MediaType)? OpenVariant(ChatFile file, string ending)
    {
        if (file.Kind != ChatFileKind.Image || OpenRead(PathOf(file) + ending) is not { } stream)
        {
            return null;
        }

        Span<byte> first = stackalloc byte[1];
        var type = ImageVariants.MediaTypeOf(first[..stream.Read(first)]);
        stream.Position = 0;
        return (stream, type);
    }

    private static FileStream? OpenRead(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private void DeleteBytes(string key)
    {
        var path = Path.Combine(_paths.FilesPath, key[..2], key);
        foreach (var ending in Endings)
        {
            DeletePath(path + ending);
        }
    }

    private void DeletePath(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Nothing was written.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The bytes of a deleted file stay until the next cleanup");
        }
    }
}
