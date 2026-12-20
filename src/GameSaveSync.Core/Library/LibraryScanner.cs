using System.Collections.Concurrent;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Detection;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Matching;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Saves;

namespace GameSaveSync.Core.Library;

/// <summary>Um jogo reconhecido, com os saves que foram encontrados no disco.</summary>
public sealed class DetectedGame
{
    public required ManifestGame Manifest { get; init; }
    /// <summary>Null quando foi encontrado só pelos saves (scan profundo), sem instalação detetada.</summary>
    public InstalledGame? Installed { get; init; }
    public MatchMethod? Method { get; init; }
    public bool Ambiguous { get; init; }
    public required SaveScanResult Saves { get; init; }
    public bool FoundByDeepScan => Installed is null;

    public string Name => Manifest.Name;
    public ResolveContext CreateContext(KnownFolders? folders = null) => new()
    {
        Folders = folders ?? KnownFolders.FromEnvironment(),
        InstallDir = Installed?.InstallDir,
        StoreRoot = Installed?.StoreRoot,
    };
}

public sealed class LibraryScanResult
{
    /// <summary>Jogos reconhecidos com pelo menos um save no disco.</summary>
    public List<DetectedGame> WithSaves { get; } = new();
    /// <summary>Jogos reconhecidos, mas sem saves encontrados (ainda não jogados?).</summary>
    public List<DetectedGame> WithoutSaves { get; } = new();
    /// <summary>Programas detetados que não existem no manifesto.</summary>
    public List<InstalledGame> Unmatched { get; } = new();
    public int InstalledCount { get; set; }
}

public sealed class LibraryScanner
{
    private readonly ManifestDatabase _db;
    private readonly UserSettings _settings;
    private readonly GameDetectionService _detection;
    private readonly KnownFolders _folders;

    public LibraryScanner(ManifestDatabase db, UserSettings settings,
        GameDetectionService? detection = null, KnownFolders? folders = null)
    {
        _db = db;
        _settings = settings;
        _detection = detection ?? GameDetectionService.CreateDefault(settings);
        _folders = folders ?? KnownFolders.FromEnvironment();
    }

    public LibraryScanResult Scan(bool deep = false, IProgress<string>? progress = null)
    {
        var result = new LibraryScanResult();

        progress?.Report("A procurar jogos instalados…");
        var installed = _detection.DetectAll();
        result.InstalledCount = installed.Count;

        var matcher = new GameMatcher(_db, _settings);
        var found = new ConcurrentBag<DetectedGame>();
        var noSaves = new ConcurrentBag<DetectedGame>();
        var unmatched = new ConcurrentBag<InstalledGame>();
        var matchedNames = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        progress?.Report($"A analisar {installed.Count} programas…");
        Parallel.ForEach(installed, new ParallelOptions { MaxDegreeOfParallelism = 4 }, game =>
        {
            var match = matcher.Match(game);
            if (match is null) { unmatched.Add(game); return; }

            var tracked = _settings.TrackedGames.GetValueOrDefault(match.Game.Name);
            var options = new ScanOptions
            {
                IncludeConfigOnly = _settings.IncludeConfigOnlyFiles,
                ExcludeGlobs = tracked?.Exclude ?? new List<string>(),
            };
            var ctx = new ResolveContext { Folders = _folders, InstallDir = game.InstallDir, StoreRoot = game.StoreRoot };
            var saves = SaveScanner.Scan(match.Game, ctx, options);

            var detected = new DetectedGame
            {
                Manifest = match.Game,
                Installed = game,
                Method = match.Method,
                Ambiguous = match.Ambiguous,
                Saves = saves,
            };

            matchedNames.TryAdd(match.Game.Name, 0);
            (saves.HasSaves ? found : noSaves).Add(detected);
        });

        // Se o mesmo jogo do manifesto foi ligado a várias instalações, mantém a que tem mais saves (e, a igualdade, a origem mais fiável).
        foreach (var g in Dedupe(found)) result.WithSaves.Add(g);
        foreach (var g in Dedupe(noSaves).Where(g => !result.WithSaves.Any(w => w.Name == g.Name)))
            result.WithoutSaves.Add(g);
        result.Unmatched.AddRange(unmatched.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase));

        if (deep)
        {
            progress?.Report("Scan profundo: a procurar saves de jogos conhecidos em Documentos/AppData…");
            var already = new HashSet<string>(result.WithSaves.Concat(result.WithoutSaves).Select(g => g.Name),
                StringComparer.OrdinalIgnoreCase);
            var deepFound = new ConcurrentBag<DetectedGame>();

            Parallel.ForEach(_db.Games, new ParallelOptions { MaxDegreeOfParallelism = 4 }, g =>
            {
                if (already.Contains(g.Name)) return;
                // Sem pasta de instalação: só regras absolutas (Documentos, AppData, ...) se aplicam.
                var ctx = new ResolveContext { Folders = _folders };
                var saves = SaveScanner.Scan(g, ctx, new ScanOptions { IncludeConfigOnly = _settings.IncludeConfigOnlyFiles });
                if (saves.HasSaves)
                    deepFound.Add(new DetectedGame { Manifest = g, Saves = saves });
            });

            result.WithSaves.AddRange(deepFound);
        }

        result.WithSaves.Sort((a, b) =>
            Nullable.Compare(b.Saves.NewestWriteUtc, a.Saves.NewestWriteUtc));
        result.WithoutSaves.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static IEnumerable<DetectedGame> Dedupe(IEnumerable<DetectedGame> games) =>
        games.GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
             .Select(grp => grp
                 .OrderByDescending(g => g.Saves.Files.Count + g.Saves.RegistryKeys.Count)
                 // Empate: fica a instalação de origem mais fiável (Steam/GOG/Epic antes de "Registo"/"Pasta").
                 .ThenByDescending(g => g.Installed?.Priority ?? 0)
                 .First());
}
