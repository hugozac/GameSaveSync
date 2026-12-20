using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameSaveSync.Core.Detection;

/// <summary>Jogos instalados via Steam (lê libraryfolders.vdf e os appmanifest_*.acf).</summary>
public sealed partial class SteamDetector : IGameDetector
{
    public string Name => "Steam";

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryPathRegex();

    [GeneratedRegex("\"appid\"\\s+\"(\\d+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AppIdRegex();

    [GeneratedRegex("\"name\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex NameRegex();

    [GeneratedRegex("\"installdir\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex InstallDirRegex();

    public IEnumerable<InstalledGame> Detect()
    {
        var steamRoot = FindSteamRoot();
        if (steamRoot is null) yield break;

        foreach (var library in GetLibraries(steamRoot))
        {
            var steamapps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(steamapps)) continue;

            foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
            {
                InstalledGame? game = null;
                try { game = ParseAcf(acf, steamapps, steamRoot); }
                catch (IOException) { }
                if (game is not null) yield return game;
            }
        }
    }

    public static string? FindSteamRoot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return FindSteamRootWindows();
    }

    [SupportedOSPlatform("windows")]
    private static string? FindSteamRootWindows()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            if (k?.GetValue("SteamPath") is string p && Directory.Exists(p))
                return Path.GetFullPath(p);

        foreach (var sub in new[] { @"SOFTWARE\WOW6432Node\Valve\Steam", @"SOFTWARE\Valve\Steam" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(sub);
            if (k?.GetValue("InstallPath") is string p && Directory.Exists(p))
                return Path.GetFullPath(p);
        }
        return null;
    }

    private static IEnumerable<string> GetLibraries(string steamRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamRoot };
        yield return steamRoot;

        var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdf)) yield break;

        string? text = null;
        try { text = File.ReadAllText(vdf); }
        catch (IOException) { }
        if (text is null) yield break;

        foreach (Match m in LibraryPathRegex().Matches(text))
        {
            var path = m.Groups[1].Value.Replace(@"\\", @"\");
            if (Directory.Exists(path) && seen.Add(path))
                yield return path;
        }
    }

    internal static InstalledGame? ParseAcf(string acfPath, string steamapps, string steamRoot)
    {
        var text = File.ReadAllText(acfPath);
        var appId = AppIdRegex().Match(text);
        var name = NameRegex().Match(text);
        var dir = InstallDirRegex().Match(text);
        if (!appId.Success || !name.Success || !dir.Success) return null;

        var gameName = name.Groups[1].Value;
        // Ferramentas/redistribuíveis do Steam não são jogos.
        if (gameName.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase) ||
            gameName.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
            gameName.StartsWith("Proton", StringComparison.OrdinalIgnoreCase))
            return null;

        var installDir = Path.Combine(steamapps, "common", dir.Groups[1].Value);
        if (!Directory.Exists(installDir)) return null;

        return new InstalledGame(gameName, installDir, "Steam")
        {
            SteamAppId = long.Parse(appId.Groups[1].Value),
            StoreRoot = steamRoot,
        };
    }
}

/// <summary>Jogos do GOG Galaxy / instaladores GOG (registo do Windows).</summary>
public sealed class GogDetector : IGameDetector
{
    public string Name => "GOG";

    public IEnumerable<InstalledGame> Detect()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<InstalledGame>();
        return DetectWindows();
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<InstalledGame> DetectWindows()
    {
        var results = new List<InstalledGame>();
        using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games")
                         ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\GOG.com\Games");
        if (root is null) return results;

        foreach (var id in root.GetSubKeyNames())
        {
            using var k = root.OpenSubKey(id);
            var name = k?.GetValue("gameName") as string;
            var path = k?.GetValue("path") as string;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                continue;

            long? gogId = long.TryParse(k?.GetValue("gameID")?.ToString() ?? id, out var parsed) ? parsed : null;
            results.Add(new InstalledGame(name!, path, "GOG") { GogId = gogId });
        }
        return results;
    }
}

/// <summary>
/// Jogos da Epic Games Store. Procura em duas fontes do launcher:
///  • os manifestos .item (um por jogo instalado), com o nome e a pasta;
///  • o LauncherInstalled.dat (lista de instalações), para apanhar o que faltar nos manifestos.
/// </summary>
public sealed class EpicDetector : IGameDetector
{
    private readonly IReadOnlyList<string>? _manifestDirs;
    private readonly string? _launcherInstalledFile;

