namespace GameSaveSync.Core.Config;

/// <summary>Locais onde a aplicação guarda os seus dados locais.</summary>
public sealed class AppPaths
{
    public AppPaths(string dataDir) => DataDir = dataDir;

    public string DataDir { get; }
    public string ManifestDir => Path.Combine(DataDir, "manifest");
    public string ManifestCacheFile => Path.Combine(ManifestDir, "manifest-cache.json");
    public string ManifestMetaFile => Path.Combine(ManifestDir, "manifest-meta.json");
    public string SettingsFile => Path.Combine(DataDir, "settings.json");
    public string DefaultBackupRoot => Path.Combine(DataDir, "backups");

    /// <summary>%LOCALAPPDATA%\GameSaveSync (ou o valor de GSS_DATA_DIR, útil para testes).</summary>
    public static AppPaths Default()
    {
        var overrideDir = Environment.GetEnvironmentVariable("GSS_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return new AppPaths(overrideDir);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(Path.Combine(local, "GameSaveSync"));
    }
}
