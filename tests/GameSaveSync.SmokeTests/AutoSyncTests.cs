using System.Collections.Concurrent;
using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;

namespace GameSaveSync.SmokeTests;

internal static class AutoSyncTests
{
    private sealed class FakeMonitor : IProcessMonitor
    {
        public volatile IReadOnlyList<RunningProcess> Procs = Array.Empty<RunningProcess>();
        public IReadOnlyList<RunningProcess> Snapshot() => Procs;
    }

    private sealed class Harness : IAsyncDisposable
    {
        public FakeMonitor Monitor { get; } = new();
        public ConcurrentQueue<string[]> Calls { get; } = new();
        public ConcurrentQueue<AgentEvent> Events { get; } = new();
        public CancellationTokenSource Cts { get; } = new();
        public Task Run { get; }
        public int Invocations;
        public Func<int, Exception?> FailOnInvocation { get; set; } = _ => null;
        public TimeSpan ClockOffset;

        public Harness(IReadOnlyList<TrackedGame> tracked, TimeSpan idle, TimeSpan settle)
        {
            var options = new AutoSyncOptions
            {
                PollInterval = TimeSpan.FromMilliseconds(10),
                IdleSyncInterval = idle,
                ExitSettleDelay = settle,
                StartupDelay = TimeSpan.Zero,
                RetryBaseDelay = TimeSpan.FromMilliseconds(40),
                RetryMaxDelay = TimeSpan.FromMilliseconds(200),
                Clock = () => DateTime.UtcNow + ClockOffset,
            };

            SyncRunner runner = (games, ct) =>
            {
                var n = Interlocked.Increment(ref Invocations);
                Calls.Enqueue(games.OrderBy(g => g).ToArray());
                var failure = FailOnInvocation(n);
                if (failure is not null) throw failure;
                return Task.FromResult<IReadOnlyList<SyncOutcome>>(
                    games.Select(g => new SyncOutcome(g, SyncAction.InSync, "")).ToList());
            };

            var engine = new AutoSyncEngine(() => tracked, Monitor, runner, e => Events.Enqueue(e), options);
            Run = Task.Run(() => engine.RunAsync(Cts.Token));
        }

        public bool AnyCall(Func<string[], bool> predicate) => Calls.Any(predicate);

