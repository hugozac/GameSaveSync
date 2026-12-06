using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace GameSaveSync.Core.Detection;

/// <summary>
/// Lê as entradas "Adicionar/Remover programas" do Windows. É aqui que os instaladores
/// (incluindo repacks como os da FitGirl) se registam, normalmente com a pasta de instalação.
/// </summary>
public sealed partial class RegistryUninstallDetector : IGameDetector
{
    public string Name => "Registo";

    [GeneratedRegex(@"^Steam App (\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex SteamKeyRegex();

    private static readonly string[] BadDirSegments =
    {
        "\\windows\\", "\\common files\\", "\\package cache\\", "\\windowsapps\\",
    };

    public IEnumerable<InstalledGame> Detect()
    {
        if (!OperatingSystem.IsWindows()) return Array.Empty<InstalledGame>();
        return DetectWindows();
    }

    [SupportedOSPlatform("windows")]
    private static List<InstalledGame> DetectWindows()
    {
        var results = new List<InstalledGame>();
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        const string uninstall32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

        ReadHive(Registry.LocalMachine, uninstall, results);
        ReadHive(Registry.LocalMachine, uninstall32, results);
        ReadHive(Registry.CurrentUser, uninstall, results);
        return results;
    }

    [SupportedOSPlatform("windows")]
    private static void ReadHive(RegistryKey hive, string path, List<InstalledGame> results)
    {
        using var root = hive.OpenSubKey(path);
        if (root is null) return;

        foreach (var subName in root.GetSubKeyNames())
        {
            try
            {
                using var k = root.OpenSubKey(subName);
                if (k is null) continue;

                var displayName = (k.GetValue("DisplayName") as string)?.Trim();
                if (string.IsNullOrEmpty(displayName)) continue;
                if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                if (!string.IsNullOrEmpty(k.GetValue("ParentKeyName") as string)) continue;

                var release = k.GetValue("ReleaseType") as string;
                if (release is "Update" or "Hotfix" or "Security Update") continue;

                var dir = FindInstallDir(k);
                if (dir is null) continue;

                long? steamId = null;
                var m = SteamKeyRegex().Match(subName);
                if (m.Success) steamId = long.Parse(m.Groups[1].Value);

                results.Add(new InstalledGame(displayName, dir, "Registo") { SteamAppId = steamId });
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException
                                           or IOException or ArgumentException)
            {
                // Chave ilegível: ignora.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? FindInstallDir(RegistryKey k)
    {
        var candidates = new[]
        {
            k.GetValue("InstallLocation") as string,
            DirFromExePath(k.GetValue("DisplayIcon") as string),
            DirFromExePath(k.GetValue("UninstallString") as string),
        };

        foreach (var c in candidates)
        {
            var dir = c?.Trim().Trim('"').TrimEnd('\\', '/');
            if (string.IsNullOrEmpty(dir)) continue;
            if (IsAcceptableInstallDir(dir)) return dir;
        }
        return null;
    }

    /// <summary>Extrai a pasta de um valor tipo "C:\Games\X\unins000.exe" ou "\"C:\X\game.exe\",0".</summary>
    internal static string? DirFromExePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();

        string exe;
        if (v.StartsWith('"'))
        {
            var end = v.IndexOf('"', 1);
            if (end < 0) return null;
            exe = v[1..end];
        }
        else
        {
            var idx = v.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            exe = idx >= 0 ? v[..(idx + 4)] : v;
            var comma = exe.LastIndexOf(',');
            if (comma > 2) exe = exe[..comma];
        }

        try { return Path.GetDirectoryName(exe); }
        catch (ArgumentException) { return null; }
    }

    internal static bool IsAcceptableInstallDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            var full = Path.GetFullPath(dir).TrimEnd('\\', '/') + "\\";
            var lower = full.ToLowerInvariant();

            if (Path.GetPathRoot(full)?.Length >= full.Length - 0) return false; // raiz do disco
            if (BadDirSegments.Any(lower.Contains)) return false;

            // A própria pasta "Program Files" não é uma pasta de jogo.
            var name = Path.GetFileName(full.TrimEnd('\\'));
            if (name.Equals("Program Files", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Program Files (x86)", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}

/// <summary>
/// Trata cada subpasta de certas pastas (ex.: D:\Games) como um jogo. Útil para jogos "portáteis"
/// sem entrada no registo.
/// </summary>
public sealed class FolderScanDetector : IGameDetector
{
    private readonly IReadOnlyList<string> _roots;

    public FolderScanDetector(IEnumerable<string> roots) => _roots = roots.ToList();

    public string Name => "Pasta";

    public static IEnumerable<string> DefaultRoots()
    {
        string[] names = { "Games", "Jogos", "Repacks" };
        foreach (var drive in DriveInfo.GetDrives())
        {
            bool ready;
            try { ready = drive.IsReady && drive.DriveType == DriveType.Fixed; }
            catch (IOException) { ready = false; }
            if (!ready) continue;

            foreach (var n in names)
            {
                var path = Path.Combine(drive.RootDirectory.FullName, n);
                if (Directory.Exists(path)) yield return path;
            }
        }
    }

    public IEnumerable<InstalledGame> Detect()
    {
        foreach (var root in _roots)
        {
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(root).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var dir in subDirs)
                yield return new InstalledGame(Path.GetFileName(dir), dir, "Pasta");
        }
    }
}
