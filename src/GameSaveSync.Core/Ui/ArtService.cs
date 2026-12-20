using System.Text.Json;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Ui;

public sealed record ArtImage(byte[] Data, string ContentType);

/// <summary>
/// Capas dos jogos. Para jogos com ID da Steam usa a CDN pública da Steam (sem chave nem conta);
/// para os restantes, e se o utilizador configurar uma chave gratuita, usa a SteamGridDB.
/// As imagens ficam em cache no disco: a interface abre depressa e funciona sem rede.
/// </summary>
public sealed class ArtService
{
    private static readonly TimeSpan MissRetry = TimeSpan.FromDays(7);

    private readonly string _cacheDir;
    private readonly HttpClient _http;
    private readonly Func<string?> _steamGridKey;
    private readonly SemaphoreSlim _gate = new(3);

    public ArtService(string cacheDir, HttpClient http, Func<string?> steamGridKey)
    {
        _cacheDir = cacheDir;
        _http = http;
        _steamGridKey = steamGridKey;
    }

    public async Task<ArtImage?> GetAsync(ManifestGame game, CancellationToken ct = default)
    {
        var key = FileNames.Safe(game.Name);
        var cached = ReadCache(key);
        if (cached is not null) return cached;

        var missFile = Path.Combine(_cacheDir, key + ".none");
        if (File.Exists(missFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(missFile) < MissRetry)
            return null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Outro pedido pode ter descarregado entretanto.
            cached = ReadCache(key);
            if (cached is not null) return cached;

            var image = await FetchAsync(game, ct).ConfigureAwait(false);
            Directory.CreateDirectory(_cacheDir);

            if (image is null)
            {
                File.WriteAllText(missFile, DateTime.UtcNow.ToString("O"));
                return null;
            }

            File.WriteAllBytes(Path.Combine(_cacheDir, key + ExtensionFor(image.ContentType)), image.Data);
            return image;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ArtImage?> FetchAsync(ManifestGame game, CancellationToken ct)
    {
        if (game.SteamId is { } steam)
        {
            foreach (var host in new[] { "cdn.cloudflare.steamstatic.com", "cdn.akamai.steamstatic.com" })
            {
                // Capa vertical primeiro; o "header" (horizontal) só se não houver.
                foreach (var file in new[] { "library_600x900.jpg", "header.jpg" })
                {
                    var img = await TryDownloadAsync($"https://{host}/steam/apps/{steam}/{file}", null, ct).ConfigureAwait(false);
                    if (img is not null) return img;
                }
            }
        }

        var key = _steamGridKey();
        if (!string.IsNullOrWhiteSpace(key))
        {
            var url = await FindSteamGridUrlAsync(game.Name, key, ct).ConfigureAwait(false);
            if (url is not null)
                return await TryDownloadAsync(url, null, ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<string?> FindSteamGridUrlAsync(string name, string key, CancellationToken ct)
    {
        try
        {
            var search = await GetJsonAsync(
                $"https://www.steamgriddb.com/api/v2/search/autocomplete/{Uri.EscapeDataString(name)}", key, ct).ConfigureAwait(false);
            var first = search?.RootElement.GetProperty("data").EnumerateArray().FirstOrDefault();
            if (first is null || first.Value.ValueKind != JsonValueKind.Object) return null;
            var id = first.Value.GetProperty("id").GetInt64();

            var grids = await GetJsonAsync(
                $"https://www.steamgriddb.com/api/v2/grids/game/{id}?dimensions=600x900&types=static", key, ct).ConfigureAwait(false);
            var grid = grids?.RootElement.GetProperty("data").EnumerateArray().FirstOrDefault();
            return grid is { ValueKind: JsonValueKind.Object } g ? g.GetProperty("url").GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException
                                       or InvalidOperationException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, string bearer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private async Task<ArtImage?> TryDownloadAsync(string url, string? bearer, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (bearer is not null)
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (data.Length is < 200 or > 8 * 1024 * 1024) return null;

            var type = Sniff(data);
            return type is null ? null : new ArtImage(data, type);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (ex is TaskCanceledException && ct.IsCancellationRequested) throw;
            return null;
        }
    }

    /// <summary>Só aceitamos o que realmente é imagem (evita guardar páginas de erro HTML).</summary>
    internal static string? Sniff(byte[] d)
    {
        if (d.Length > 3 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return "image/jpeg";
        if (d.Length > 4 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47) return "image/png";
        if (d.Length > 12 && d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F' && d[8] == 'W' && d[9] == 'E') return "image/webp";
        return null;
    }

    private static string ExtensionFor(string contentType) => contentType switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => ".jpg",
    };

    private ArtImage? ReadCache(string key)
    {
        foreach (var (ext, type) in new[] { (".jpg", "image/jpeg"), (".png", "image/png"), (".webp", "image/webp") })
        {
            var file = Path.Combine(_cacheDir, key + ext);
            if (!File.Exists(file)) continue;
            try { return new ArtImage(File.ReadAllBytes(file), type); }
            catch (IOException) { return null; }
        }
        return null;
    }
}
