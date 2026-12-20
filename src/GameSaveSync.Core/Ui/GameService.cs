using System.Collections.Concurrent;
using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Library;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Ui;

public sealed class GameCard
{
    public string Name { get; set; } = "";
    public long? SteamId { get; set; }
    public bool Tracked { get; set; }
    /// <summary>Plataforma de origem (Steam, GOG, Epic, Registo, Pasta, Saves), se conhecida.</summary>
    public string? Source { get; set; }
    /// <summary>running | syncing | conflict | error | pending | synced | new | cloud | untracked</summary>
    public string State { get; set; } = "new";
    public string StateText { get; set; } = "";
    public string? InstallDir { get; set; }
    public bool Installed { get; set; }
    public DateTime? LastBackupUtc { get; set; }
    public string? LastMachine { get; set; }
    public int SnapshotCount { get; set; }
    public long TotalBytes { get; set; }
}

public sealed class ScanCandidate
{
    public string Name { get; set; } = "";
    public long? SteamId { get; set; }
    public string Source { get; set; } = "";
    public int Files { get; set; }
    public long Bytes { get; set; }
    public DateTime? NewestUtc { get; set; }
    public string? InstallDir { get; set; }
    public bool Tracked { get; set; }
}

public sealed class SnapshotDto
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public string Machine { get; set; } = "";
    public string Reason { get; set; } = "";
    public int Items { get; set; }
    public long Bytes { get; set; }
}

/// <summary>
/// Operações sobre jogos usadas pelo agente e pela interface (sincronizar, fazer backup, restaurar, marcar…).
/// Garante que nunca há duas operações em simultâneo sobre o mesmo jogo e que nada mexe num jogo aberto.
/// </summary>
public sealed class GameService
{
    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly Func<ManifestDatabase?> _db;
    private readonly Func<ICloudStore?> _cloud;
    private readonly Func<string?> _cloudProblem;
    private readonly Func<IReadOnlyCollection<string>> _running;
    private readonly TimeSpan _remoteInterval;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _busy = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (SyncOutcome Outcome, DateTime AtUtc)> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<AgentEvent> _events = new();

    private LibraryScanResult? _lastScan;
    private List<RemoteGame> _remote = new();
    private DateTime _remoteAtUtc = DateTime.MinValue;
    private int _remoteRefreshing;

    public GameService(AppPaths paths, SettingsStore settings, Func<ManifestDatabase?> db, Func<ICloudStore?> cloud,
        Func<string?> cloudProblem, Func<IReadOnlyCollection<string>> running, TimeSpan? remoteRefreshInterval = null)
    {
        _remoteInterval = remoteRefreshInterval ?? TimeSpan.FromMinutes(2);
        _paths = paths;
        _settings = settings;
        _db = db;
        _cloud = cloud;
        _cloudProblem = cloudProblem;
        _running = running;
    }

    public ManifestDatabase? Database => _db();

    /// <summary>Estado do descarregamento do manifesto (atualizado pelo agente).</summary>
    public ManifestStatus ManifestState { get; } = new();

    /// <summary>Pede ao agente para voltar a tentar obter o manifesto.</summary>
    public Action? RefreshManifestRequested { get; set; }

    // ───────────── Atividade recente ─────────────

    public void AddEvent(AgentEvent e)
    {
        _events.Enqueue(e);
        while (_events.Count > 50) _events.TryDequeue(out _);
    }

    public IReadOnlyList<AgentEvent> RecentEvents() => _events.Reverse().Take(30).ToList();

    // ───────────── Sincronização ─────────────

    private SemaphoreSlim LockFor(string game) => _locks.GetOrAdd(game, _ => new SemaphoreSlim(1, 1));

