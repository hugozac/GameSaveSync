using System.IO.Compression;
using System.Security.Cryptography;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Saves;

namespace GameSaveSync.Core.Backup;

public sealed class RestoreResult
{
    public int FilesRestored { get; set; }
    public int RegistryKeysRestored { get; set; }
    public int Skipped { get; set; }
    public List<string> Warnings { get; } = new();
    /// <summary>Resultado do backup de segurança feito antes de restaurar (se aplicável).</summary>
    public BackupResult? SafetyBackup { get; set; }
    public bool Aborted { get; set; }
}

/// <summary>Restaura um snapshot, resolvendo os placeholders para esta máquina.</summary>
public sealed class RestoreService
{
    public RestoreResult Restore(SnapshotInfo snapshot, ResolveContext ctx)
    {
        var result = new RestoreResult();
        var meta = snapshot.Metadata;

        using var zip = ZipFile.OpenRead(snapshot.ZipPath);

        foreach (var f in meta.Files)
        {
            var baseDir = ctx.ResolvePlaceholderDir(f.Placeholder);
            if (string.IsNullOrEmpty(baseDir))
            {
                result.Skipped++;
                result.Warnings.Add($"'{f.RelativePath}': a pasta <{f.Placeholder}> não é conhecida nesta máquina " +
                                    "(o jogo está instalado?).");
                continue;
            }

            var target = SafeCombine(baseDir, f.RelativePath);
            if (target is null)
            {
                result.Skipped++;
                result.Warnings.Add($"Caminho inseguro ignorado: {f.RelativePath}");
                continue;
            }

            var entry = zip.GetEntry(f.EntryName);
            if (entry is null)
            {
                result.Skipped++;
                result.Warnings.Add($"Entrada em falta no backup: {f.EntryName}");
                continue;
            }

            var tmp = target + ".gss-tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                string hash;
                using (var src = entry.Open())
                using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    (hash, _) = BackupService.CopyAndHash(src, dst);

                if (!string.Equals(hash, f.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tmp);
                    result.Skipped++;
                    result.Warnings.Add($"'{f.RelativePath}': o conteúdo no backup está corrompido (hash diferente).");
                    continue;
                }

                if (File.Exists(target))
                    File.SetAttributes(target, FileAttributes.Normal);

                File.Move(tmp, target, overwrite: true);
                File.SetLastWriteTimeUtc(target, f.LastWriteUtc);
                result.FilesRestored++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
                result.Skipped++;
                result.Warnings.Add($"'{f.RelativePath}': {ex.Message} (o jogo está a correr?)");
            }
        }

        foreach (var r in meta.Registry)
        {
            var entry = zip.GetEntry(r.EntryName);
            if (entry is null) { result.Skipped++; continue; }

            using var ms = new MemoryStream();
            using (var s = entry.Open()) s.CopyTo(ms);

            if (RegistrySnapshot.RestoreFromJson(ms.ToArray()))
                result.RegistryKeysRestored++;
            else
            {
                result.Skipped++;
                result.Warnings.Add($"Não foi possível restaurar a chave de registo {r.Key}.");
            }
        }

        return result;
    }

    /// <summary>Junta pasta base e caminho relativo, recusando qualquer coisa que saia da pasta base.</summary>
    internal static string? SafeCombine(string baseDir, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var rel = relative.Replace('\\', '/');
        if (rel.StartsWith('/') || rel.Split('/').Any(p => p == "..")) return null;

        var baseFull = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(baseFull, rel.Replace('/', Path.DirectorySeparatorChar)));

        return full.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}

/// <summary>
/// Fachada simples para a UI/CLI: faz scan + backup, e restauro com backup de segurança.
/// </summary>
public sealed class SaveManager
{
    private readonly UserSettings _settings;

    public SnapshotStore Store { get; }
    public BackupService Backups { get; }

    public SaveManager(AppPaths paths, UserSettings settings, string? machineName = null)
    {
        _settings = settings;
        Store = new SnapshotStore(settings.EffectiveBackupRoot(paths));
        Backups = new BackupService(Store, settings.MaxSnapshotsPerGame, machineName);
    }

    public ScanOptions ScanOptionsFor(TrackedGame? tracked) => new()
    {
        IncludeConfigOnly = _settings.IncludeConfigOnlyFiles,
        ExcludeGlobs = tracked?.Exclude ?? new List<string>(),
    };

    public BackupResult Backup(ManifestGame game, ResolveContext ctx, TrackedGame? tracked, string reason = "manual")
    {
        var scan = SaveScanner.Scan(game, ctx, ScanOptionsFor(tracked));
        return Backups.Backup(game.Name, scan, reason);
    }

    /// <summary>Restaura um snapshot. Antes, guarda o estado atual (a menos que seja desativado).</summary>
    public RestoreResult Restore(ManifestGame game, SnapshotInfo snapshot, ResolveContext ctx,
        TrackedGame? tracked, bool safetyBackup = true)
    {
        BackupResult? safety = null;
        if (safetyBackup)
        {
            safety = Backup(game, ctx, tracked, reason: "pre-restore");
            if (safety.Status == BackupStatus.Failed)
            {
                // Se não conseguimos proteger os saves atuais, não os sobrescrevemos.
                var aborted = new RestoreResult { SafetyBackup = safety, Aborted = true };
                aborted.Warnings.Add("Falhou o backup de segurança dos saves atuais; restauro cancelado: " + safety.Error);
                return aborted;
            }
        }

        var result = new RestoreService().Restore(snapshot, ctx);
        result.SafetyBackup = safety;
        return result;
    }
}
