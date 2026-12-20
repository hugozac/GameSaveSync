using GameSaveSync.Core.Config;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

/// <summary>
/// Liga as definições (ID da aplicação) e a sessão do OneDrive num só sítio.
/// O agente e a interface partilham esta classe: o utilizador pode configurar e iniciar sessão
/// pela interface com o agente já a correr, sem reiniciar nada.
/// </summary>
public sealed class CloudAccess
{
    private readonly AppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly HttpClient _http;
    private readonly object _gate = new();

    private OneDriveSession? _session;
    private OneDriveStore? _store;
    private string? _clientIdInUse;

    public CloudAccess(AppPaths paths, SettingsStore settings, HttpClient http)
    {
        _paths = paths;
        _settings = settings;
        _http = http;
    }

    /// <summary>Estado do login iniciado pela interface (para mostrar o código ou o erro).</summary>
    public string? LoginMessage { get; private set; }
    /// <summary>Login por código: endereço a abrir e código a escrever (a interface mostra-os em separado).</summary>
    public string? LoginDeviceUri { get; private set; }
    public string? LoginDeviceCode { get; private set; }
    public string? LoginError { get; private set; }
    public bool LoginInProgress { get; private set; }

    /// <summary>Cloud pronta a usar (ID configurado e sessão iniciada); caso contrário null.</summary>
    public ICloudStore? Store
    {
        get
        {
            lock (_gate)
            {
                EnsureSession();
                return _session is { IsLoggedIn: true } ? _store : null;
            }
        }
    }

    public bool HasClientId => !string.IsNullOrWhiteSpace(_settings.Load().CloudClientId);

    public bool IsLoggedIn
    {
        get { lock (_gate) { EnsureSession(); return _session?.IsLoggedIn == true; } }
    }

    /// <summary>Porque é que a cloud não está pronta (null se estiver).</summary>
    public string? Problem
    {
        get
        {
            if (!HasClientId) return Loc.T("cloud.problem.noclient");
            return IsLoggedIn ? null : Loc.T("cloud.problem.nologin");
        }
    }

    private void EnsureSession()
    {
        var clientId = _settings.Load().CloudClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            _session = null;
            _store = null;
            _clientIdInUse = null;
            return;
        }

        if (_session is not null && clientId == _clientIdInUse) return;

        var auth = new MicrosoftAuth(_http, clientId!);
        _session = new OneDriveSession(auth, TokenStore.ForDataDir(_paths.DataDir));
        _store = new OneDriveStore(_http, _session);
        _clientIdInUse = clientId;
    }

    /// <summary>
    /// Inicia sessão sem bloquear quem chama: o progresso (código de dispositivo, erro) fica em LoginMessage/LoginError.
    /// </summary>
    public void StartLogin(bool deviceCode, Action<string> openBrowser, Action? onSuccess = null)
    {
        OneDriveSession session;
        lock (_gate)
        {
            if (LoginInProgress) return;
            EnsureSession();
            if (_session is null) { LoginError = Loc.T("cloud.login.noclient"); return; }
            session = _session;
            LoginInProgress = true;
            LoginMessage = null;
            LoginDeviceUri = LoginDeviceCode = null;
            LoginError = null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (deviceCode)
                    await session.LoginAsync(a => a.LoginDeviceCodeAsync((uri, code) =>
                    {
                        LoginDeviceUri = uri;
                        LoginDeviceCode = code;
                        LoginMessage = Loc.T("auth.devicecode", uri, code);
                    })).ConfigureAwait(false);
                else
                    await session.LoginAsync(a => a.LoginInteractiveAsync(openBrowser)).ConfigureAwait(false);

                LoginMessage = null;
                LoginDeviceUri = LoginDeviceCode = null;
                onSuccess?.Invoke();
            }
            catch (Exception ex) when (ex is CloudException or System.Net.HttpListenerException or HttpRequestException
                                           or InvalidOperationException)
            {
                LoginError = ex.Message;
            }
            finally
            {
                LoginInProgress = false;
            }
        });
    }

    public void Logout()
    {
        lock (_gate)
        {
            EnsureSession();
            _session?.Logout();
            TokenStore.ForDataDir(_paths.DataDir).Clear();
        }
    }
}
