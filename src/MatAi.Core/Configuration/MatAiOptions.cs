namespace MatAi.Core.Configuration;

/// <summary>
/// Options bound from configuration (section <c>MatAi</c>, environment <c>MatAi__DataPath</c>, ...). Everything the app writes lives under <see cref="DataPath"/>,
/// a mounted Docker volume. What an administrator changes at runtime is in <see cref="SystemConfig"/> instead.
/// </summary>
public sealed class MatAiOptions
{
    public const string SectionName = "MatAi";

    /// <summary>Root data directory (database, config, keys). Container default: <c>/data</c>.</summary>
    public string DataPath { get; set; } = "/data";
}
