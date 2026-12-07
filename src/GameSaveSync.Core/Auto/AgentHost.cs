using System.Text.Json;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;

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
        AutoSyncOptions? options = null, IProcessMonitor? monitor = null, HttpClient? http = null)
    {
        Directory.CreateDirectory(paths.DataDir);

        FileStream instanceLock;
        try
        {
            // Aberto em exclusivo enquanto o agente viver: é assim que sabemos que só há um.
            instanceLock = new FileStream(LockPath(paths), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            log.Write("INFO", "Já existe um agente a correr.");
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
                return await RunCoreAsync(paths, log, cts.Token, options, monitor, http).ConfigureAwait(false);
            }
            finally
            {
                cts.Cancel();
                await stopWatcher.ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> RunCoreAsync(AppPaths paths, IAgentLog log, CancellationToken ct,
        AutoSyncOptions? options, IProcessMonitor? monitor, HttpClient? http)
    {
        var settingsStore = new SettingsStore(paths);
        var ownHttp = http is null;
        http ??= new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GameSaveSync-Agent/0.3");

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

        try
        {
            // Espera até haver ID da aplicação e sessão iniciada (o utilizador pode configurar com o agente já a correr).
            OneDriveStore? store = null;
            while (store is null && !ct.IsCancellationRequested)
            {
                var settings = settingsStore.Load();
                if (string.IsNullOrWhiteSpace(settings.CloudClientId))
                    Waiting("Falta o ID da aplicação Microsoft (gss config cloud-client-id).");
                else
                {
                    var auth = new MicrosoftAuth(http, settings.CloudClientId!);
                    var session = new OneDriveSession(auth, TokenStore.ForDataDir(paths.DataDir));
                    if (session.IsLoggedIn) store = new OneDriveStore(http, session);
                    else Waiting("Sem sessão iniciada (gss cloud login).");
                }

                if (store is null) await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }

            if (store is null) return 0;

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

            async Task<IReadOnlyList<SyncOutcome>> Runner(IReadOnlyCollection<string> games, CancellationToken token)
            {
                var manifest = LoadDb();
                if (manifest is null)
                    throw new CloudException("Ainda não há manifesto de jogos (corre: gss manifest update).");

                var results = new List<SyncOutcome>();
                foreach (var name in games)
                {
                    token.ThrowIfCancellationRequested();

                    // Configuração sempre fresca: o utilizador pode ter marcado/desmarcado jogos entretanto.
                    var settings = settingsStore.Load();
                    if (!settings.TrackedGames.TryGetValue(name, out var tracked) || !tracked.Enabled) continue;

                    var game = manifest.FindByName(name);
                    if (game is null) continue;

                    var manager = new SaveManager(paths, settings, Environment.MachineName);
                    var sync = new CloudSyncService(store, manager, settings);
                    var ctx = new ResolveContext { InstallDir = tracked.InstallDir, StoreRoot = tracked.StoreRoot };

                    var outcome = await sync.SyncGameAsync(game, ctx, tracked, ConflictChoice.Ask, token).ConfigureAwait(false);
                    results.Add(outcome);

                    // Grava só o estado deste jogo, sem pisar o que a CLI tenha alterado entretanto.
                    if (settings.SyncBases.TryGetValue(name, out var state))
                        settingsStore.Update(s => s.SyncBases[name] = state);
                }
                return results;
            }

            AutoSyncEngine? engine = null;
            engine = new AutoSyncEngine(
                () => settingsStore.Load().TrackedGames.Values.ToList(),
                monitor ?? new SystemProcessMonitor(),
                Runner,
                e => OnEvent(e),
                options);

            log.Write("INFO", $"Agente iniciado (PID {Environment.ProcessId}).");
            SaveStatus();
            await engine.RunAsync(ct).ConfigureAwait(false);

            void OnEvent(AgentEvent e)
            {
                var level = e.Kind switch
                {
                    AgentEventKind.Warning => "AVISO",
                    AgentEventKind.Error => "ERRO",
                    _ => "INFO",
                };
                log.Write(level, e.Game is null ? e.Message : $"{e.Game}: {e.Message}");

                if (e.Game is not null && e.Kind != AgentEventKind.Started)
                {
                    status.Games[e.Game] = new GameStatus { State = e.Kind.ToString(), Message = e.Message, AtUtc = e.AtUtc };
                    if (e.Kind is AgentEventKind.SyncResult) status.LastSyncActivityUtc = e.AtUtc;
                }
                if (e.Kind == AgentEventKind.Warning) status.LastWarning = e.Message;

                status.RunningGames = engine?.RunningGames.ToList() ?? new List<string>();
                SaveStatus();
            }

            return 0;

            void Waiting(string why)
            {
                status.LastWarning = why;
                SaveStatus();
                log.Write("AVISO", why + " A aguardar…");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        finally
        {
            status.RunningGames.Clear();
            status.Pid = 0;
            SaveStatus();
            log.Write("INFO", "Agente parado.");
            if (ownHttp) http.Dispose();
        }
    }
}