    private bool IsRunning(string game) => _running().Contains(game, StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<SyncOutcome>> SyncAsync(IReadOnlyCollection<string> games, ConflictChoice choice,
        CancellationToken ct)
    {
        var cloud = _cloud() ?? throw new CloudException(_cloudProblem() ?? Loc.T("cloud.notconfigured"));
        var db = _db() ?? throw new CloudException(Loc.T("manifest.missing.cli"));

        var results = new List<SyncOutcome>();
        foreach (var name in games)
        {
            ct.ThrowIfCancellationRequested();

            var settings = _settings.Load();
            if (!settings.TrackedGames.TryGetValue(name, out var tracked) || !tracked.Enabled) continue;

            var game = db.FindByName(name);
            if (game is null) continue;

            if (IsRunning(name))
            {
                results.Add(new SyncOutcome(name, SyncAction.Failed, Loc.T("game.running.sync")));
                continue;
            }

            var gate = LockFor(name);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _busy[name] = Loc.T("busy.sync");
                var manager = new SaveManager(_paths, settings, Environment.MachineName);
                var sync = new CloudSyncService(cloud, manager, settings);
                var ctx = new ResolveContext { InstallDir = tracked.InstallDir, StoreRoot = tracked.StoreRoot };

                SyncOutcome outcome;
                try
                {
                    outcome = await sync.SyncGameAsync(game, ctx, tracked, choice, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is CloudException or HttpRequestException or IOException)
                {
                    outcome = new SyncOutcome(name, SyncAction.Failed, ex.Message);
                }

                if (settings.SyncBases.TryGetValue(name, out var state))
                    _settings.Update(s => s.SyncBases[name] = state);

                _last[name] = (outcome, DateTime.UtcNow);
                results.Add(outcome);
                _remoteAtUtc = DateTime.MinValue; // depois de sincronizar, a lista da cloud já pode estar desatualizada
            }
            finally
            {
                _busy.TryRemove(name, out _);
                gate.Release();
            }
        }
        return results;
    }

    // ───────────── Backup e restauro locais ─────────────

    public async Task<BackupResult> BackupNowAsync(string name, CancellationToken ct = default)
    {
        var (game, tracked, ctx, settings) = Resolve(name);
        if (IsRunning(name))
            return new BackupResult { Status = BackupStatus.Failed, Error = Loc.T("game.running.backup") };

        var gate = LockFor(name);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _busy[name] = Loc.T("busy.backup");
            var manager = new SaveManager(_paths, settings, Environment.MachineName);
            return await Task.Run(() => manager.Backup(game, ctx, tracked), ct).ConfigureAwait(false);
        }
        finally
        {
            _busy.TryRemove(name, out _);
            gate.Release();
        }
    }

