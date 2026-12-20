using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GameSaveSync.Core.Saves;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Backup;

public enum BackupStatus { Created, Unchanged, NothingToBackup, Failed }

public sealed class BackupResult
{
    public BackupStatus Status { get; init; }
    public SnapshotMetadata? Snapshot { get; init; }
    public string? ZipPath { get; init; }
    public List<string> Warnings { get; init; } = new();
    public string? Error { get; init; }
}

/// <summary>
/// Cria snapshots (ZIP) dos saves de um jogo. Os caminhos ficam guardados como
/// "placeholder + caminho relativo", para poderem ser restaurados noutra máquina.
/// </summary>
public sealed class BackupService
{
    private readonly SnapshotStore _store;
    private readonly int _maxSnapshots;
    private readonly string _machine;

    public BackupService(SnapshotStore store, int maxSnapshots = 10, string? machineName = null)
    {
        _store = store;
        _maxSnapshots = Math.Max(1, maxSnapshots);
        _machine = machineName ?? Environment.MachineName;
    }

    public BackupResult Backup(string gameName, SaveScanResult scan, string reason = "manual")
    {
        if (!scan.HasSaves)
            return new BackupResult { Status = BackupStatus.NothingToBackup };

        var latest = _store.GetLatest(gameName);

        // Atalho rápido: nada mudou (mesmos ficheiros, tamanhos e datas) -> não gasta CPU a comprimir.
        if (latest is not null && scan.RegistryKeys.Count == 0 && latest.Metadata.Registry.Count == 0 &&
            SameSignature(latest.Metadata, scan))
            return new BackupResult { Status = BackupStatus.Unchanged, Snapshot = latest.Metadata, ZipPath = latest.ZipPath };

        var dir = _store.GameDir(gameName);
        Directory.CreateDirectory(dir);

        var created = DateTime.UtcNow;
        var id = Guid.NewGuid().ToString("N")[..6];
        // Milissegundos no nome: a ordem alfabética tem de ser a ordem cronológica (a cloud usa-a para decidir o que manter).
        var baseName = $"{created:yyyyMMdd-HHmmssfff}_{id}";
        var zipPath = Path.Combine(dir, baseName + ".zip");
        var tmp = zipPath + ".tmp";

        var meta = new SnapshotMetadata
        {
            GameName = gameName,
            SnapshotId = id,
            CreatedUtc = created,
            MachineName = _machine,
            Reason = reason,
            AppVersion = typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "",
        };
        var warnings = new List<string>();
        var unchanged = false;

        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var f in scan.Files)
                {
                    try
                    {
                        // Abre primeiro: se o ficheiro estiver bloqueado, não fica uma entrada vazia no ZIP.
                        using var src = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);

                        var entryName = $"files/{f.Placeholder}/{f.RelativePath}";
                        var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                        entry.LastWriteTime = ClampZipTime(f.LastWriteUtc);

                        string hash;
                        long size;
                        using (var es = entry.Open())
                            (hash, size) = CopyAndHash(src, es);

                        meta.Files.Add(new SnapshotFileEntry
                        {
                            Placeholder = f.Placeholder,
                            RelativePath = f.RelativePath,
                            EntryName = entryName,
                            Size = size,
                            Sha256 = hash,
                            LastWriteUtc = f.LastWriteUtc,
                        });
                        meta.TotalBytes += size;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        warnings.Add(Loc.T("backup.unreadable", f.RelativePath, ex.Message));
                    }
                }

                var regIndex = 0;
                foreach (var key in scan.RegistryKeys)
                {
                    var json = RegistrySnapshot.DumpToJson(key);
                    if (json is null)
                    {
                        warnings.Add(Loc.T("backup.registry.skipped", key));
                        continue;
                    }

                    var entryName = $"registry/{regIndex++}.json";
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                    using (var es = entry.Open())
                        es.Write(json, 0, json.Length);

                    meta.Registry.Add(new SnapshotRegistryEntry
                    {
                        Key = key,
                        EntryName = entryName,
                        Sha256 = Convert.ToHexString(SHA256.HashData(json)),
                    });
                    meta.TotalBytes += json.Length;
                }

                if (meta.Files.Count == 0 && meta.Registry.Count == 0)
                {
                    unchanged = false; // tratado abaixo como NothingToBackup
                }
                else
                {
                    meta.ContentHash = ComputeContentHash(meta);

                    if (latest is not null && latest.Metadata.ContentHash == meta.ContentHash)
                    {
                        unchanged = true;
                    }
                    else
                    {
                        var metaEntry = zip.CreateEntry(SnapshotStore.MetadataEntryName, CompressionLevel.Fastest);
                        using var ms = metaEntry.Open();
                        var bytes = Encoding.UTF8.GetBytes(SnapshotStore.Serialize(meta));
                        ms.Write(bytes, 0, bytes.Length);
                    }
                }
            }

            if (meta.Files.Count == 0 && meta.Registry.Count == 0)
            {
                TryDelete(tmp);
                return new BackupResult { Status = BackupStatus.NothingToBackup, Warnings = warnings };
            }

            if (unchanged)
            {
                TryDelete(tmp);
                return new BackupResult
                {
                    Status = BackupStatus.Unchanged,
                    Snapshot = latest!.Metadata,
                    ZipPath = latest.ZipPath,
                    Warnings = warnings,
                };
            }

            File.Move(tmp, zipPath, overwrite: true);
            SnapshotStore.WriteSidecar(zipPath, meta);
            Prune(gameName);

            return new BackupResult { Status = BackupStatus.Created, Snapshot = meta, ZipPath = zipPath, Warnings = warnings };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(tmp);
            return new BackupResult { Status = BackupStatus.Failed, Error = ex.Message, Warnings = warnings };
        }
    }

    /// <summary>
    /// Calcula o hash do conteúdo atual dos saves (o mesmo que ficaria num snapshot), sem escrever nada.
    /// Devolve null se não houver nada para guardar.
    /// </summary>
    public string? ComputeContentHash(SaveScanResult scan)
    {
        var lines = new List<string>();

        foreach (var f in scan.Files)
        {
            try
            {
                using var src = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
                var hash = Convert.ToHexString(SHA256.HashData(src));
                lines.Add($"f|{f.Placeholder}|{f.RelativePath}|{hash}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ficheiro bloqueado: tal como no backup, é ignorado.
            }
        }

        foreach (var key in scan.RegistryKeys)
        {
            var json = RegistrySnapshot.DumpToJson(key);
            if (json is not null)
                lines.Add($"r|{key}|{Convert.ToHexString(SHA256.HashData(json))}");
        }

        if (lines.Count == 0) return null;
        lines.Sort(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    private void Prune(string gameName)
    {
        var all = _store.List(gameName);
        foreach (var old in all.Skip(_maxSnapshots))
            _store.Delete(old);
    }

    private static bool SameSignature(SnapshotMetadata meta, SaveScanResult scan)
    {
        if (meta.Files.Count != scan.Files.Count) return false;

        var a = new HashSet<string>(meta.Files.Select(f => Sig(f.Placeholder, f.RelativePath, f.Size, f.LastWriteUtc)));
        return scan.Files.All(f => a.Contains(Sig(f.Placeholder, f.RelativePath, f.Size, f.LastWriteUtc)));
    }

    private static string Sig(string placeholder, string rel, long size, DateTime lastWriteUtc) =>
        $"{placeholder}|{rel}|{size}|{lastWriteUtc.ToUniversalTime().Ticks}";

    private static string ComputeContentHash(SnapshotMetadata meta)
    {
        var lines = meta.Files.Select(f => $"f|{f.Placeholder}|{f.RelativePath}|{f.Sha256}")
            .Concat(meta.Registry.Select(r => $"r|{r.Key}|{r.Sha256}"))
            .OrderBy(l => l, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    internal static (string Hash, long Size) CopyAndHash(Stream src, Stream dst)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, n);
            dst.Write(buffer, 0, n);
            total += n;
        }
        return (Convert.ToHexString(hash.GetHashAndReset()), total);
    }

    private static DateTimeOffset ClampZipTime(DateTime utc)
    {
        var min = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var max = new DateTime(2107, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var u = utc.Kind == DateTimeKind.Utc ? utc : utc.ToUniversalTime();
        if (u < min) u = min;
        if (u > max) u = max;
        return new DateTimeOffset(u);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
    }
}
