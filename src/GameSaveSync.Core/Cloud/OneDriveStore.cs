using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

/// <summary>
/// OneDrive através do Microsoft Graph, limitado à pasta privada da aplicação
/// (em "Aplicações/GameSaveSync" no teu OneDrive).
/// </summary>
public sealed class OneDriveStore : ICloudStore
{
    public const string GraphRoot = "https://graph.microsoft.com/v1.0/me/drive/special/approot";
    private const int MaxSimpleUploadBytes = 250 * 1024 * 1024; // limite do upload simples do Graph

    private readonly HttpClient _http;
    private readonly Func<CancellationToken, bool, Task<string>> _getToken;

    /// <param name="getToken">Devolve um access token; o segundo argumento pede renovação forçada.</param>
    public OneDriveStore(HttpClient http, Func<CancellationToken, bool, Task<string>> getToken)
    {
        _http = http;
        _getToken = getToken;
    }

    public OneDriveStore(HttpClient http, OneDriveSession session)
        : this(http, (ct, force) => session.GetAccessTokenAsync(ct, force)) { }

    // ───────────── Interface ─────────────

    public async Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct = default)
    {
        var items = await ListChildrenAsync($"{GraphRoot}/children?$select=name,folder,size&$top=200", ct).ConfigureAwait(false);
        return items.Where(i => i.IsFolder).Select(i => i.Name).ToList();
    }

    public async Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string folder, CancellationToken ct = default)
    {
        var url = $"{GraphRoot}:/{Escape(folder)}:/children?$select=name,folder,size&$top=200";
        var items = await ListChildrenAsync(url, ct).ConfigureAwait(false);
        return items.Where(i => !i.IsFolder).Select(i => new RemoteFile(i.Name, i.Size)).ToList();
    }

    public async Task UploadAsync(string folder, string name, byte[] content, CancellationToken ct = default)
    {
        if (content.Length > MaxSimpleUploadBytes)
            throw new CloudException(Loc.T("onedrive.toolarge", name, content.Length / 1024 / 1024));

        var url = $"{GraphRoot}:/{Escape(folder)}/{Uri.EscapeDataString(name)}:/content";
        using var resp = await SendAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(content) };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return req;
        }, ct).ConfigureAwait(false);

        await EnsureSuccessAsync(resp, Loc.T("onedrive.act.upload", name)).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadAsync(string folder, string name, CancellationToken ct = default)
    {
        var url = $"{GraphRoot}:/{Escape(folder)}/{Uri.EscapeDataString(name)}:/content";
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, Loc.T("onedrive.act.download", name)).ConfigureAwait(false);
        return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string folder, string name, CancellationToken ct = default)
    {
        var url = $"{GraphRoot}:/{Escape(folder)}/{Uri.EscapeDataString(name)}";
        using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, url), ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return;
        await EnsureSuccessAsync(resp, Loc.T("onedrive.act.delete", name)).ConfigureAwait(false);
    }

    // ───────────── Internos ─────────────

    private sealed record Item(string Name, bool IsFolder, long Size);

    private async Task<List<Item>> ListChildrenAsync(string firstUrl, CancellationToken ct)
    {
        var result = new List<Item>();
        string? url = firstUrl;

        while (url is not null)
        {
            var current = url;
            using var resp = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, current), ct).ConfigureAwait(false);

            // Pasta ainda não existe (primeiro uso): é uma lista vazia, não um erro.
            if (resp.StatusCode == HttpStatusCode.NotFound) return result;
            await EnsureSuccessAsync(resp, Loc.T("onedrive.act.list")).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.TryGetProperty("value", out var values))
            {
                foreach (var v in values.EnumerateArray())
                {
                    var name = v.GetProperty("name").GetString() ?? "";
                    var isFolder = v.TryGetProperty("folder", out _);
                    var size = v.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    result.Add(new Item(name, isFolder, size));
                }
            }

            url = doc.RootElement.TryGetProperty("@odata.nextLink", out var next) ? next.GetString() : null;
        }

        return result;
    }

    /// <summary>Envia o pedido com o token; renova o token uma vez se expirou e repete em caso de limite de ritmo.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var forceRefresh = false;

        for (var attempt = 0; ; attempt++)
        {
            var token = await _getToken(ct, forceRefresh).ConfigureAwait(false);
            using var req = build();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized && !forceRefresh)
            {
                resp.Dispose();
                forceRefresh = true;
                continue;
            }

            if ((resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.ServiceUnavailable)
                && attempt < 4)
            {
                var wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
                resp.Dispose();
                await Task.Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct).ConfigureAwait(false);
                continue;
            }

            return resp;
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string action)
    {
        if (resp.IsSuccessStatusCode) return;

        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            detail = doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }

        throw new CloudException(Loc.T("onedrive.failed", action, (int)resp.StatusCode, detail).Trim());
    }

    /// <summary>Codifica cada segmento do caminho (nomes de jogos têm espaços, ':' e acentos).</summary>
    private static string Escape(string path) =>
        string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
}
