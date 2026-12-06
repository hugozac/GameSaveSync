using System.Net;
using System.Text;
using System.Text.Json;
using GameSaveSync.Core.Config;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace GameSaveSync.Core.Manifest;

public enum ManifestUpdateStatus { Updated, NotModified }

public sealed record ManifestUpdateResult(ManifestUpdateStatus Status, int GameCount);

/// <summary>
/// Descarrega o manifesto do Ludusavi (derivado da PCGamingWiki) e converte-o numa cache JSON compacta.
/// O YAML original tem ~18 MB; é processado bloco a bloco (um jogo de cada vez) para manter a memória baixa.
/// </summary>
public static class ManifestImporter
{
    public const string DefaultUrl =
        "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";

    private static readonly JsonSerializerOptions CacheJson = new() { WriteIndented = false };

    // ---- Modelos "crus" do YAML (só os campos que interessam; o resto é ignorado) ----
    private sealed class RawWhen { public string? Os { get; set; } public string? Store { get; set; } }
    private sealed class RawTagged { public List<string>? Tags { get; set; } public List<RawWhen>? When { get; set; } }
    private sealed class RawStoreId { public long? Id { get; set; } }
    private sealed class RawGame
    {
        public Dictionary<string, RawTagged?>? Files { get; set; }
        public Dictionary<string, RawTagged?>? Registry { get; set; }
        public Dictionary<string, object?>? InstallDir { get; set; }
        public RawStoreId? Steam { get; set; }
        public RawStoreId? Gog { get; set; }
        public string? Alias { get; set; }
    }

    public static async Task<ManifestUpdateResult> UpdateAsync(
        AppPaths paths, HttpClient http, bool force = false,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(paths.ManifestDir);
        var meta = LoadMeta(paths);

        using var req = new HttpRequestMessage(HttpMethod.Get, DefaultUrl);
        if (!force && meta?.ETag is not null && File.Exists(paths.ManifestCacheFile))
            req.Headers.TryAddWithoutValidation("If-None-Match", meta.ETag);

        progress?.Report("A contactar o servidor do manifesto…");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.NotModified)
            return new ManifestUpdateResult(ManifestUpdateStatus.NotModified, meta?.GameCount ?? 0);

        resp.EnsureSuccessStatusCode();

