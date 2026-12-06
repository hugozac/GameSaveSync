using System.Text.Json;

namespace GameSaveSync.Core.Config;

/// <summary>Jogo que o utilizador escolheu incluir nos backups.</summary>
public sealed class TrackedGame
{
    /// <summary>Nome do jogo no manifesto (identificador estável entre máquinas).</summary>
    public string Name { get; set; } = "";
    public string? InstallDir { get; set; }
    /// <summary>Raiz da loja (ex.: pasta do Steam), usada pelo placeholder &lt;root&gt;.</summary>
    public string? StoreRoot { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Padrões glob a excluir (ex.: "*.log", "Config/**").</summary>
    public List<string> Exclude { get; set; } = new();
}

public sealed class UserSettings
{
    /// <summary>Pasta onde ficam os snapshots. Vazio = pasta por defeito dentro dos dados da app.</summary>
    public string? BackupRoot { get; set; }
    public List<string> ExtraGameFolders { get; set; } = new();
    /// <summary>Nome detetado (normalizado) -> nome no manifesto.</summary>
    public Dictionary<string, string> ManualMappings { get; set; } = new();
    public Dictionary<string, TrackedGame> TrackedGames { get; set; } = new();
    public int MaxSnapshotsPerGame { get; set; } = 10;
    /// <summary>Se verdadeiro, inclui também ficheiros marcados apenas como "config" (não recomendado).</summary>
    public bool IncludeConfigOnlyFiles { get; set; }

    public string EffectiveBackupRoot(AppPaths paths) =>
        string.IsNullOrWhiteSpace(BackupRoot) ? paths.DefaultBackupRoot : BackupRoot!;
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _file;

    public SettingsStore(AppPaths paths) => _file = paths.SettingsFile;

    public UserSettings Load()
    {
        UserSettings s;
        try
        {
            s = File.Exists(_file)
                ? JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(_file)) ?? new UserSettings()
                : new UserSettings();
        }
        catch (JsonException)
        {
            s = new UserSettings();
        }

        // Garante comparação sem distinção de maiúsculas/minúsculas.
        s.ManualMappings = new Dictionary<string, string>(s.ManualMappings, StringComparer.OrdinalIgnoreCase);
        s.TrackedGames = new Dictionary<string, TrackedGame>(s.TrackedGames, StringComparer.OrdinalIgnoreCase);
        return s;
    }

    public void Save(UserSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, _file, overwrite: true);
    }
}
