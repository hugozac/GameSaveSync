using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Ui;

/// <summary>
/// Servidor local (só 127.0.0.1) que alimenta a interface. É pequeno de propósito: HttpListener, sem frameworks.
///
/// Segurança: só aceita pedidos feitos para localhost, e qualquer ação (POST) exige um token aleatório
/// que só a nossa página conhece. Assim, outro site aberto no browser não consegue mandar fazer nada.
/// </summary>
public sealed class UiServer : IDisposable
{
    public const int DefaultPort = 47625;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    /// <summary>Ficheiros fixos embutidos na aplicação: ícones, logo e fontes (a página não usa nada externo).</summary>
    private static readonly Dictionary<string, (string Resource, string ContentType)> StaticFiles = new()
    {
        ["/icon.png"] = ("icon.png", "image/png"),
        ["/favicon.ico"] = ("favicon.ico", "image/x-icon"),
        ["/logo.png"] = ("logo.png", "image/png"),
        ["/emblem.png"] = ("emblem.png", "image/png"),
        ["/fonts/press-start-2p.woff2"] = ("fonts/press-start-2p.woff2", "font/woff2"),
        ["/fonts/vt323.woff2"] = ("fonts/vt323.woff2", "font/woff2"),
    };

    private readonly HttpListener _listener = new();
    private readonly GameService _games;
    private readonly CloudAccess _cloud;
    private readonly ArtService _art;
    private readonly SettingsStore _settings;
    private readonly AppPaths _paths;
    private readonly Action _requestSync;
    private readonly DateTime _startedUtc = DateTime.UtcNow;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public string Url { get; }
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public int Port { get; }

    private UiServer(int port, GameService games, CloudAccess cloud, ArtService art, SettingsStore settings,
        AppPaths paths, Action requestSync)
    {
        Port = port;
        Url = $"http://localhost:{port}/";
        _games = games;
        _cloud = cloud;
        _art = art;
        _settings = settings;
        _paths = paths;
        _requestSync = requestSync;
    }

    /// <summary>Tenta a porta preferida e, se estiver ocupada, uma livre. Devolve null se não conseguir.</summary>
    public static UiServer? TryStart(int preferredPort, GameService games, CloudAccess cloud, ArtService art,
        SettingsStore settings, AppPaths paths, Action requestSync)
    {
        foreach (var port in new[] { preferredPort, 0 })
        {
            if (port is < 0 or > 65535) continue;
            var actual = port == 0 ? FreePort() : port;
            var server = new UiServer(actual, games, cloud, art, settings, paths, requestSync);
            try
            {
                server._listener.Prefixes.Add($"http://localhost:{actual}/");
                server._listener.Prefixes.Add($"http://127.0.0.1:{actual}/");
                server._listener.Start();
                server._loop = Task.Run(server.LoopAsync);
                return server;
            }
            catch (HttpListenerException)
            {
                server._listener.Close();
            }
        }
        return null;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch (ObjectDisposedException) { }
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _cts.Dispose();
    }