    public async Task<RestoreResult> RestoreAsync(string name, string snapshotId, CancellationToken ct = default)
    {
        var (game, tracked, ctx, settings) = Resolve(name);
        if (IsRunning(name))
        {
            var refused = new RestoreResult { Aborted = true };
            refused.Warnings.Add(Loc.T("game.running.restore"));
            return refused;
        }

        var manager = new SaveManager(_paths, settings, Environment.MachineName);
        var snapshot = manager.Store.List(name).FirstOrDefault(s =>
            s.Metadata.SnapshotId.Equals(snapshotId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException(Loc.T("game.version.notfound"));

        var gate = LockFor(name);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _busy[name] = Loc.T("busy.restore");
            return await Task.Run(() => manager.Restore(game, snapshot, ctx, tracked), ct).ConfigureAwait(false);
        }
        finally
        {
            _busy.TryRemove(name, out _);
            gate.Release();
        }
    }

    public List<SnapshotDto> Snapshots(string name)
    {
        var settings = _settings.Load();
        var manager = new SaveManager(_paths, settings);
        return manager.Store.List(name).Select(s => new SnapshotDto
        {
            Id = s.Metadata.SnapshotId,
            CreatedUtc = s.Metadata.CreatedUtc,
            Machine = s.Metadata.MachineName,
            Reason = s.Metadata.Reason,
            Items = s.Metadata.Files.Count + s.Metadata.Registry.Count,
            Bytes = s.Metadata.TotalBytes,
        }).ToList();
    }

    private (ManifestGame Game, TrackedGame? Tracked, ResolveContext Ctx, UserSettings Settings) Resolve(string name)
    {
        var db = _db() ?? throw new InvalidOperationException(Loc.T("manifest.missing"));
        var game = db.FindByName(name) ?? throw new InvalidOperationException(Loc.T("game.unknown"));
        var settings = _settings.Load();
        settings.TrackedGames.TryGetValue(name, out var tracked);
        var ctx = new ResolveContext { InstallDir = tracked?.InstallDir, StoreRoot = tracked?.StoreRoot };
        return (game, tracked, ctx, settings);
    }

    // ───────────── Marcar / desmarcar ─────────────

    public void Track(string name, string? installDir, string? storeRoot, string? source = null)
    {
        var db = _db();
        var canonical = db?.FindByName(name)?.Name ?? throw new InvalidOperationException(Loc.T("game.unknown"));
        _settings.Update(s =>
        {
            s.TrackedGames.TryGetValue(canonical, out var old);
            s.TrackedGames[canonical] = new TrackedGame
            {
                Name = canonical,
                InstallDir = installDir ?? old?.InstallDir,
                StoreRoot = storeRoot ?? old?.StoreRoot,
                Source = source ?? old?.Source,
                Exclude = old?.Exclude ?? new List<string>(),
            };
        });
    }

    public void Untrack(string name) =>
        _settings.Update(s => { s.TrackedGames.Remove(name); });

    // ───────────── Análise do PC ─────────────

    public List<ScanCandidate> Scan(bool deep)
    {
        var db = _db() ?? throw new InvalidOperationException(Loc.T("manifest.missing"));
        var settings = _settings.Load();
        var result = new LibraryScanner(db, settings).Scan(deep);
        _lastScan = result;
        var candidates = Candidates(result, settings);
        RefreshTrackedSources(candidates);
        return candidates;
    }

    /// <summary>
    /// A plataforma dos jogos já marcados guarda-se quando são marcados; se entretanto a deteção melhorou
    /// (ex.: jogos da Epic que antes apareciam como "Registo"), corrige-se aqui.
    /// </summary>
    private void RefreshTrackedSources(IEnumerable<ScanCandidate> candidates)
    {
        var better = candidates
            .Where(c => c.Tracked && !string.IsNullOrEmpty(c.Source) && c.Source != "Saves")
            .ToDictionary(c => c.Name, c => c.Source, StringComparer.OrdinalIgnoreCase);
        if (better.Count == 0) return;

        _settings.Update(s =>
        {
            foreach (var (name, source) in better)
                if (s.TrackedGames.TryGetValue(name, out var t) && t.Source != source)
                    t.Source = source;
        });
    }

    private static List<ScanCandidate> Candidates(LibraryScanResult result, UserSettings settings) =>
        result.WithSaves.Select(g => new ScanCandidate
        {
            Name = g.Name,
            SteamId = g.Manifest.SteamId,
            Source = g.Installed?.Source ?? "Saves",
            Files = g.Saves.Files.Count + g.Saves.RegistryKeys.Count,
            Bytes = g.Saves.TotalBytes,
            NewestUtc = g.Saves.NewestWriteUtc,
            InstallDir = g.Installed?.InstallDir,
            Tracked = settings.TrackedGames.ContainsKey(g.Name),
        }).ToList();

    /// <summary>Marca um jogo que foi encontrado na última análise (guardando a pasta de instalação).</summary>
    public void TrackFromScan(string name)
    {
        var found = FindInScan(name);
        Track(name, found?.Installed?.InstallDir, found?.Installed?.StoreRoot, found is null ? null : found.Installed?.Source ?? "Saves");
    }

    private DetectedGame? FindInScan(string name)
    {
        var scan = _lastScan ?? EnsureScan();
        return scan.WithSaves.Concat(scan.WithoutSaves)
            .FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private LibraryScanResult EnsureScan()
    {
        var db = _db() ?? throw new InvalidOperationException(Loc.T("manifest.missing"));
        _lastScan = new LibraryScanner(db, _settings.Load()).Scan(deep: false);
        return _lastScan;
    }

    // ───────────── Jogos que existem na cloud ─────────────

    /// <summary>Atualiza (em segundo plano) a lista de jogos com backups de outras máquinas, no máximo de 2 em 2 minutos.</summary>
    public void RefreshRemoteIfStale()
    {
        if (DateTime.UtcNow - _remoteAtUtc < _remoteInterval) return;
        if (Interlocked.Exchange(ref _remoteRefreshing, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var cloud = _cloud();
                if (cloud is null) return;

                var manager = new SaveManager(_paths, _settings.Load());
                var sync = new CloudSyncService(cloud, manager, _settings.Load());
                _remote = await sync.DiscoverRemoteGamesAsync().ConfigureAwait(false);
                _remoteAtUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is CloudException or HttpRequestException or IOException or TaskCanceledException)
            {
                _remoteAtUtc = DateTime.UtcNow - TimeSpan.FromMinutes(1); // tenta de novo daqui a pouco
            }
            finally
            {
                Interlocked.Exchange(ref _remoteRefreshing, 0);
            }
        });
    }

    // ───────────── Cartões para a interface ─────────────

    public List<GameCard> BuildCards()
    {
        var settings = _settings.Load();
        var db = _db();
        var manager = new SaveManager(_paths, settings);
        var remote = _remote.ToDictionary(r => r.GameName, r => r, StringComparer.OrdinalIgnoreCase);
        var running = _running();

        var names = settings.TrackedGames.Keys
            .Concat(manager.Store.GamesWithBackups())
            .Concat(remote.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cards = new List<GameCard>();
        foreach (var name in names)
        {
            settings.TrackedGames.TryGetValue(name, out var tracked);
            var snaps = manager.Store.List(name).Where(s => s.Metadata.Reason != "pre-restore").ToList();
            var latest = snaps.FirstOrDefault()?.Metadata;
            remote.TryGetValue(name, out var cloudGame);

            var card = new GameCard
            {
                Name = name,
                SteamId = db?.FindByName(name)?.SteamId,
                Tracked = tracked is not null,
                Source = tracked?.Source,
                InstallDir = tracked?.InstallDir,
                Installed = tracked?.InstallDir is { } dir && Directory.Exists(dir),
                SnapshotCount = snaps.Count,
                LastBackupUtc = latest?.CreatedUtc ?? cloudGame?.Latest.CreatedUtc,
                LastMachine = latest?.MachineName ?? cloudGame?.Latest.MachineName,
                TotalBytes = latest?.TotalBytes ?? cloudGame?.Latest.TotalBytes ?? 0,
            };

            (card.State, card.StateText) = StateFor(name, tracked, settings, running, cloudGame is not null);
            cards.Add(card);
        }
        return cards;
    }

    private (string State, string Text) StateFor(string name, TrackedGame? tracked, UserSettings settings,
        IReadOnlyCollection<string> running, bool inCloud)
    {
        if (running.Contains(name, StringComparer.OrdinalIgnoreCase)) return ("running", Loc.T("state.running"));
        if (_busy.TryGetValue(name, out var busy)) return ("syncing", busy);

        if (_last.TryGetValue(name, out var last))
        {
            switch (last.Outcome.Action)
            {
                case SyncAction.Conflict: return ("conflict", Loc.T("state.conflict"));
                case SyncAction.Failed: return ("error", last.Outcome.Message);
                case SyncAction.PendingInstall: return ("pending", Loc.T("state.pending"));
            }
        }

        if (tracked is null) return inCloud ? ("cloud", Loc.T("state.cloud")) : ("untracked", Loc.T("state.untracked"));

        if (settings.SyncBases.TryGetValue(name, out var b))
            return ("synced", Loc.T("state.synced", Ago(b.SyncedUtc)));

        return ("new", Loc.T("state.new"));
    }

    public static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span < TimeSpan.FromMinutes(1)) return Loc.T("ago.now");
        if (span < TimeSpan.FromHours(1)) return Loc.T("ago.min", (int)span.TotalMinutes);
        if (span < TimeSpan.FromDays(1)) return Loc.T("ago.hour", (int)span.TotalHours);
        return Loc.T("ago.day", (int)span.TotalDays);
    }
}
