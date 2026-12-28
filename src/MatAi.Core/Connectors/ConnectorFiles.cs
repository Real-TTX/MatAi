using System.Security.Cryptography;
using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Core.Connectors;

/// <summary>What the connectors share about the files of the conversation: choosing those a call names, bringing some in, and the words about them.</summary>
public static class ConnectorFiles
{
    /// <summary>The files a call names among those of the conversation; an id that is none of them is an error, so nothing is sent without what belongs to it.</summary>
    public static (IReadOnlyList<ChatFile> Files, string? Error) Choose(IReadOnlyList<long> ids, IReadOnlyList<ChatFile> files)
    {
        if (ids.Count > ChatFileService.MaxPerMessage)
        {
            return ([], $"At most {ChatFileService.MaxPerMessage} files at once.");
        }

        var chosen = new List<ChatFile>();
        foreach (var id in ids)
        {
            if (files.FirstOrDefault(f => f.Id == id) is not { } file)
            {
                return ([], id == 0 ? "Name the files by their ids; file_list names them." : $"This conversation has no file {id}. file_list names them.");
            }

            chosen.Add(file);
        }

        return (chosen, null);
    }

    /// <summary>A file as the approval shows it: its name and its size.</summary>
    public static string Named(ChatFile file) => $"{file.Name} ({ChatFileService.Size(file.Size)})";

    /// <summary>
    /// Brings files in one after the other, at most <see cref="ChatFileService.MaxPerMessage"/>: the ids of those that came, and a sentence for each that did not.
    /// </summary>
    public static async Task<(IReadOnlyList<long> Files, IReadOnlyList<string> Notes)> TakeAsync<T>(IReadOnlyList<T> wanted, Func<T, string> name, Func<T, Task<FileSaved>> save)
    {
        var ids = new List<long>();
        var notes = new List<string>();
        foreach (var item in wanted.Take(ChatFileService.MaxPerMessage))
        {
            var (file, error) = await save(item);
            if (file is null)
            {
                notes.Add($"{name(item)} was left out: {error}");
            }
            else
            {
                ids.Add(file.Id);
            }
        }

        var more = wanted.Skip(ChatFileService.MaxPerMessage).Select(name).ToList();
        if (more.Count > 0)
        {
            notes.Add($"Only {ChatFileService.MaxPerMessage} files at once; left out: {string.Join(", ", more.Take(20))}{(more.Count > 20 ? " …" : string.Empty)}");
        }

        return (ids, notes);
    }

    /// <summary>Saves what a tool fetched, unless the same bytes came from the same source before: a page read on, an attachment asked for twice stay one file.</summary>
    public static async Task<FileSaved> OnceAsync(IToolFiles files, string name, Stream content, ChatFileSource source, string? hint, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        await content.CopyToAsync(bytes, ct);
        bytes.Position = 0;
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(bytes, ct));
        if ((await files.ListAsync(ct)).FirstOrDefault(f => f.Source == source && f.Sha256 == hash) is { } known)
        {
            return new FileSaved(known);
        }

        bytes.Position = 0;
        return await files.SaveAsync(name, bytes, source, hint, ct);
    }

    /// <summary>What a model can do with a picture or a scan a tool brought.</summary>
    public static string Seen(ChatFile file, bool vision)
        => vision ? "You see it below." : $"Your model does not read pictures: the person sees the {(file.IsScan ? "scan" : "picture")}, you do not.";
}
