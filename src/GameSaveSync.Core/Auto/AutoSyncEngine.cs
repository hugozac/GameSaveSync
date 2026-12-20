using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Auto;

public enum AgentEventKind { Started, Stopped, GameStarted, GameExited, SyncResult, Info, Warning, Error }

public sealed record AgentEvent(AgentEventKind Kind, string? Game, string Message, DateTime AtUtc);

/// <summary>Sincroniza os jogos indicados e devolve o resultado de cada um.</summary>
public delegate Task<IReadOnlyList<SyncOutcome>> SyncRunner(IReadOnlyCollection<string> games, CancellationToken ct);

public sealed class AutoSyncOptions
{
    /// <summary>De quanto em quanto tempo se verifica que jogos estão abertos.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(3);
    /// <summary>Intervalo entre sincronizações gerais (jogos que não estão a correr).</summary>
    public TimeSpan IdleSyncInterval { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Tempo de espera depois de um jogo fechar (para acabar de gravar) antes de enviar os saves.</summary>
    public TimeSpan ExitSettleDelay { get; init; } = TimeSpan.FromSeconds(8);
    /// <summary>Atraso antes da primeira sincronização (dá tempo à rede de arrancar no início de sessão).</summary>
    public TimeSpan StartupDelay { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Espera inicial após uma falha; duplica a cada falha seguida até ao máximo.</summary>
    public TimeSpan RetryBaseDelay { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan RetryMaxDelay { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Um salto no relógio maior que isto (PC suspenso, Ally retomada) provoca uma sincronização imediata.</summary>
    public TimeSpan ResumeGap { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Fonte de tempo (substituível em testes).</summary>
    public Func<DateTime> Clock { get; init; } = () => DateTime.UtcNow;
}

/// <summary>
/// Motor da sincronização automática. Regras:
///  • nunca sincroniza (nem restaura) um jogo enquanto ele está aberto;
///  • quando um jogo fecha, espera uns segundos e envia os saves novos;
///  • de tempos a tempos (e ao arrancar, e ao acordar o PC) sincroniza tudo o que não está aberto,
///    para os saves da outra máquina já cá estarem antes de abrires o jogo;
///  • se a rede falhar, tenta de novo com pausas cada vez maiores.
/// </summary>
public sealed class AutoSyncEngine
{
    private readonly Func<IReadOnlyList<TrackedGame>> _getTracked;
    private readonly IProcessMonitor _monitor;
    private readonly SyncRunner _runner;
    private readonly Action<AgentEvent> _emit;
    private readonly AutoSyncOptions _options;

    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _pendingExit = new(StringComparer.OrdinalIgnoreCase);
    private int _failures;
    private volatile bool _syncRequested;
    private volatile IReadOnlyCollection<string> _runningSnapshot = Array.Empty<string>();

    public AutoSyncEngine(Func<IReadOnlyList<TrackedGame>> getTracked, IProcessMonitor monitor, SyncRunner runner,
        Action<AgentEvent> emit, AutoSyncOptions? options = null)
    {
        _getTracked = getTracked;
        _monitor = monitor;
        _runner = runner;
        _emit = emit;
        _options = options ?? new AutoSyncOptions();
    }

    /// <summary>Jogos abertos neste momento (cópia segura para ser lida por outras threads).</summary>
    public IReadOnlyCollection<string> RunningGames => _runningSnapshot;

    /// <summary>Pede uma sincronização geral logo que possível (ex.: depois de iniciar sessão ou a pedido do utilizador).</summary>
    public void RequestSync() => _syncRequested = true;

    public async Task RunAsync(CancellationToken ct)
    {
        var now = _options.Clock();
        var nextIdleSync = now + _options.StartupDelay;
        var lastTick = now;

        Emit(AgentEventKind.Started, null, Loc.T("engine.started"));

        try
        {
            while (!ct.IsCancellationRequested)
            {
                now = _options.Clock();
                var tracked = SafeGetTracked();

                // 1. Que jogos estão abertos?
                var runningNow = GameRunDetector.RunningGames(tracked.Where(t => t.Enabled), SafeSnapshot());

                foreach (var game in runningNow.Where(g => !_running.Contains(g)).ToList())
                {
                    _pendingExit.Remove(game); // voltou a abrir antes de acabarmos de esperar
                    Emit(AgentEventKind.GameStarted, game, Loc.T("engine.gamestarted", game));
                }

                foreach (var game in _running.Where(g => !runningNow.Contains(g)).ToList())
                {
                    _pendingExit[game] = now + _options.ExitSettleDelay;
                    Emit(AgentEventKind.GameExited, game, Loc.T("engine.gameexited", game));
                }

                _running.Clear();
                foreach (var g in runningNow) _running.Add(g);
                _runningSnapshot = _running.ToArray();

                // 2. Jogos que fecharam há tempo suficiente.
                var due = _pendingExit.Where(kv => kv.Value <= now && !_running.Contains(kv.Key))
                                      .Select(kv => kv.Key).ToList();
                if (due.Count > 0)
                {
                    foreach (var g in due) _pendingExit.Remove(g);
                    await RunSyncAsync(due, ct).ConfigureAwait(false);
                }

                // 3. O relógio saltou (suspensão/hibernação): vale a pena sincronizar já.
                if (now - lastTick > _options.ResumeGap)
                {
                    Emit(AgentEventKind.Info, null, Loc.T("engine.resumed"));
                    nextIdleSync = now;
                }

                if (_syncRequested)
                {
                    _syncRequested = false;
                    nextIdleSync = now;
                }

                // 4. Sincronização geral.
                if (now >= nextIdleSync)
                {
                    var names = tracked.Where(t => t.Enabled && !_running.Contains(t.Name) && !_pendingExit.ContainsKey(t.Name))
                                       .Select(t => t.Name).ToList();
                    var ok = await RunSyncAsync(names, ct).ConfigureAwait(false);

                    _failures = ok ? 0 : _failures + 1;
                    nextIdleSync = _options.Clock() + (ok ? _options.IdleSyncInterval : Backoff());
                }

                lastTick = _options.Clock();
                await Task.Delay(_options.PollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Paragem pedida: normal.
        }

        Emit(AgentEventKind.Stopped, null, Loc.T("engine.stopped"));
    }

    private TimeSpan Backoff()
    {
        var factor = Math.Pow(2, Math.Min(_failures - 1, 10));
        var delay = TimeSpan.FromTicks((long)(_options.RetryBaseDelay.Ticks * factor));
        return delay > _options.RetryMaxDelay ? _options.RetryMaxDelay : delay;
    }

    /// <returns>Falso se algo falhou (rede, sessão expirada…), para o motor tentar de novo mais cedo.</returns>
    private async Task<bool> RunSyncAsync(IReadOnlyCollection<string> games, CancellationToken ct)
    {
        if (games.Count == 0) return true;

        try
        {
            var outcomes = await _runner(games, ct).ConfigureAwait(false);

            foreach (var o in outcomes)
            {
                // "Já está igual" é o caso normal e acontece a cada ronda: não vale a pena encher o registo.
                if (o.Action is SyncAction.InSync or SyncAction.NothingToSync) continue;

                var kind = o.Action is SyncAction.Failed or SyncAction.Conflict or SyncAction.PendingInstall
                    ? AgentEventKind.Warning
                    : AgentEventKind.SyncResult;
                Emit(kind, o.Game, $"[{o.Action}] {o.Message}");
            }

            return outcomes.All(o => o.Action != SyncAction.Failed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Emit(AgentEventKind.Warning, null,
                Loc.T("engine.failed", ex.Message));
            return false;
        }
    }

    private IReadOnlyList<TrackedGame> SafeGetTracked()
    {
        try { return _getTracked(); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            return Array.Empty<TrackedGame>();
        }
    }

    private IReadOnlyList<RunningProcess> SafeSnapshot()
    {
        try { return _monitor.Snapshot(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return Array.Empty<RunningProcess>();
        }
    }

    private void Emit(AgentEventKind kind, string? game, string message) =>
        _emit(new AgentEvent(kind, game, message, DateTime.UtcNow));
}
