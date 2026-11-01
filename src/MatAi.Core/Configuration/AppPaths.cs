namespace MatAi.Core.Configuration;

/// <summary>
/// The layout of the data folder (<see cref="MatAiOptions.DataPath"/>, in Docker the volume <c>/data</c>): the database, the settings and the keys of Data Protection
/// (cookies and the encrypted keys of the profiles: losing them means entering every provider key again).
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string dataPath)
    {
        DataPath = dataPath;
        ConfigPath = Path.Combine(dataPath, "config");
        KeysPath = Path.Combine(dataPath, "dataprotection-keys");
        DatabasePath = Path.Combine(dataPath, "matai.db");
    }

    public string DataPath { get; }

    /// <summary>JSON configuration files (system.json).</summary>
    public string ConfigPath { get; }

    /// <summary>The keys of ASP.NET Core Data Protection (cookies, the provider keys of the profiles, TOTP secrets).</summary>
    public string KeysPath { get; }

    public string DatabasePath { get; }

    public string SqliteConnectionString => $"Data Source={DatabasePath}";

    /// <summary>Creates the data directories if they do not yet exist.</summary>
    public void EnsureCreated()
    {
        foreach (var path in new[] { DataPath, ConfigPath, KeysPath })
        {
            Directory.CreateDirectory(path);
        }
    }
}
