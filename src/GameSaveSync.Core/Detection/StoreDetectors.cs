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

/// <summary>Jogos da Epic Games Store (manifestos .item do launcher).</summary>
public sealed class EpicDetector : IGameDetector
{
    public string Name => "Epic";

    public IEnumerable<InstalledGame> Detect()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var dir = Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) yield break;

        foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
        {
            InstalledGame? game = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var root = doc.RootElement;
                var name = root.TryGetProperty("DisplayName", out var n) ? n.GetString() : null;
                var loc = root.TryGetProperty("InstallLocation", out var l) ? l.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                    game = new InstalledGame(name!, loc, "Epic");
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }

            if (game is not null) yield return game;
        }
    }
}
