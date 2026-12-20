using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

public sealed class AuthTokens
{
    public string AccessToken { get; init; } = "";
    public string? RefreshToken { get; init; }
    public DateTime ExpiresUtc { get; init; }
}

public sealed class AuthException : CloudException
{
    public string? ErrorCode { get; }
    public AuthException(string message, string? errorCode = null) : base(message) => ErrorCode = errorCode;
}

/// <summary>
/// Login com contas Microsoft (OneDrive pessoal) usando OAuth 2.0 com PKCE, sem bibliotecas externas.
/// Suporta o fluxo do browser (redirect para localhost) e o fluxo por código (útil na ROG Ally:
/// mostra um código para escreveres no telemóvel).
/// </summary>
public sealed class MicrosoftAuth
{
    public const string Authority = "https://login.microsoftonline.com/common/oauth2/v2.0";
    // Acesso só à pasta privada da aplicação (Aplicações/GameSaveSync) — não vê os restantes ficheiros.
    public const string Scopes = "Files.ReadWrite.AppFolder offline_access";

    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly string _authority;

    public MicrosoftAuth(HttpClient http, string clientId, string? authority = null)
    {
        _http = http;
        _clientId = clientId;
        _authority = authority ?? Authority;
    }

    // ───────────── PKCE ─────────────

    public static (string Verifier, string Challenge) CreatePkce()
    {
        var bytes = RandomNumberGenerator.GetBytes(48);
        var verifier = Base64Url(bytes);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public string BuildAuthorizeUrl(string redirectUri, string challenge, string state) =>
        $"{_authority}/authorize" +
        $"?client_id={Uri.EscapeDataString(_clientId)}" +
        "&response_type=code" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
        "&response_mode=query" +
        $"&scope={Uri.EscapeDataString(Scopes)}" +
        $"&code_challenge={challenge}&code_challenge_method=S256" +
        $"&state={Uri.EscapeDataString(state)}" +
        "&prompt=select_account";

    // ───────────── Fluxo do browser ─────────────

    public async Task<AuthTokens> LoginInteractiveAsync(Action<string> openBrowser, CancellationToken ct = default)
    {
        var (verifier, challenge) = CreatePkce();
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        var port = FreePort();
        var redirect = $"http://localhost:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();

        openBrowser(BuildAuthorizeUrl(redirect, challenge, state));

        var contextTask = listener.GetContextAsync();
        var finished = await Task.WhenAny(contextTask, Task.Delay(TimeSpan.FromMinutes(5), ct)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (finished != contextTask)
            throw new AuthException(Loc.T("auth.timeout"));

        var context = await contextTask.ConfigureAwait(false);
        var query = context.Request.QueryString;
        var code = query["code"];
        var error = query["error"];
        var returnedState = query["state"];

        var ok = code is not null && error is null && returnedState == state;
        await RespondAsync(context, ok).ConfigureAwait(false);

        if (error is not null)
            throw new AuthException(Loc.T("auth.denied", query["error_description"] ?? error), error);
        if (code is null || returnedState != state)
            throw new AuthException(Loc.T("auth.invalid"));

        return await RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
            ["scope"] = Scopes,
        }, ct).ConfigureAwait(false);
    }

    // ───────────── Fluxo por código (dispositivos sem teclado/browser à mão) ─────────────

    /// <summary>Versão com mensagem de texto pronta a mostrar (usada pela linha de comandos).</summary>
    public Task<AuthTokens> LoginDeviceCodeAsync(Action<string> showMessage, CancellationToken ct = default) =>
        LoginDeviceCodeAsync((uri, code) => showMessage(Loc.T("auth.devicecode", uri, code)), ct);

    /// <summary>Versão estruturada: entrega o endereço e o código separados (a interface mostra o código em grande).</summary>
    public async Task<AuthTokens> LoginDeviceCodeAsync(Action<string, string> onCode, CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["scope"] = Scopes,
        });
        using var resp = await _http.PostAsync($"{_authority}/devicecode", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw ParseError(json, resp.StatusCode);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var deviceCode = root.GetProperty("device_code").GetString()!;
        var userCode = root.GetProperty("user_code").GetString()!;
        var uri = root.GetProperty("verification_uri").GetString()!;
        var interval = root.TryGetProperty("interval", out var i) ? i.GetInt32() : 5;
        var expires = root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 900;

        onCode(uri, userCode);

        var deadline = DateTime.UtcNow.AddSeconds(expires);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);

            try
            {
                return await RequestTokenAsync(new Dictionary<string, string>
                {
                    ["client_id"] = _clientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = deviceCode,
                }, ct).ConfigureAwait(false);
            }
            catch (AuthException ex) when (ex.ErrorCode == "authorization_pending")
            {
                // Ainda não confirmou: continua a esperar.
            }
            catch (AuthException ex) when (ex.ErrorCode == "slow_down")
            {
                interval += 5;
            }
        }

        throw new AuthException(Loc.T("auth.expired"));
    }

    // ───────────── Renovação ─────────────

    public Task<AuthTokens> RefreshAsync(string refreshToken, CancellationToken ct = default) =>
        RequestTokenAsync(new Dictionary<string, string>
        {
            ["client_id"] = _clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = Scopes,
        }, ct);

    // ───────────── Internos ─────────────

    private async Task<AuthTokens> RequestTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var resp = await _http.PostAsync($"{_authority}/token", content, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw ParseError(json, resp.StatusCode);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var expiresIn = root.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;

        return new AuthTokens
        {
            AccessToken = root.GetProperty("access_token").GetString()!,
            RefreshToken = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null,
            ExpiresUtc = DateTime.UtcNow.AddSeconds(expiresIn),
        };
    }

    private static AuthException ParseError(string json, HttpStatusCode status)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var code = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
            var desc = doc.RootElement.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            // A descrição da Microsoft é multilinha (trace id, etc.): só interessa a primeira linha.
            var firstLine = desc?.Split('\n')[0].Trim();
            return new AuthException(firstLine ?? code ?? Loc.T("auth.error", (int)status), code);
        }
        catch (JsonException)
        {
            return new AuthException(Loc.T("auth.servererror", (int)status));
        }
    }

    private static async Task RespondAsync(HttpListenerContext context, bool ok)
    {
        var title = Loc.T(ok ? "auth.page.ok.title" : "auth.page.fail.title");
        var text = Loc.T(ok ? "auth.page.ok.text" : "auth.page.fail.text");
        var html = $"<html><head><meta charset='utf-8'></head><body style='font-family:sans-serif;text-align:center;margin-top:20vh'><h2>{title}</h2><p>{text}</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
