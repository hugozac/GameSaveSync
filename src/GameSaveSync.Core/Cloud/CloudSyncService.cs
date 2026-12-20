using System.Text.Json;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Saves;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

public enum SyncAction
{
    /// <summary>Já estava tudo igual.</summary>
    InSync,
    /// <summary>Os saves desta máquina eram mais recentes: foram enviados.</summary>
    Uploaded,
    /// <summary>Havia saves mais recentes na cloud: foram restaurados aqui.</summary>
    Restored,
    /// <summary>Ambos mudaram: nada foi alterado (escolhe --keep-local ou --keep-cloud).</summary>
    Conflict,
    /// <summary>Sem saves aqui nem na cloud.</summary>
    NothingToSync,
    /// <summary>Há saves na cloud, mas este PC não tem o jogo instalado (precisa da pasta de instalação).</summary>
    PendingInstall,
    Failed,
}

public enum ConflictChoice { Ask, KeepLocal, KeepCloud }

public sealed record SyncOutcome(string Game, SyncAction Action, string Message, int Uploaded = 0, int Downloaded = 0);

public sealed record RemoteGame(string Folder, string GameName, SnapshotMetadata Latest);

/// <summary>
/// Sincroniza snapshots entre esta máquina e a cloud e decide, por jogo, se envia, restaura ou há conflito.
///
/// Regra de ouro: nunca se perde progresso. Só se restaura automaticamente quando esta máquina
/// NÃO mudou nada desde a última sincronização; se ambos os lados mudaram, pára e pergunta.
/// </summary>
public sealed class CloudSyncService
{
    private readonly ICloudStore _cloud;
    private readonly SaveManager _manager;
    private readonly UserSettings _settings;

    public CloudSyncService(ICloudStore cloud, SaveManager manager, UserSettings settings)
    {
        _cloud = cloud;
        _manager = manager;
        _settings = settings;
    }

    // ───────────── Jogo a jogo ─────────────

