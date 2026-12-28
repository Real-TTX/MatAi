using MatAi.Core.Entities;
using MatAi.Core.Files;

namespace MatAi.Web.Support;

/// <summary>How a file of the chat looks on a page: its icon and its line of type and size (<c>_Files</c>; js/matai.js has the same two for what it draws, keep both alike).</summary>
public static class FileView
{
    public static string Icon(ChatFile file) => file.Kind == ChatFileKind.Image ? "image" : Extension(file.Name) switch
    {
        "xlsx" or "ods" or "csv" or "tsv" => "table",
        "eml" => "mail",
        "zip" or "7z" or "rar" or "gz" or "tar" => "archive",
        _ => file.Kind == ChatFileKind.Other ? "file" : "file-text",
    };

    /// <summary><c>PDF, 1.2 MB</c>.</summary>
    public static string Meta(ChatFile file)
        => (Extension(file.Name) is { Length: > 0 and <= 5 } type ? type.ToUpperInvariant() + ", " : string.Empty) + ChatFileService.Size(file.Size);

    /// <summary>The size a picture has when it stands alone: at most 320 by 288, never larger than it is; the page keeps this room while it loads.</summary>
    public static (int Width, int Height)? Shown(ChatFile file)
    {
        if (file.Width is not (> 0 and var width) || file.Height is not (> 0 and var height))
        {
            return null;
        }

        var scale = Math.Min(1d, Math.Min(320d / width, 288d / height));
        return (Math.Max(1, (int)Math.Floor((width * scale) + 0.5)), Math.Max(1, (int)Math.Floor((height * scale) + 0.5)));
    }

    private static string Extension(string name) => Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
}
