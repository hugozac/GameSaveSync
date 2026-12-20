using System.Text.Json;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Ui;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Auto;

public interface IAgentLog
{
    void Write(string level, string message);
}

/// <summary>Registo em ficheiro com rotação simples (1 MB, guarda a cópia anterior).</summary>
public sealed class FileAgentLog : IAgentLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly string _path;
    private readonly object _gate = new();

    public FileAgentLog(string path) => _path = path;

    public void Write(string level, string message)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                if (File.Exists(_path) && new FileInfo(_path).Length > MaxBytes)
                    File.Move(_path, _path + ".1", overwrite: true);

                File.AppendAllText(_path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level,-5} {message}{Environment.NewLine}");
            }
            catch (IOException) { /* o registo nunca pode deitar o agente abaixo */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}

public sealed class GameStatus
{
    public string State { get; set; } = "";
    public string Message { get; set; } = "";
    public DateTime AtUtc { get; set; }
}

/// <summary>Estado do agente, gravado em disco para o comando "gss agent status" (e para a futura interface).</summary>
public sealed class AgentStatus
{
    public int Pid { get; set; }
    public string Machine { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public DateTime? LastSyncActivityUtc { get; set; }
    /// <summary>Endereço da interface (ex.: http://localhost:47625/), quando o servidor local está ativo.</summary>
    public string? UiUrl { get; set; }
    public string? LastWarning { get; set; }
    public List<string> RunningGames { get; set; } = new();
    public Dictionary<string, GameStatus> Games { get; set; } = new();

    public static string PathFor(AppPaths paths) => Path.Combine(paths.DataDir, "agent-status.json");

    public static AgentStatus? TryLoad(AppPaths paths)
    {
        try
        {
            var file = PathFor(paths);
            return File.Exists(file) ? JsonSerializer.Deserialize<AgentStatus>(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException) { return null; }
    }
}

/// <summary>
/// O agente em segundo plano: liga o motor de sincronização automática ao OneDrive e às definições do utilizador.
/// Usado tanto por "gss watch" (consola) como pelo gss-agent.exe (sem janela, arranca com o Windows).
/// </summary>
public sealed class AgentHostOptions
{
    /// <summary>Porta da interface: 0 = qualquer livre; negativo = sem interface.</summary>
    public int UiPort { get; init; } = UiServer.DefaultPort;
    /// <summary>Mostra o ícone na bandeja do Windows (com menu e notificações).</summary>
    public bool ShowTray { get; init; }
    /// <summary>Descarrega e mantém em dia a base de dados de jogos (desligar só em testes).</summary>
    public bool AutoManifest { get; init; } = true;
}

public static class AgentHost
{
    public static string LockPath(AppPaths paths) => Path.Combine(paths.DataDir, "agent.lock");
    public static string StopPath(AppPaths paths) => Path.Combine(paths.DataDir, "agent.stop");

    /// <summary>Há um agente a correr? (o ficheiro de bloqueio está aberto em exclusivo por ele)</summary>
    public static bool IsRunning(AppPaths paths)
    {
        try
        {
            Directory.CreateDirectory(paths.DataDir);
            using var fs = new FileStream(LockPath(paths), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
    }

    /// <summary>Pede a paragem do agente (ele verifica este ficheiro a cada segundo).</summary>
    public static void RequestStop(AppPaths paths)
    {
        Directory.CreateDirectory(paths.DataDir);
        File.WriteAllText(StopPath(paths), DateTime.UtcNow.ToString("O"));
    }

    /// <returns>0 = parou normalmente; 3 = já havia um agente a correr.</returns>
    public static async Task<int> RunAsync(AppPaths paths, IAgentLog log, CancellationToken externalCt,
        AutoSyncOptions? options = null, IProcessMonitor? monitor = null, HttpClient? http = null,
        AgentHostOptions? hostOptions = null)
    {
        Directory.CreateDirectory(paths.DataDir);
        Loc.Apply(new SettingsStore(paths).Load().Language);

        FileStream instanceLock;
        try
        {
            // Aberto em exclusivo enquanto o agente viver: é assim que sabemos que só há um.
            instanceLock = new FileStream(LockPath(paths), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            log.Write("INFO", Loc.T("agent.already"));
            return 3;
        }

        using (instanceLock)
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt))
        {
            try { File.Delete(StopPath(paths)); } catch (IOException) { } // pedido antigo

            var stopWatcher = Task.Run(async () =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        if (File.Exists(StopPath(paths)))
                        {
                            try { File.Delete(StopPath(paths)); } catch (IOException) { }
                            cts.Cancel();
                            return;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(1), cts.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { }
            });

            try
            {
                return await RunCoreAsync(paths, log, cts.Token, options, monitor, http, hostOptions ?? new AgentHostOptions()).ConfigureAwait(false);
            }
            finally
            {
                cts.Cancel();
                await stopWatcher.ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> RunCoreAsync(AppPaths paths, IAgentLog log, CancellationToken ct,
        AutoSyncOptions? options, IProcessMonitor? monitor, HttpClient? http, AgentHostOptions hostOptions)
    {
        var settingsStore = new SettingsStore(paths);
        var ownHttp = http is null;
        http ??= new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GameSaveSync-Agent/0.4");

        var status = new AgentStatus
        {
            Pid = Environment.ProcessId,
            Machine = Environment.MachineName,
            StartedUtc = DateTime.UtcNow,
        };

        void SaveStatus()
        {
            status.UpdatedUtc = DateTime.UtcNow;
            try
            {
                var file = AgentStatus.PathFor(paths);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var tmp = file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, file, overwrite: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        UiServer? ui = null;
        ITrayIcon? tray = null;
        var notifiedConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var cloud = new CloudAccess(paths, settingsStore, http);

            ManifestDatabase? db = null;
            DateTime dbStamp = default;
            ManifestDatabase? LoadDb()
            {
                var stamp = File.Exists(paths.ManifestCacheFile) ? File.GetLastWriteTimeUtc(paths.ManifestCacheFile) : default;
                if (db is null || stamp != dbStamp)
                {
                    db = ManifestDatabase.TryLoad(paths);
                    dbStamp = stamp;
                }
                return db;
            }

            AutoSyncEngine? engine = null;
            var games = new GameService(paths, settingsStore, LoadDb, () => cloud.Store, () => cloud.Problem,
                () => engine?.RunningGames ?? Array.Empty<string>());
            // A base de dados de jogos descarrega-se sozinha (uma máquina nova só precisa do gss-agent.exe).
            ManifestKeeper? keeper = null;
            if (hostOptions.AutoManifest)
            {
                keeper = new ManifestKeeper(paths, http, games.ManifestState, log);
                games.RefreshManifestRequested = keeper.RefreshNow;
                _ = Task.Run(() => keeper.RunAsync(ct), ct);
            }
            else
            {
                games.ManifestState.State = File.Exists(paths.ManifestCacheFile) ? "ok" : "idle";
            }

            var art = new ArtService(Path.Combine(paths.DataDir, "art"), http, () => settingsStore.Load().SteamGridDbApiKey);

            void OnEvent(AgentEvent e)
            {
                var level = e.Kind switch
                {
                    AgentEventKind.Warning => "AVISO",
                    AgentEventKind.Error => "ERRO",
                    _ => "INFO",
                };
                log.Write(level, e.Game is null ? e.Message : $"{e.Game}: {e.Message}");
                games.AddEvent(e);
                NotifyUser(e);

                if (e.Game is not null && e.Kind != AgentEventKind.Started)
                {
                    status.Games[e.Game] = new GameStatus { State = e.Kind.ToString(), Message = e.Message, AtUtc = e.AtUtc };
                    if (e.Kind is AgentEventKind.SyncResult) status.LastSyncActivityUtc = e.AtUtc;
                }
                if (e.Kind == AgentEventKind.Warning) status.LastWarning = e.Message;

                status.RunningGames = engine?.RunningGames.ToList() ?? new List<string>();
                SaveStatus();
            }

            void NotifyUser(AgentEvent e)
            {
                if (e.Game is null || tray is null) return;

                if (e.Kind == AgentEventKind.Warning && e.Message.StartsWith("[Conflict]", StringComparison.Ordinal))
                {
                    // O motor repete este aviso a cada ronda: só avisamos uma vez por conflito.
                    if (notifiedConflicts.Add(e.Game))
                        tray.Notify(Loc.T("notify.conflict.title"), Loc.T("notify.conflict.text", e.Game), warning: true);
                }
                else if (e.Kind == AgentEventKind.SyncResult)
                {
                    notifiedConflicts.Remove(e.Game);
                    if (e.Message.StartsWith("[Restored]", StringComparison.Ordinal))
                        tray.Notify(Loc.T("notify.restored.title"), Loc.T("notify.restored.text", e.Game));
                }
            }

            engine = new AutoSyncEngine(
                () => settingsStore.Load().TrackedGames.Values.ToList(),
                monitor ?? new SystemProcessMonitor(),
                (names, token) => games.SyncAsync(names, ConflictChoice.Ask, token),
                OnEvent,
                options);

            if (hostOptions.UiPort >= 0)
            {
                ui = UiServer.TryStart(hostOptions.UiPort, games, cloud, art, settingsStore, paths, engine.RequestSync);
                status.UiUrl = ui?.Url;
                log.Write(ui is null ? "AVISO" : "INFO",
                    ui is null ? Loc.T("agent.ui.failed") : Loc.T("agent.ui.at", ui.Url));
            }

            if (hostOptions.ShowTray)
            {
                tray = Tray.TryStart(
                    onOpen: () =>
                    {
                        var url = ui?.Url ?? AgentStatus.TryLoad(paths)?.UiUrl;
                        if (url is not null) UiLauncher.OpenAppWindow(url);
                    },
                    onSyncNow: () => engine?.RequestSync(),
                    onQuit: () => RequestStop(paths),
                    labels: () => (Loc.T("tray.open"), Loc.T("tray.sync"), Loc.T("tray.quit")),
                    log: m => log.Write("AVISO", m));
                if (tray is not null) log.Write("INFO", Loc.T("tray.active"));
            }

            // Se a cloud ainda não está pronta, isso aparece no estado e na interface; o utilizador pode resolver
            // pela interface sem reiniciar o agente.
            if (cloud.Problem is { } problem)
            {
                status.LastWarning = problem;
                log.Write("AVISO", problem);
            }

            log.Write("INFO", Loc.T("agent.started", Environment.ProcessId));
            SaveStatus();
            await engine.RunAsync(ct).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            tray?.Dispose();
            ui?.Dispose();
            status.RunningGames.Clear();
            status.Pid = 0;
            status.UiUrl = null;
            SaveStatus();
            log.Write("INFO", Loc.T("agent.stopped"));
            if (ownHttp) http.Dispose();
        }
    }
}