        var tmp = Path.Combine(paths.ManifestDir, "manifest.yaml.tmp");
        progress?.Report("A descarregar o manifesto (~18 MB)…");
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = File.Create(tmp))
        {
            await src.CopyToAsync(dst, ct).ConfigureAwait(false);
        }

        try
        {
            progress?.Report("A processar o manifesto…");
            var cache = await Task.Run(() => ImportFile(tmp, DefaultUrl), ct).ConfigureAwait(false);
            SaveCache(paths, cache);
            SaveMeta(paths, new ManifestMeta
            {
                ETag = resp.Headers.ETag?.ToString(),
                DownloadedUtc = DateTime.UtcNow,
                Source = DefaultUrl,
                GameCount = cache.Games.Count,
            });
            return new ManifestUpdateResult(ManifestUpdateStatus.Updated, cache.Games.Count);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    /// <summary>Importa um ficheiro YAML local (útil offline e em testes) e grava a cache.</summary>
    public static ManifestUpdateResult ImportLocalFile(AppPaths paths, string yamlPath)
    {
        Directory.CreateDirectory(paths.ManifestDir);
        var cache = ImportFile(yamlPath, yamlPath);
        SaveCache(paths, cache);
        SaveMeta(paths, new ManifestMeta
        {
            DownloadedUtc = DateTime.UtcNow,
            Source = yamlPath,
            GameCount = cache.Games.Count,
        });
        return new ManifestUpdateResult(ManifestUpdateStatus.Updated, cache.Games.Count);
    }

    public static ManifestCache ImportFile(string yamlPath, string source)
    {
        using var reader = new StreamReader(yamlPath, Encoding.UTF8);
        return Import(reader, source);
    }

    public static ManifestCache Import(TextReader reader, string source)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();

        var cache = new ManifestCache { Source = source, GeneratedUtc = DateTime.UtcNow };
        var block = new StringBuilder();

        void Flush()
        {
            if (block.Length == 0) return;
            try
            {
                var parsed = deserializer.Deserialize<Dictionary<string, RawGame?>>(block.ToString());
                if (parsed is not null)
                    foreach (var (name, raw) in parsed)
                        AddGame(cache, name, raw);
            }
            catch (YamlDotNet.Core.YamlException)
            {
                // Um bloco inválido não deve impedir a importação dos restantes.
            }
            block.Clear();
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0) { if (block.Length > 0) block.AppendLine(); continue; }
            if (line == "---") continue;

            // Uma linha sem indentação (e que não seja comentário) abre o bloco de um novo jogo.
            if (!char.IsWhiteSpace(line[0]) && line[0] != '#')
                Flush();

            block.AppendLine(line);
        }
        Flush();

        cache.Games.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return cache;
    }

    private static void AddGame(ManifestCache cache, string name, RawGame? raw)
    {
        if (raw is null) return;

        if (!string.IsNullOrWhiteSpace(raw.Alias))
        {
            cache.Aliases[name] = raw.Alias!;
            return;
        }

        var game = new ManifestGame
        {
            Name = name,
            SteamId = raw.Steam?.Id,
            GogId = raw.Gog?.Id,
        };

        if (raw.InstallDir is not null)
            game.InstallDirs.AddRange(raw.InstallDir.Keys);

        if (raw.Files is not null)
        {
            foreach (var (path, tagged) in raw.Files)
            {
                if (!AppliesToWindows(tagged?.When)) continue;
                var (save, config) = ReadTags(tagged?.Tags);
                game.Files.Add(new ManifestFileRule { Path = path, Save = save, Config = config });
            }
        }

        if (raw.Registry is not null)
        {
            foreach (var (key, tagged) in raw.Registry)
            {
                if (!AppliesToWindows(tagged?.When)) continue;
                var (save, config) = ReadTags(tagged?.Tags);
                game.Registry.Add(new ManifestRegistryRule { Key = key, Save = save, Config = config });
            }
        }

        // Jogos sem nada para guardar em Windows não interessam.
        if (game.Files.Count == 0 && game.Registry.Count == 0) return;
        cache.Games.Add(game);
    }

    private static bool AppliesToWindows(List<RawWhen>? when) =>
        when is null || when.Count == 0 ||
        when.Any(w => string.IsNullOrEmpty(w.Os) || w.Os.Equals("windows", StringComparison.OrdinalIgnoreCase));

    /// <summary>Sem tags = tratado como save (preferimos guardar a mais do que perder um save).</summary>
    private static (bool Save, bool Config) ReadTags(List<string>? tags)
    {
        if (tags is null || tags.Count == 0) return (true, false);
        var save = tags.Contains("save", StringComparer.OrdinalIgnoreCase);
        var config = tags.Contains("config", StringComparer.OrdinalIgnoreCase);
        // Só tags desconhecidas (ex.: apenas "other") -> tratar como save.
        if (!save && !config) save = true;
        return (save, config);
    }

    // ---- Persistência ----

    public static void SaveCache(AppPaths paths, ManifestCache cache)
    {
        Directory.CreateDirectory(paths.ManifestDir);
        var tmp = paths.ManifestCacheFile + ".tmp";
        using (var fs = File.Create(tmp))
            JsonSerializer.Serialize(fs, cache, CacheJson);
        File.Move(tmp, paths.ManifestCacheFile, overwrite: true);
    }

    public static ManifestMeta? LoadMeta(AppPaths paths)
    {
        try
        {
            return File.Exists(paths.ManifestMetaFile)
                ? JsonSerializer.Deserialize<ManifestMeta>(File.ReadAllText(paths.ManifestMetaFile))
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static void SaveMeta(AppPaths paths, ManifestMeta meta) =>
        File.WriteAllText(paths.ManifestMetaFile, JsonSerializer.Serialize(meta));
}
