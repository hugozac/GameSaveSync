using System.Text.Json;
using GameSaveSync.Core.Util;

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
    /// <summary>De onde veio o jogo ao ser marcado: Steam, GOG, Epic, Registo, Pasta ou Saves (só se encontraram saves).</summary>
    public string? Source { get; set; }
    /// <summary>Padrões glob a excluir (ex.: "*.log", "Config/**").</summary>
    public List<string> Exclude { get; set; } = new();
}

/// <summary>Último estado sincronizado de um jogo nesta máquina (base para detetar o que mudou).</summary>
public sealed class SyncBase
{
    public string SnapshotId { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public DateTime SyncedUtc { get; set; }
    /// <summary>
    /// Assinatura barata (nomes, tamanhos e datas) dos ficheiros nesse momento. Se não mudou, sabemos que os saves
    /// são iguais sem ter de os ler e calcular hashes outra vez (importante para verificações frequentes).
    /// </summary>
    public string? LocalSignature { get; set; }
}

public sealed class UserSettings
{
    /// <summary>Identificador desta instalação (gerado uma vez).</summary>
    public string MachineId { get; set; } = "";
    /// <summary>ID da aplicação registada no portal Azure (Microsoft Entra) para o login OneDrive.</summary>
    public string? CloudClientId { get; set; }
    /// <summary>Língua da interface: "pt" (por defeito), "en" ou "auto" (a do Windows).</summary>
    public string Language { get; set; } = "pt";
    /// <summary>Chave (gratuita) da SteamGridDB para capas de jogos que não existem na Steam. Opcional.</summary>
    public string? SteamGridDbApiKey { get; set; }
    /// <summary>Nome do jogo -> último estado sincronizado nesta máquina.</summary>
    public Dictionary<string, SyncBase> SyncBases { get; set; } = new();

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
        s.SyncBases = new Dictionary<string, SyncBase>(s.SyncBases, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(s.MachineId)) s.MachineId = Guid.NewGuid().ToString("N");
        return s;
    }

    /// <summary>
    /// Lê a configuração mais recente do disco, aplica a alteração e grava. Usado pelo agente em segundo plano,
    /// para não pisar alterações feitas entretanto pela linha de comandos.
    /// </summary>
    public UserSettings Update(Action<UserSettings> change)
    {
        var fresh = Load();
        change(fresh);
        Save(fresh);
        return fresh;
    }

    public void Save(UserSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
        File.Move(tmp, _file, overwrite: true);
    }
}
