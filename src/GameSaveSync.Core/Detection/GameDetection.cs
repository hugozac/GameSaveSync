using GameSaveSync.Core.Config;

namespace GameSaveSync.Core.Detection;

/// <summary>Um jogo encontrado instalado neste PC.</summary>
public sealed record InstalledGame(string Name, string? InstallDir, string Source)
{
    public long? SteamAppId { get; init; }
    public long? GogId { get; init; }
    /// <summary>Raiz da loja (ex.: pasta do Steam). Usada pelo placeholder &lt;root&gt;.</summary>
    public string? StoreRoot { get; init; }

    /// <summary>Prioridade ao juntar duplicados (maior = mais fiável).</summary>
    internal int Priority => Source switch
    {
        "Steam" => 5,
        "GOG" => 4,
        "Epic" => 3,
        "Registo" => 2,
        _ => 1,
    };
}

public interface IGameDetector
{
    string Name { get; }
    IEnumerable<InstalledGame> Detect();
}

/// <summary>Corre todos os detetores e junta os resultados (sem duplicados).</summary>
public sealed class GameDetectionService
{
    private readonly IReadOnlyList<IGameDetector> _detectors;

    public GameDetectionService(IEnumerable<IGameDetector> detectors) =>
        _detectors = detectors.ToList();

    /// <summary>Conjunto de detetores usado por defeito.</summary>
    public static GameDetectionService CreateDefault(UserSettings settings)
    {
        var folders = FolderScanDetector.DefaultRoots().Concat(settings.ExtraGameFolders);
        return new GameDetectionService(new IGameDetector[]
        {
            new SteamDetector(),
            new GogDetector(),
            new EpicDetector(),
            new RegistryUninstallDetector(),
            new FolderScanDetector(folders),
        });
    }

    public List<InstalledGame> DetectAll()
    {
        var all = new List<InstalledGame>();
        foreach (var d in _detectors)
        {
            try { all.AddRange(d.Detect()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or System.Security.SecurityException or InvalidOperationException)
            {
                // Um detetor com problemas não deve impedir os outros.
            }
        }
        return Merge(all);
    }

    internal static List<InstalledGame> Merge(IEnumerable<InstalledGame> games)
    {
        var groups = new Dictionary<string, InstalledGame>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in games)
        {
            var key = g.InstallDir is { Length: > 0 }
                ? "dir:" + PathKey(g.InstallDir)
                : "name:" + g.Name.Trim();

            if (!groups.TryGetValue(key, out var existing))
            {
                groups[key] = g;
                continue;
            }

            var best = g.Priority > existing.Priority ? g : existing;
            var other = ReferenceEquals(best, g) ? existing : g;
            groups[key] = best with
            {
                SteamAppId = best.SteamAppId ?? other.SteamAppId,
                GogId = best.GogId ?? other.GogId,
                StoreRoot = best.StoreRoot ?? other.StoreRoot,
                InstallDir = best.InstallDir ?? other.InstallDir,
            };
        }

        return groups.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static string PathKey(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        { return path.TrimEnd('\\', '/'); }
    }
}
