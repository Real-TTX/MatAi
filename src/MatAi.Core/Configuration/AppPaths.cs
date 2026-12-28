namespace MatAi.Core.Configuration;

/// <summary>
/// The layout of the data folder (<see cref="MatAiOptions.DataPath"/>, in Docker the volume <c>/data</c>): the database, the settings, the files of the chat and the keys of Data Protection
/// (cookies and the encrypted keys of the profiles: losing them means entering every provider key again).
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string dataPath)
    {
        DataPath = dataPath;
        ConfigPath = Path.Combine(dataPath, "config");
        KeysPath = Path.Combine(dataPath, "dataprotection-keys");
        FilesPath = Path.Combine(dataPath, "files");
        DatabasePath = Path.Combine(dataPath, "matai.db");
    }

    public string DataPath { get; }

    /// <summary>JSON configuration files (system.json).</summary>
    public string ConfigPath { get; }

    /// <summary>The keys of ASP.NET Core Data Protection (cookies, the provider keys of the profiles, TOTP secrets).</summary>
    public string KeysPath { get; }

    /// <summary>The files of the chat: the bytes, the text taken out of them and the pictures made from them, under random names (<c>ChatFile.StorageKey</c>).</summary>
    public string FilesPath { get; }

    public string DatabasePath { get; }

    public string SqliteConnectionString => $"Data Source={DatabasePath}";

    /// <summary>Creates the data directories if they do not yet exist.</summary>
    public void EnsureCreated()
    {
        foreach (var path in new[] { DataPath, ConfigPath, KeysPath, FilesPath })
        {
            Directory.CreateDirectory(path);
        }
    }
}
