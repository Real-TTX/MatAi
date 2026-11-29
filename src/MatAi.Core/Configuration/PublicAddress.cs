namespace MatAi.Core.Configuration;

/// <summary>
/// The public address MatOS gives MatAi (<c>MAT_PUBLIC_URL</c>, the host reads it), without a trailing slash; null when it is not known. The setting Public
/// address of the settings page comes first.
/// </summary>
public sealed record PublicAddress(string? Url)
{
    public static PublicAddress From(string? value)
        => new(Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https" ? url.ToString().TrimEnd('/') : null);

    /// <summary>The address to link to: the setting, else this one.</summary>
    public string? Base(SystemConfig config) => config.PublicUrl?.TrimEnd('/') ?? Url;
}
