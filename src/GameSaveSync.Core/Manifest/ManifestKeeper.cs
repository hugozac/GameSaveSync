using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Manifest;

/// <summary>Estado da base de dados de jogos (para a interface mostrar «a descarregar…» ou o erro).</summary>
public sealed class ManifestStatus
{
    /// <summary>idle | downloading | ok | error</summary>
    public volatile string State = "idle";
    public volatile string? Message;
}

/// <summary>
/// Mantém o manifesto de jogos em dia sem intervenção do utilizador: descarrega-o se ainda não existir
/// (uma máquina nova só precisa do gss-agent.exe) e verifica atualizações de tempos a tempos.
/// </summary>
public sealed class ManifestKeeper
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly AppPaths _paths;
    private readonly HttpClient _http;
    private readonly ManifestStatus _status;
    private readonly IAgentLog _log;
    private readonly SemaphoreSlim _wake = new(0, 1);

    public ManifestKeeper(AppPaths paths, HttpClient http, ManifestStatus status, IAgentLog log)
    {
        _paths = paths;
        _http = http;
        _status = status;
        _log = log;
    }

    /// <summary>Pede uma verificação já (ex.: botão «Tentar de novo»).</summary>
    public void RefreshNow()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* já há um pedido pendente */ }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var forced = false;
        while (!ct.IsCancellationRequested)
        {
            var success = true;
            if (forced || NeedsUpdate())
                success = await TryUpdateAsync(ct).ConfigureAwait(false);
            else if (_status.State == "idle")
                _status.State = "ok";

            var haveManifest = File.Exists(_paths.ManifestCacheFile);
            var wait = success ? TimeSpan.FromHours(6)
                     : haveManifest ? TimeSpan.FromHours(1)
                     : TimeSpan.FromMinutes(2);

            try { forced = await _wake.WaitAsync(wait, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    private bool NeedsUpdate()
    {
        if (!File.Exists(_paths.ManifestCacheFile)) return true;
        var meta = ManifestImporter.LoadMeta(_paths);
        return meta is null || DateTime.UtcNow - meta.DownloadedUtc > MaxAge;
    }

    private async Task<bool> TryUpdateAsync(CancellationToken ct)
    {
        var first = !File.Exists(_paths.ManifestCacheFile);
        _status.State = "downloading";
        _status.Message = first
            ? Loc.T("manifest.first")
            : Loc.T("manifest.check");
        _log.Write("INFO", _status.Message);

        try
        {
            var result = await ManifestImporter.UpdateAsync(_paths, _http, force: false, progress: null, ct).ConfigureAwait(false);
            _status.State = "ok";
            _status.Message = null;
            _log.Write("INFO", result.Status == ManifestUpdateStatus.Updated
                ? Loc.T("manifest.updated", result.GameCount.ToString("N0"))
                : Loc.T("manifest.uptodate"));
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                                       or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);

            _status.State = "error";
            _status.Message = first
                ? Loc.T("manifest.fail.first", ex.Message)
                : Loc.T("manifest.fail.update");
            _log.Write("AVISO", _status.Message);
            return false;
        }
    }
}
