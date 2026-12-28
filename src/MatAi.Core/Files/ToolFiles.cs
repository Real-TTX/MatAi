using MatAi.Core.Entities;

namespace MatAi.Core.Files;

/// <summary>
/// The files a tool may touch: those of the conversation it runs in, and no others. A connector brings a file in with <see cref="SaveAsync(string, Stream, ChatFileSource, string?, CancellationToken)"/>
/// and names it in its outcome (<c>ToolOutcome.Files</c>), so that it hangs on the tool's result, the person sees it and a model that sees gets a picture; it sends one
/// out with <see cref="GetAsync"/> and <see cref="Open"/>.
/// </summary>
public interface IToolFiles
{
    /// <summary>Saves a file into the conversation; the error is a sentence for the model and the person (too large, a type that is not taken, no room left).</summary>
    /// <param name="mediaTypeHint">The type the sender named: it only helps to name a text file without an extension, the type comes from the bytes.</param>
    Task<FileSaved> SaveAsync(string name, Stream content, ChatFileSource source, string? mediaTypeHint = null, CancellationToken ct = default);

    /// <summary>A file of this conversation; null for any other id.</summary>
    Task<ChatFile?> GetAsync(long id, CancellationToken ct = default);

    /// <summary>All files of this conversation, the oldest first.</summary>
    Task<IReadOnlyList<ChatFile>> ListAsync(CancellationToken ct = default);

    /// <summary>The bytes of a file that <see cref="GetAsync"/> gave (the caller disposes the stream); null when they are gone.</summary>
    Stream? Open(ChatFile file);

    /// <summary>A piece of its text; null when MatAi cannot read it as text (<see cref="ChatFile.TextNote"/> says why).</summary>
    Task<FileTextPart?> TextAsync(ChatFile file, int offset, int limit, CancellationToken ct = default);
}

public static class ToolFilesExtensions
{
    public static async Task<FileSaved> SaveAsync(this IToolFiles files, string name, byte[] content, ChatFileSource source, string? mediaTypeHint = null, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(content, writable: false);
        return await files.SaveAsync(name, stream, source, mediaTypeHint, ct);
    }
}

/// <summary>The files of one conversation of one person, for the tools of its agent.</summary>
public sealed class ConversationFiles(ChatFileService files, long userId, long conversationId) : IToolFiles
{
    public Task<FileSaved> SaveAsync(string name, Stream content, ChatFileSource source, string? mediaTypeHint = null, CancellationToken ct = default)
        => files.SaveAsync(userId, name, content, new FileOrigin(source, conversationId, mediaTypeHint), ct);

    public async Task<ChatFile?> GetAsync(long id, CancellationToken ct = default)
        => await files.GetAsync(userId, id, ct: ct) is { } file && file.ConversationId == conversationId ? file : null;

    public async Task<IReadOnlyList<ChatFile>> ListAsync(CancellationToken ct = default)
        => (await files.OfConversationAsync(conversationId, ct)).Where(f => f.UserId == userId).ToList();

    public Stream? Open(ChatFile file) => files.Open(file);

    public Task<FileTextPart?> TextAsync(ChatFile file, int offset, int limit, CancellationToken ct = default) => files.TextAsync(file, offset, limit, ct);
}

/// <summary>No files: a tool that runs outside a conversation.</summary>
public sealed class NoToolFiles : IToolFiles
{
    public static readonly NoToolFiles Instance = new();

    public Task<FileSaved> SaveAsync(string name, Stream content, ChatFileSource source, string? mediaTypeHint = null, CancellationToken ct = default)
        => Task.FromResult(new FileSaved(null, "Files are not possible here."));

    public Task<ChatFile?> GetAsync(long id, CancellationToken ct = default) => Task.FromResult<ChatFile?>(null);

    public Task<IReadOnlyList<ChatFile>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ChatFile>>([]);

    public Stream? Open(ChatFile file) => null;

    public Task<FileTextPart?> TextAsync(ChatFile file, int offset, int limit, CancellationToken ct = default) => Task.FromResult<FileTextPart?>(null);
}