    // ───────────── Ciclo de pedidos ─────────────

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => HandleSafeAsync(ctx));
        }
    }

    private async Task HandleSafeAsync(HttpListenerContext ctx)
    {
        try
        {
            await HandleAsync(ctx).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try { await WriteJsonAsync(ctx, 500, new { error = ex.Message }).ConfigureAwait(false); }
            catch (Exception inner) when (inner is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private bool SameOrigin(string? value) =>
        value is null || value == $"http://localhost:{Port}" || value == $"http://127.0.0.1:{Port}";

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var path = req.Url?.AbsolutePath ?? "/";

        // Só falamos com pedidos feitos para o nosso endereço local (proteção contra "DNS rebinding").
        var host = req.Headers["Host"];
        if (host != $"localhost:{Port}" && host != $"127.0.0.1:{Port}")
        {
            await WriteJsonAsync(ctx, 400, new { error = Loc.T("err.host") }).ConfigureAwait(false);
            return;
        }

        if (req.HttpMethod == "GET")
        {
            switch (path)
            {
                case "/":
                case "/index.html":
                    await WriteHtmlAsync(ctx).ConfigureAwait(false);
                    return;
                case "/api/state":
                    await WriteJsonAsync(ctx, 200, BuildState()).ConfigureAwait(false);
                    return;
                case "/api/snapshots":
                    await WriteJsonAsync(ctx, 200, _games.Snapshots(Query(ctx, "name"))).ConfigureAwait(false);
                    return;
                case "/art":
                    await WriteArtAsync(ctx).ConfigureAwait(false);
                    return;
                default:
                    if (StaticFiles.TryGetValue(path, out var file))
                    {
                        await WriteResourceAsync(ctx, file.Resource, file.ContentType).ConfigureAwait(false);
                        return;
                    }
                    await WriteJsonAsync(ctx, 404, new { error = Loc.T("err.notfound") }).ConfigureAwait(false);
                    return;
            }
        }

        if (req.HttpMethod != "POST")
        {
            await WriteJsonAsync(ctx, 405, new { error = Loc.T("err.method") }).ConfigureAwait(false);
            return;
        }

        // Ações: exigem o token da nossa página e a mesma origem.
        if (req.Headers["X-GSS-Token"] != Token || !SameOrigin(req.Headers["Origin"]))
        {
            await WriteJsonAsync(ctx, 403, new { error = Loc.T("err.unauthorized") }).ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(ctx).ConfigureAwait(false);
        await HandlePostAsync(ctx, path, body).ConfigureAwait(false);
    }

    private async Task HandlePostAsync(HttpListenerContext ctx, string path, JsonElement body)
    {
        string Str(string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v) &&
                                  v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string key) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(key, out var v) &&
                                 v.ValueKind == JsonValueKind.True;

        try
        {
            switch (path)
            {
                case "/api/scan":
                {
                    var candidates = await Task.Run(() => _games.Scan(Bool("deep"))).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, candidates).ConfigureAwait(false);
                    return;
                }

                case "/api/track":
                    _games.TrackFromScan(Str("name"));
                    await WriteJsonAsync(ctx, 200, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/untrack":
                    _games.Untrack(Str("name"));
                    await WriteJsonAsync(ctx, 200, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/sync":
                {
                    var choice = Str("choice") switch
                    {
                        "local" => ConflictChoice.KeepLocal,
                        "cloud" => ConflictChoice.KeepCloud,
                        _ => ConflictChoice.Ask,
                    };
                    var results = await _games.SyncAsync(new[] { Str("name") }, choice, _cts.Token).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, results.Select(Outcome).FirstOrDefault()
                        ?? new { game = Str("name"), action = "None", message = Loc.T("sync.nothing.untracked") }).ConfigureAwait(false);
                    return;
                }

                case "/api/adopt":
                {
                    // Jogo que existe na cloud (vindo de outra máquina): marca aqui e traz os saves.
                    var name = Str("name");
                    await Task.Run(() => _games.TrackFromScan(name)).ConfigureAwait(false);
                    var results = await _games.SyncAsync(new[] { name }, ConflictChoice.Ask, _cts.Token).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, results.Select(Outcome).FirstOrDefault()
                        ?? new { game = name, action = "None", message = Loc.T("sync.nothing") }).ConfigureAwait(false);
                    return;
                }

                case "/api/backup":
                {
                    var r = await _games.BackupNowAsync(Str("name"), _cts.Token).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, new
                    {
                        status = r.Status.ToString(),
                        items = r.Snapshot is null ? 0 : r.Snapshot.Files.Count + r.Snapshot.Registry.Count,
                        error = r.Error,
                        warnings = r.Warnings,
                    }).ConfigureAwait(false);
                    return;
                }

                case "/api/restore":
                {
                    var r = await _games.RestoreAsync(Str("name"), Str("snapshotId"), _cts.Token).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, new
                    {
                        restored = r.FilesRestored + r.RegistryKeysRestored,
                        skipped = r.Skipped,
                        aborted = r.Aborted,
                        warnings = r.Warnings,
                    }).ConfigureAwait(false);
                    return;
                }

                case "/api/sync-all":
                    _requestSync();
                    await WriteJsonAsync(ctx, 202, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/settings":
                {
                    var clientId = Str("cloudClientId").Trim();
                    var gridKey = Str("steamGridDbKey").Trim();
                    var language = Str("language").Trim();

                    if (language.Length > 0 && !Loc.IsValidSetting(language))
                    {
                        await WriteJsonAsync(ctx, 400, new { error = Loc.T("err.language") }).ConfigureAwait(false);
                        return;
                    }

                    if (clientId.Length > 0 && !Guid.TryParse(clientId, out _))
                    {
                        await WriteJsonAsync(ctx, 400, new { error = Loc.T("err.clientid") }).ConfigureAwait(false);
                        return;
                    }

                    _settings.Update(s =>
                    {
                        if (clientId.Length > 0) s.CloudClientId = Guid.Parse(clientId).ToString();
                        if (language.Length > 0) s.Language = language;
                        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("steamGridDbKey", out _))
                            s.SteamGridDbApiKey = gridKey.Length == 0 ? null : gridKey;
                    });
                    if (language.Length > 0) Loc.Apply(language);
                    await WriteJsonAsync(ctx, 200, new { ok = true }).ConfigureAwait(false);
                    return;
                }

                case "/api/cloud/login":
                    _cloud.StartLogin(Bool("deviceCode"), UiLauncher.OpenInBrowser, _requestSync);
                    await WriteJsonAsync(ctx, 202, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/cloud/logout":
                    _cloud.Logout();
                    await WriteJsonAsync(ctx, 200, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/manifest/refresh":
                    _games.RefreshManifestRequested?.Invoke();
                    await WriteJsonAsync(ctx, 202, new { ok = true }).ConfigureAwait(false);
                    return;

                case "/api/autostart":
                {
                    var exe = Environment.ProcessPath;
                    if (!AgentInstaller.IsSupportedFor(exe))
                    {
                        await WriteJsonAsync(ctx, 400, new { error = Loc.T("err.autostart") }).ConfigureAwait(false);
                        return;
                    }

                    var enable = Bool("enabled");
                    AgentInstaller.SetAutostart(exe, enable);
                    var shortcut = enable ? await Task.Run(() => AgentInstaller.TryCreateShortcut(exe!)).ConfigureAwait(false) : false;
                    if (!enable) AgentInstaller.RemoveShortcut();
                    await WriteJsonAsync(ctx, 200, new { ok = true, enabled = enable, shortcut }).ConfigureAwait(false);
                    return;
                }

                case "/api/open-backups":
                {
                    var dir = _settings.Load().EffectiveBackupRoot(_paths);
                    Directory.CreateDirectory(dir);
                    UiLauncher.OpenFolder(dir);
                    await WriteJsonAsync(ctx, 200, new { ok = true }).ConfigureAwait(false);
                    return;
                }

                default:
                    await WriteJsonAsync(ctx, 404, new { error = Loc.T("err.notfound") }).ConfigureAwait(false);
                    return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or CloudException or IOException
                                       or UnauthorizedAccessException or ArgumentException)
        {
            await WriteJsonAsync(ctx, 400, new { error = ex.Message }).ConfigureAwait(false);
        }
    }

    private static object Outcome(SyncOutcome o) => new { game = o.Game, action = o.Action.ToString(), message = o.Message };

    // ───────────── Estado completo ─────────────

    private object BuildState()
    {
        _games.RefreshRemoteIfStale();

        var settings = _settings.Load();
        var db = _games.Database;
        var status = AgentStatus.TryLoad(_paths);

        return new
        {
            machine = Environment.MachineName,
            language = new { setting = Loc.IsValidSetting(settings.Language) ? settings.Language : "pt", effective = Loc.Language },
            version = typeof(UiServer).Assembly.GetName().Version?.ToString(3) ?? "",
            agentStartedUtc = _startedUtc,
            manifest = new
            {
                games = db?.Games.Count ?? 0,
                updatedUtc = db?.GeneratedUtc,
                state = _games.ManifestState.State,
                message = _games.ManifestState.Message,
            },
            autostart = new
            {
                supported = AgentInstaller.IsSupportedFor(Environment.ProcessPath),
                enabled = AgentInstaller.IsAutostartEnabled(),
            },
            cloud = new
            {
                hasClientId = _cloud.HasClientId,
                loggedIn = _cloud.IsLoggedIn,
                problem = _cloud.Problem,
                login = new
                {
                    inProgress = _cloud.LoginInProgress,
                    message = _cloud.LoginMessage,
                    error = _cloud.LoginError,
                    deviceUri = _cloud.LoginDeviceUri,
                    deviceCode = _cloud.LoginDeviceCode,
                },
            },
            settings = new
            {
                hasSteamGridKey = !string.IsNullOrWhiteSpace(settings.SteamGridDbApiKey),
                backupRoot = settings.EffectiveBackupRoot(_paths),
                maxSnapshots = settings.MaxSnapshotsPerGame,
            },
            lastWarning = status?.LastWarning,
            cards = _games.BuildCards(),
            events = _games.RecentEvents().Select(e => new { kind = e.Kind.ToString(), game = e.Game, message = e.Message, atUtc = e.AtUtc }),
        };
    }

    // ───────────── Respostas ─────────────

    private static string Query(HttpListenerContext ctx, string key) => ctx.Request.QueryString[key] ?? "";

    private static async Task<JsonElement> ReadBodyAsync(HttpListenerContext ctx)
    {
        if (!ctx.Request.HasEntityBody) return default;
        if (ctx.Request.ContentLength64 > 64 * 1024) return default;

        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync().ConfigureAwait(false);
        try { return JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { return default; }
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        ctx.Response.KeepAlive = false; // uma ligação por pedido: simples e sem estados partilhados
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private async Task WriteHtmlAsync(HttpListenerContext ctx)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")
                           ?? throw new InvalidOperationException(Loc.T("err.ui.missing"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var html = (await reader.ReadToEndAsync().ConfigureAwait(false))
            .Replace("{{TOKEN}}", Token)
            .Replace("{{LANG}}", Loc.Language);

        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.KeepAlive = false;
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        // A página não precisa de nada externo: bloqueia tudo o resto.
        ctx.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; frame-ancestors 'none'";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    /// <summary>Ícones embutidos na aplicação (o Edge usa-os na janela e na barra de tarefas).</summary>
    private static async Task WriteResourceAsync(HttpListenerContext ctx, string name, string contentType)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream is null)
        {
            await WriteJsonAsync(ctx, 404, new { error = Loc.T("err.notfound") }).ConfigureAwait(false);
            return;
        }

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(false);
        var bytes = ms.ToArray();

        ctx.Response.KeepAlive = false;
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = contentType;
        ctx.Response.Headers["Cache-Control"] = "public, max-age=604800";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private async Task WriteArtAsync(HttpListenerContext ctx)
    {
        var game = _games.Database?.FindByName(Query(ctx, "name"));
        var image = game is null ? null : await _art.GetAsync(game, _cts.Token).ConfigureAwait(false);

        if (image is null)
        {
            ctx.Response.KeepAlive = false;
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
            return;
        }

        ctx.Response.KeepAlive = false;
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = image.ContentType;
        ctx.Response.Headers["Cache-Control"] = "public, max-age=86400";
        ctx.Response.ContentLength64 = image.Data.Length;
        await ctx.Response.OutputStream.WriteAsync(image.Data).ConfigureAwait(false);
        ctx.Response.Close();
    }
}

/// <summary>Abre a interface numa janela própria (sem barra de endereço) usando o Edge/Chrome já instalados.</summary>
public static class UiLauncher
{
    public static void OpenAppWindow(string url)
    {
        var browser = FindChromiumBrowser();
        if (browser is not null)
        {
            try
            {
                Process.Start(new ProcessStartInfo(browser, $"--app={url} --window-size=1360,860")
                {
                    UseShellExecute = false,
                });
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        }

        OpenInBrowser(url);
    }

    public static void OpenInBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public static void OpenFolder(string dir)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private static string? FindChromiumBrowser()
    {
        if (!OperatingSystem.IsWindows()) return null;

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        };
        var relative = new[]
        {
            @"Microsoft\Edge\Application\msedge.exe",
            @"Google\Chrome\Application\chrome.exe",
        };

        foreach (var rel in relative)
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                var candidate = Path.Combine(root, rel);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }
}
