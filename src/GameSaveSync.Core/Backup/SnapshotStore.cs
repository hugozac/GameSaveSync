using System.IO.Compression;
using System.Text.Json;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Backup;

public sealed class SnapshotFileEntry
{
    public string Placeholder { get; set; } = "";
    public string RelativePath { get; set; } = "";
    /// <summary>Nome da entrada dentro do ZIP.</summary>
    public string EntryName { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTime LastWriteUtc { get; set; }
}

public sealed class SnapshotRegistryEntry
{
    public string Key { get; set; } = "";
    public string EntryName { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class SnapshotMetadata
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string GameName { get; set; } = "";
    public string SnapshotId { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string MachineName { get; set; } = "";
    /// <summary>"manual", "pre-restore", ...</summary>
    public string Reason { get; set; } = "manual";
    public string AppVersion { get; set; } = "";
    public long TotalBytes { get; set; }
    /// <summary>Hash do conteúdo; dois snapshots com o mesmo valor têm exatamente os mesmos saves.</summary>
    public string ContentHash { get; set; } = "";
    public List<SnapshotFileEntry> Files { get; set; } = new();
    public List<SnapshotRegistryEntry> Registry { get; set; } = new();
}

public sealed record SnapshotInfo(SnapshotMetadata Metadata, string ZipPath);

/// <summary>Organização dos snapshots em disco: &lt;raiz&gt;\&lt;jogo&gt;\&lt;data&gt;_&lt;id&gt;.zip (+ .json ao lado).</summary>
public sealed class SnapshotStore
{
    public const string MetadataEntryName = "snapshot.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string Root { get; }

    public SnapshotStore(string root) => Root = root;

    public string GameDir(string gameName) => Path.Combine(Root, FileNames.Safe(gameName));

    public List<SnapshotInfo> List(string gameName)
    {
        var dir = GameDir(gameName);
        var result = new List<SnapshotInfo>();
        if (!Directory.Exists(dir)) return result;

        foreach (var zip in Directory.EnumerateFiles(dir, "*.zip"))
        {
            var meta = ReadMetadata(zip);
            if (meta is not null) result.Add(new SnapshotInfo(meta, zip));
        }

        return result.OrderByDescending(s => s.Metadata.CreatedUtc).ToList();
    }

    public SnapshotInfo? GetLatest(string gameName) => List(gameName).FirstOrDefault();

    public IEnumerable<string> GamesWithBackups()
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(Root))
            if (Directory.EnumerateFiles(dir, "*.zip").Any())
            {
                var latest = Directory.EnumerateFiles(dir, "*.zip").Select(ReadMetadata).FirstOrDefault(m => m is not null);
                if (latest is not null) yield return latest.GameName;
            }
    }

    public static string SidecarPath(string zipPath) => Path.ChangeExtension(zipPath, ".json");

    public static void WriteSidecar(string zipPath, SnapshotMetadata meta) =>
        File.WriteAllText(SidecarPath(zipPath), JsonSerializer.Serialize(meta, JsonOptions));

    public static string Serialize(SnapshotMetadata meta) => JsonSerializer.Serialize(meta, JsonOptions);

    /// <summary>Lê os metadados do ficheiro .json ao lado do ZIP; se não existir, abre o ZIP.</summary>
    public static SnapshotMetadata? ReadMetadata(string zipPath)
    {
        try
        {
            var sidecar = SidecarPath(zipPath);
            if (File.Exists(sidecar))
                return JsonSerializer.Deserialize<SnapshotMetadata>(File.ReadAllText(sidecar));

            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry(MetadataEntryName);
            if (entry is null) return null;
            using var s = entry.Open();
            return JsonSerializer.Deserialize<SnapshotMetadata>(s);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    public void Delete(SnapshotInfo snapshot)
    {
        try { File.Delete(snapshot.ZipPath); } catch (IOException) { }
        try { File.Delete(SidecarPath(snapshot.ZipPath)); } catch (IOException) { }
    }
}
