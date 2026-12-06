namespace GameSaveSync.Core.Manifest;

/// <summary>Regra de ficheiros/pastas de um jogo (já filtrada para Windows).</summary>
public sealed class ManifestFileRule
{
    /// <summary>Caminho com placeholders, ex.: "&lt;winDocuments&gt;/My Games/X/*.sav".</summary>
    public string Path { get; set; } = "";
    /// <summary>Verdadeiro se for "save" ou se não tiver tags (tratado como save por segurança).</summary>
    public bool Save { get; set; }
    /// <summary>Verdadeiro se tiver a tag "config" (definições; ex.: gráficos).</summary>
    public bool Config { get; set; }
}

public sealed class ManifestRegistryRule
{
    public string Key { get; set; } = "";
    public bool Save { get; set; }
    public bool Config { get; set; }
}

public sealed class ManifestGame
{
    public string Name { get; set; } = "";
    public long? SteamId { get; set; }
    public long? GogId { get; set; }
    public List<string> InstallDirs { get; set; } = new();
    public List<ManifestFileRule> Files { get; set; } = new();
    public List<ManifestRegistryRule> Registry { get; set; } = new();
}

/// <summary>Versão compacta do manifesto do Ludusavi, só com o que a app precisa.</summary>
public sealed class ManifestCache
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Source { get; set; } = "";
    public DateTime GeneratedUtc { get; set; }
    public List<ManifestGame> Games { get; set; } = new();
    /// <summary>Nome alternativo -> nome canónico.</summary>
    public Dictionary<string, string> Aliases { get; set; } = new();
}

public sealed class ManifestMeta
{
    public string? ETag { get; set; }
    public DateTime DownloadedUtc { get; set; }
    public string? Source { get; set; }
    public int GameCount { get; set; }
}