        public async ValueTask DisposeAsync()
        {
            Cts.Cancel();
            try { await Run; } catch (OperationCanceledException) { }
            Cts.Dispose();
        }
    }

    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(15);
        }
        return condition();
    }

    public static async Task RunAsync(CheckFn check, string root)
    {
        root = Path.Combine(root, "auto");
        var dirA = Path.Combine(root, "games", "A");
        var dirB = Path.Combine(root, "games", "B");
        var exeA = new RunningProcess(100, Path.Combine(dirA, "game.exe"));
        var tracked = new List<TrackedGame>
        {
            new() { Name = "A", InstallDir = dirA },
            new() { Name = "B", InstallDir = dirB },
        };

        // ───────────── Deteção de jogos a correr ─────────────
        Console.WriteLine("Deteção de jogos abertos");
        var procs = new List<RunningProcess>
        {
            exeA,
            new(101, Path.Combine(root, "games", "A2", "other.exe")), // pasta com prefixo parecido
            new(102, Path.Combine(root, "windows", "explorer.exe")),
        };
        var running = GameRunDetector.RunningGames(tracked, procs);
        check("processo dentro da pasta do jogo conta", running.Contains("A"));
        check("pasta com nome parecido (A2) não confunde com A", running.Count == 1 && !running.Contains("B"));

        var rootGame = new TrackedGame { Name = "Raiz", InstallDir = Path.GetPathRoot(root)! };
        check("pasta de instalação igual à raiz do disco é ignorada",
            GameRunDetector.RunningGames(new[] { rootGame }, procs).Count == 0);
        check("jogo sem pasta conhecida não é detetável",
            GameRunDetector.RunningGames(new[] { new TrackedGame { Name = "X" } }, procs).Count == 0);

        // O monitor real tem de conseguir ver pelo menos este próprio processo (valida a chamada nativa no Windows).
        var self = new SystemProcessMonitor().Snapshot().FirstOrDefault(p => p.Pid == Environment.ProcessId);
        check("monitor real vê o próprio processo e o seu executável", self is not null && File.Exists(self.ExePath),
            self?.ExePath ?? "não encontrado");

        // ───────────── Motor ─────────────
        Console.WriteLine("Sincronização automática");

        await using (var h = new Harness(tracked, idle: TimeSpan.FromMilliseconds(250), settle: TimeSpan.FromMilliseconds(60)))
        {
            check("ao arrancar sincroniza todos os jogos",
                await WaitUntil(() => h.AnyCall(c => c.SequenceEqual(new[] { "A", "B" }))));

            h.Monitor.Procs = new[] { exeA };
            check("deteta que o jogo abriu",
                await WaitUntil(() => h.Events.Any(e => e.Kind == AgentEventKind.GameStarted && e.Game == "A")));

            h.Calls.Clear();
            await Task.Delay(700); // vários ciclos gerais
            check("jogo aberto: nunca é sincronizado", !h.AnyCall(c => c.Contains("A")));
            check("os outros jogos continuam a sincronizar", h.AnyCall(c => c.Contains("B")));

            h.Monitor.Procs = Array.Empty<RunningProcess>();
            check("deteta que o jogo fechou",
                await WaitUntil(() => h.Events.Any(e => e.Kind == AgentEventKind.GameExited && e.Game == "A")));
            check("depois de fechar envia só esse jogo",
                await WaitUntil(() => h.AnyCall(c => c.SequenceEqual(new[] { "A" }))));
        }

        await using (var h = new Harness(tracked, idle: TimeSpan.FromSeconds(30), settle: TimeSpan.FromMilliseconds(250)))
        {
            await WaitUntil(() => h.Invocations >= 1);
            h.Monitor.Procs = new[] { exeA };
            await WaitUntil(() => h.Events.Any(e => e.Kind == AgentEventKind.GameStarted));
            h.Calls.Clear();

            h.Monitor.Procs = Array.Empty<RunningProcess>();
            await Task.Delay(60);
            h.Monitor.Procs = new[] { exeA }; // reabre antes do tempo de espera acabar
            await Task.Delay(500);
            check("se o jogo reabre durante a espera, não sincroniza a meio", !h.AnyCall(c => c.Contains("A")));
        }

        await using (var h = new Harness(tracked, idle: TimeSpan.FromSeconds(30), settle: TimeSpan.FromMilliseconds(60)))
        {
            h.FailOnInvocation = n => n switch
            {
                1 => new CloudException("sem rede"),
                2 => new HttpRequestException("DNS"),
                3 => new InvalidOperationException("erro inesperado"),
                _ => null,
            };
            check("falhas seguidas são repetidas com pausas, sem matar o agente",
                await WaitUntil(() => h.Invocations >= 4, 3000));
            check("depois de ter sucesso volta ao ritmo normal", await WaitUntil(() => h.Events.Count(e => e.Kind == AgentEventKind.Warning) >= 3));
            var after = h.Invocations;
            await Task.Delay(400);
            check("sem mais tentativas desnecessárias (intervalo geral é longo)", h.Invocations == after);
        }

        await using (var h = new Harness(tracked, idle: TimeSpan.FromSeconds(30), settle: TimeSpan.FromMilliseconds(60)))
        {
            await WaitUntil(() => h.Invocations >= 1);
            await Task.Delay(100);
            var before = h.Invocations;
            h.ClockOffset = TimeSpan.FromHours(1); // simula suspensão do PC
            check("ao acordar de suspensão sincroniza logo", await WaitUntil(() => h.Invocations > before));
        }

        var stopHarness = new Harness(tracked, idle: TimeSpan.FromMilliseconds(250), settle: TimeSpan.FromMilliseconds(60));
        await WaitUntil(() => stopHarness.Invocations >= 1);
        stopHarness.Cts.Cancel();
        var finished = await Task.WhenAny(stopHarness.Run, Task.Delay(1000)) == stopHarness.Run;
        check("paragem pedida termina o motor rapidamente", finished);
        check("emite evento de paragem", stopHarness.Events.Any(e => e.Kind == AgentEventKind.Stopped));

        // ───────────── Agente: instância única e paragem ─────────────
        Console.WriteLine("Agente em segundo plano");
        var paths = new AppPaths(Path.Combine(root, "agentdata"));
        Directory.CreateDirectory(paths.DataDir);
        var log = new ConcurrentQueue<string>();
        var memLog = new MemoryLog(log);

        check("sem agente a correr", !AgentHost.IsRunning(paths));
        var agent1 = Task.Run(() => AgentHost.RunAsync(paths, memLog, CancellationToken.None,
            hostOptions: new AgentHostOptions { UiPort = 0, AutoManifest = false }));
        check("agente arranca e fica registado como a correr", await WaitUntil(() => AgentHost.IsRunning(paths)));
        var second = await AgentHost.RunAsync(paths, memLog, CancellationToken.None,
            hostOptions: new AgentHostOptions { UiPort = 0, AutoManifest = false });
        check("segundo agente recusa-se a arrancar (código 3)", second == 3);
        check("sem configuração: fica à espera e explica porquê",
            await WaitUntil(() => AgentStatus.TryLoad(paths)?.LastWarning?.Contains("ID da aplica") == true));

        AgentHost.RequestStop(paths);
        var stopped = await Task.WhenAny(agent1, Task.Delay(5000)) == agent1;
        check("'agent stop' faz o agente terminar", stopped && agent1.Result == 0);
        check("depois de parar já não conta como a correr", await WaitUntil(() => !AgentHost.IsRunning(paths)));

        // ───────────── Configuração partilhada e atalho de assinatura ─────────────
        Console.WriteLine("Configuração e assinatura de ficheiros");
        var store = new SettingsStore(new AppPaths(Path.Combine(root, "settingsdata")));
        var s0 = store.Load();
        s0.TrackedGames["G"] = new TrackedGame { Name = "G" };
        store.Save(s0);
        store.Update(s => s.SyncBases["G"] = new SyncBase { SnapshotId = "x", ContentHash = "h" });
        var s1 = store.Load();
        check("Update acrescenta sem apagar o que já lá estava", s1.TrackedGames.ContainsKey("G") && s1.SyncBases.ContainsKey("G"));
        check("MachineId é gerado e fica estável", s1.MachineId.Length > 0);

        var cloud = new FakeCloudStore();
        var m = CloudTests.NewMachine(Path.Combine(root, "sig"), "SIG", cloud);
        var game = new ManifestGame
        {
            Name = "Sig Game",
            Files = { new ManifestFileRule { Path = "<winDocuments>/Cloud/saves", Save = true } },
        };
        var trackedSig = new TrackedGame { Name = game.Name };
        var fixedTime = new DateTime(2026, 5, 1, 10, 0, 0, DateTimeKind.Utc);

        m.WriteSave("AAAA", 0);
        File.SetLastWriteTimeUtc(m.SaveFile, fixedTime);
        var r1 = await m.Sync.SyncGameAsync(game, m.Ctx, trackedSig);
        var r2 = await m.Sync.SyncGameAsync(game, m.Ctx, trackedSig);
        check("primeira sincronização envia, segunda já está igual", r1.Action == SyncAction.Uploaded && r2.Action == SyncAction.InSync);
        check("fica guardada a assinatura dos ficheiros", m.Settings.SyncBases[game.Name].LocalSignature is { Length: > 0 });

        File.WriteAllText(m.SaveFile, "BBBB"); // mesmo tamanho
        File.SetLastWriteTimeUtc(m.SaveFile, fixedTime); // mesma data
        var r3 = await m.Sync.SyncGameAsync(game, m.Ctx, trackedSig);
        check("ficheiros com nome, tamanho e data iguais não são lidos de novo (atalho)", r3.Action == SyncAction.InSync);

        File.SetLastWriteTimeUtc(m.SaveFile, fixedTime.AddMinutes(5));
        var r4 = await m.Sync.SyncGameAsync(game, m.Ctx, trackedSig);
        check("com a data alterada, a mudança é detetada e enviada", r4.Action == SyncAction.Uploaded, r4.Action + " " + r4.Message);
    }

    private sealed class MemoryLog : IAgentLog
    {
        private readonly ConcurrentQueue<string> _lines;
        public MemoryLog(ConcurrentQueue<string> lines) => _lines = lines;
        public void Write(string level, string message) => _lines.Enqueue($"{level} {message}");
    }
}