    public EpicDetector() { }

    /// <summary>Para testes: indica onde estão os ficheiros.</summary>
    internal EpicDetector(IEnumerable<string> manifestDirs, string? launcherInstalledFile)
    {
        _manifestDirs = manifestDirs.ToList();
        _launcherInstalledFile = launcherInstalledFile;
    }

    public string Name => "Epic";

    public IEnumerable<InstalledGame> Detect()
    {
        var found = new List<InstalledGame>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in _manifestDirs ?? DefaultManifestDirs())
        {
            if (!Directory.Exists(dir)) continue;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.item").ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                var game = ReadManifest(file);
                if (game?.InstallDir is { } d && seen.Add(Key(d))) found.Add(game);
            }
        }

        // Alternativa: a lista de instalações do launcher (só tem a pasta, por isso o nome é o da pasta).
        var installed = _launcherInstalledFile ?? DefaultLauncherInstalledFile();
        foreach (var loc in ReadLauncherInstalled(installed))
            if (seen.Add(Key(loc)))
                found.Add(new InstalledGame(Path.GetFileName(loc), loc, "Epic"));

        return found;
    }

    private static IEnumerable<string> DefaultManifestDirs()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");

        // Se o Windows estiver instalado de forma pouco habitual, o launcher diz onde guarda os dados.
        if (OperatingSystem.IsWindows() && AppDataPathFromRegistry() is { } data)
            yield return Path.Combine(data, "Manifests");
    }

    [SupportedOSPlatform("windows")]
    private static string? AppDataPathFromRegistryWindows()
    {
        foreach (var sub in new[] { @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher", @"SOFTWARE\Epic Games\EpicGamesLauncher" })
        {
            using var k = Registry.LocalMachine.OpenSubKey(sub);
            if (k?.GetValue("AppDataPath") is string p && p.Length > 0) return p;
        }
        return null;
    }

    private static string? AppDataPathFromRegistry()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return AppDataPathFromRegistryWindows(); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return null; }
    }

    private static string DefaultLauncherInstalledFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");

    private static InstalledGame? ReadManifest(string file)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;

            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            // Extras (DLC) partilham a pasta do jogo principal: o jogo é o que tem AppName = MainGameAppName.
            var appName = Text("AppName");
            var main = Text("MainGameAppName");
            if (appName is not null && main is not null && !appName.Equals(main, StringComparison.OrdinalIgnoreCase)) return null;

            if (root.TryGetProperty("bIsIncompleteInstall", out var incomplete) && incomplete.ValueKind == JsonValueKind.True) return null;

            var name = Text("DisplayName");
            var loc = Text("InstallLocation");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(loc)) return null;

            var dir = Normalize(loc!);
            return dir is not null && Directory.Exists(dir) ? new InstalledGame(name!, dir, "Epic") : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadLauncherInstalled(string file)
    {
        var result = new List<string>();
        if (!File.Exists(file)) return result;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("InstallationList", out var list) || list.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("InstallLocation", out var l) || l.ValueKind != JsonValueKind.String) continue;

                var dir = Normalize(l.GetString() ?? "");
                if (dir is not null && Directory.Exists(dir)) result.Add(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }

        return result;
    }

    /// <summary>A Epic guarda caminhos com "/" ou "\\": normaliza para o formato do sistema, sem separador final.</summary>
    private static string? Normalize(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static string Key(string path) => Normalize(path) ?? path;
}