    public async Task<SyncOutcome> SyncGameAsync(ManifestGame game, ResolveContext ctx, TrackedGame? tracked,
        ConflictChoice choice = ConflictChoice.Ask, CancellationToken ct = default)
    {
        try
        {
            var (up0, down0) = await ExchangeAsync(game.Name, ct).ConfigureAwait(false);
            var uploaded = up0;
            var downloaded = down0;

            var scan = SaveScanner.Scan(game, ctx, _manager.ScanOptionsFor(tracked));
            _settings.SyncBases.TryGetValue(game.Name, out var baseState);

            // Se nenhum ficheiro mudou (nomes, tamanhos, datas) desde a última sincronização, não os voltamos a ler.
            var signature = ScanSignature(scan);
            var localHash = signature is not null && baseState?.LocalSignature == signature
                ? baseState.ContentHash
                : _manager.Backups.ComputeContentHash(scan);

            // O snapshot mais recente "a sério" (os de segurança antes de restauros não contam como progresso).
            var latest = _manager.Store.List(game.Name)
                .FirstOrDefault(s => s.Metadata.Reason != "pre-restore");

            // 1. Nada em lado nenhum.
            if (latest is null)
            {
                if (localHash is null)
                    return new SyncOutcome(game.Name, SyncAction.NothingToSync, Loc.T("sync.none"));
                return await UploadLocalAsync(game, ctx, tracked, uploaded, downloaded, ct).ConfigureAwait(false);
            }

            // 2. Já está igual.
            if (localHash == latest.Metadata.ContentHash)
            {
                MarkSynced(game.Name, latest.Metadata, signature);
                // Se a troca de snapshots acabou de enviar versões (ex.: um backup manual feito antes), diz-se.
                return uploaded > 0
                    ? new SyncOutcome(game.Name, SyncAction.Uploaded, Loc.T("sync.uploaded"), uploaded, downloaded)
                    : new SyncOutcome(game.Name, SyncAction.InSync, Loc.T("sync.insync"), uploaded, downloaded);
            }

            // 3. Aqui não há saves: traz os da cloud.
            if (localHash is null)
                return Restore(game, latest, ctx, tracked, uploaded, downloaded, safety: false);

            // 4. Há diferenças: quem mudou desde a última sincronização?
            var localChanged = baseState is null || baseState.ContentHash != localHash;
            var cloudChanged = baseState is null || baseState.ContentHash != latest.Metadata.ContentHash;

            if (choice == ConflictChoice.KeepLocal)
                return await UploadLocalAsync(game, ctx, tracked, uploaded, downloaded, ct).ConfigureAwait(false);
            if (choice == ConflictChoice.KeepCloud)
                return Restore(game, latest, ctx, tracked, uploaded, downloaded, safety: true);

            if (localChanged && !cloudChanged)
                return await UploadLocalAsync(game, ctx, tracked, uploaded, downloaded, ct).ConfigureAwait(false);

            if (!localChanged && cloudChanged)
                return Restore(game, latest, ctx, tracked, uploaded, downloaded, safety: true);

            // Ambos mudaram (ou primeira sincronização com saves diferentes dos dois lados).
            var m = latest.Metadata;
            return new SyncOutcome(game.Name, SyncAction.Conflict,
                Loc.T("sync.conflict", m.MachineName, m.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")), uploaded, downloaded);
        }
        catch (Exception ex) when (ex is CloudException or HttpRequestException or IOException or TaskCanceledException)
        {
            if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
            return new SyncOutcome(game.Name, SyncAction.Failed, ex.Message);
        }
    }

    private async Task<SyncOutcome> UploadLocalAsync(ManifestGame game, ResolveContext ctx, TrackedGame? tracked,
        int uploaded, int downloaded, CancellationToken ct)
    {
        var backup = _manager.Backup(game, ctx, tracked, reason: "sync");
        if (backup.Status is BackupStatus.Failed)
            return new SyncOutcome(game.Name, SyncAction.Failed, Loc.T("sync.backupfailed", backup.Error ?? ""));
        if (backup.Status is BackupStatus.NothingToBackup || backup.Snapshot is null)
            return new SyncOutcome(game.Name, SyncAction.NothingToSync, Loc.T("sync.nothing.upload"));

        var (up, down) = await ExchangeAsync(game.Name, ct).ConfigureAwait(false);
        MarkSynced(game.Name, backup.Snapshot, CurrentSignature(game, ctx, tracked));
        return new SyncOutcome(game.Name, SyncAction.Uploaded,
            Loc.T("sync.uploaded.items", backup.Snapshot.Files.Count + backup.Snapshot.Registry.Count),
            uploaded + up, downloaded + down);
    }

    private SyncOutcome Restore(ManifestGame game, SnapshotInfo snapshot, ResolveContext ctx, TrackedGame? tracked,
        int uploaded, int downloaded, bool safety)
    {
        var result = _manager.Restore(game, snapshot, ctx, tracked, safetyBackup: safety);
        if (result.Aborted)
            return new SyncOutcome(game.Name, SyncAction.Failed, string.Join(" ", result.Warnings));

        if (result.FilesRestored == 0 && result.RegistryKeysRestored == 0 && result.Skipped > 0)
            return new SyncOutcome(game.Name, SyncAction.PendingInstall,
                Loc.T("sync.pending", string.Join(" ", result.Warnings.Take(1))).TrimEnd(), uploaded, downloaded);

        MarkSynced(game.Name, snapshot.Metadata, CurrentSignature(game, ctx, tracked));
        var extra = result.Skipped > 0 ? Loc.T("sync.restored.skipped", result.Skipped) : "";
        return new SyncOutcome(game.Name, SyncAction.Restored,
            Loc.T("sync.restored", snapshot.Metadata.MachineName, snapshot.Metadata.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), extra),
            uploaded, downloaded);
    }

    private void MarkSynced(string gameName, SnapshotMetadata snapshot, string? signature) =>
        _settings.SyncBases[gameName] = new SyncBase
        {
            SnapshotId = snapshot.SnapshotId,
            ContentHash = snapshot.ContentHash,
            SyncedUtc = DateTime.UtcNow,
            LocalSignature = signature,
        };

    private string? CurrentSignature(ManifestGame game, ResolveContext ctx, TrackedGame? tracked) =>
        ScanSignature(SaveScanner.Scan(game, ctx, _manager.ScanOptionsFor(tracked)));

    /// <summary>Assinatura de uma análise (null se houver chaves de registo: essas mudam sem alterar ficheiros).</summary>
    internal static string? ScanSignature(SaveScanResult scan)
    {
        if (scan.RegistryKeys.Count > 0 || scan.Files.Count == 0) return null;

        var lines = scan.Files
            .Select(f => $"{f.Placeholder}|{f.RelativePath}|{f.Size}|{f.LastWriteUtc.ToUniversalTime().Ticks}")
            .OrderBy(l => l, StringComparer.Ordinal);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines))));
    }

    // ───────────── Troca de snapshots ─────────────

    /// <summary>
    /// Envia os snapshots locais que faltam na cloud e descarrega os que faltam aqui (só os N mais recentes),
    /// apagando da cloud os mais antigos. O ficheiro .json é sempre o último a ser enviado:
    /// se existir na cloud, o snapshot está completo.
    /// </summary>
    public async Task<(int Uploaded, int Downloaded)> ExchangeAsync(string gameName, CancellationToken ct = default)
    {
        var folder = FileNames.Safe(gameName);
        var keep = Math.Max(1, _settings.MaxSnapshotsPerGame);

        var remoteFiles = await _cloud.ListFilesAsync(folder, ct).ConfigureAwait(false);
        var remoteNames = new HashSet<string>(remoteFiles.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        var remoteComplete = remoteNames
            .Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(n => Path.GetFileNameWithoutExtension(n))
            .Where(b => remoteNames.Contains(b + ".zip"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var local = _manager.Store.List(gameName);
        var localBases = local.Select(s => Path.GetFileNameWithoutExtension(s.ZipPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var uploaded = 0;
        foreach (var snap in local)
        {
            // Os snapshots de segurança (antes de restauros) são cópias locais: não vão para a cloud.
            if (snap.Metadata.Reason == "pre-restore") continue;

            var baseName = Path.GetFileNameWithoutExtension(snap.ZipPath);
            if (remoteComplete.Contains(baseName)) continue;

            if (!remoteNames.Contains(baseName + ".zip"))
                await _cloud.UploadAsync(folder, baseName + ".zip", await File.ReadAllBytesAsync(snap.ZipPath, ct).ConfigureAwait(false), ct)
                    .ConfigureAwait(false);

            var sidecar = SnapshotStore.SidecarPath(snap.ZipPath);
            if (!File.Exists(sidecar)) SnapshotStore.WriteSidecar(snap.ZipPath, snap.Metadata);
            await _cloud.UploadAsync(folder, baseName + ".json", await File.ReadAllBytesAsync(sidecar, ct).ConfigureAwait(false), ct)
                .ConfigureAwait(false);

            remoteComplete.Add(baseName);
            uploaded++;
        }

        // Os nomes começam pela data (UTC), por isso a ordem alfabética é a ordem cronológica.
        var newestRemote = remoteComplete.OrderByDescending(n => n, StringComparer.Ordinal).ToList();

        var downloaded = 0;
        var dir = _manager.Store.GameDir(gameName);
        foreach (var baseName in newestRemote.Take(keep))
        {
            if (localBases.Contains(baseName)) continue;

            Directory.CreateDirectory(dir);
            var zipBytes = await _cloud.DownloadAsync(folder, baseName + ".zip", ct).ConfigureAwait(false);
            var jsonBytes = await _cloud.DownloadAsync(folder, baseName + ".json", ct).ConfigureAwait(false);

            var zipPath = Path.Combine(dir, baseName + ".zip");
            var tmp = zipPath + ".tmp";
            await File.WriteAllBytesAsync(tmp, zipBytes, ct).ConfigureAwait(false);
            File.Move(tmp, zipPath, overwrite: true);
            // O .json só aparece depois do .zip estar completo.
            await File.WriteAllBytesAsync(SnapshotStore.SidecarPath(zipPath), jsonBytes, ct).ConfigureAwait(false);
            downloaded++;
        }

        // Retenção: a cloud também só guarda as últimas N versões.
        foreach (var old in newestRemote.Skip(keep))
        {
            await _cloud.DeleteAsync(folder, old + ".json", ct).ConfigureAwait(false);
            await _cloud.DeleteAsync(folder, old + ".zip", ct).ConfigureAwait(false);
        }

        return (uploaded, downloaded);
    }

    // ───────────── Descoberta (outra máquina já tem backups) ─────────────

    /// <summary>Jogos que têm backups na cloud, com o snapshot mais recente de cada um.</summary>
    public async Task<List<RemoteGame>> DiscoverRemoteGamesAsync(CancellationToken ct = default)
    {
        var result = new List<RemoteGame>();

        foreach (var folder in await _cloud.ListFoldersAsync(ct).ConfigureAwait(false))
        {
            var files = await _cloud.ListFilesAsync(folder, ct).ConfigureAwait(false);
            var names = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var newestJson = names
                .Where(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                .Where(n => names.Contains(Path.GetFileNameWithoutExtension(n) + ".zip"))
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .FirstOrDefault();
            if (newestJson is null) continue;

            try
            {
                var bytes = await _cloud.DownloadAsync(folder, newestJson, ct).ConfigureAwait(false);
                var meta = JsonSerializer.Deserialize<SnapshotMetadata>(bytes);
                if (meta is not null && !string.IsNullOrWhiteSpace(meta.GameName))
                    result.Add(new RemoteGame(folder, meta.GameName, meta));
            }
            catch (JsonException) { }
        }

        return result.OrderBy(r => r.GameName, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
