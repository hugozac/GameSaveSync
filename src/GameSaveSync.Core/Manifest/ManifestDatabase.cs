using System.Text.Json;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Matching;

namespace GameSaveSync.Core.Manifest;

/// <summary>Manifesto carregado em memória, com índices para procura rápida.</summary>
public sealed class ManifestDatabase
{
    private readonly Dictionary<string, ManifestGame> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ManifestGame>> _byStrict = new();
    private readonly Dictionary<string, List<ManifestGame>> _byLoose = new();
    private readonly Dictionary<string, List<ManifestGame>> _byInstallDir = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, ManifestGame> _bySteam = new();
    private readonly Dictionary<long, ManifestGame> _byGog = new();
    private readonly Dictionary<string, string> _aliasStrict = new();

    public IReadOnlyList<ManifestGame> Games { get; }
    public DateTime GeneratedUtc { get; }

    public ManifestDatabase(ManifestCache cache)
    {
        Games = cache.Games;
        GeneratedUtc = cache.GeneratedUtc;

        foreach (var g in cache.Games)
        {
            _byName[g.Name] = g;
            Add(_byStrict, NameNormalizer.Strict(g.Name), g);
            Add(_byLoose, NameNormalizer.Loose(g.Name), g);

            if (g.SteamId is { } steam) _bySteam.TryAdd(steam, g);
            if (g.GogId is { } gog) _byGog.TryAdd(gog, g);

            foreach (var dir in g.InstallDirs)
                if (!string.IsNullOrWhiteSpace(dir))
                    Add(_byInstallDir, dir, g);
        }

        foreach (var (alias, target) in cache.Aliases)
            _aliasStrict.TryAdd(NameNormalizer.Strict(alias), target);
    }

    public static ManifestDatabase? TryLoad(AppPaths paths)
    {
        if (!File.Exists(paths.ManifestCacheFile)) return null;
        try
        {
            using var fs = File.OpenRead(paths.ManifestCacheFile);
            var cache = JsonSerializer.Deserialize<ManifestCache>(fs);
            return cache is null ? null : new ManifestDatabase(cache);
        }
        catch (JsonException) { return null; }
    }

    public ManifestGame? FindByName(string name) =>
        _byName.TryGetValue(name, out var g) ? g : null;

    public ManifestGame? FindBySteamId(long id) => _bySteam.GetValueOrDefault(id);
    public ManifestGame? FindByGogId(long id) => _byGog.GetValueOrDefault(id);

    public IReadOnlyList<ManifestGame> FindByInstallDir(string folderName) =>
        _byInstallDir.TryGetValue(folderName, out var l) ? l : Array.Empty<ManifestGame>();

    public IReadOnlyList<ManifestGame> FindByStrictName(string strictKey)
    {
        if (_byStrict.TryGetValue(strictKey, out var l)) return l;
        if (_aliasStrict.TryGetValue(strictKey, out var target) && FindByName(target) is { } g) return new[] { g };
        return Array.Empty<ManifestGame>();
    }

    public IReadOnlyList<ManifestGame> FindByLooseName(string looseKey) =>
        _byLoose.TryGetValue(looseKey, out var l) ? l : Array.Empty<ManifestGame>();

    /// <summary>Procura simples por texto (todas as palavras têm de aparecer no nome).</summary>
    public IEnumerable<ManifestGame> Search(string text, int max = 20)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) yield break;

        var count = 0;
        foreach (var g in Games)
        {
            if (words.All(w => g.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
            {
                yield return g;
                if (++count >= max) yield break;
            }
        }
    }

    private static void Add<TKey>(Dictionary<TKey, List<ManifestGame>> map, TKey key, ManifestGame game)
        where TKey : notnull
    {
        if (key is string s && s.Length == 0) return;
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<ManifestGame>(1);
        list.Add(game);
    }
}
