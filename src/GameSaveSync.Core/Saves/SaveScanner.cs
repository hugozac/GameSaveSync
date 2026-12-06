using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;

namespace GameSaveSync.Core.Saves;

public sealed class ScanOptions
{
    /// <summary>Incluir ficheiros marcados só como "config" (por defeito não: são as definições gráficas, etc.).</summary>
    public bool IncludeConfigOnly { get; init; }
    /// <summary>Padrões glob a excluir (relativos à pasta base do placeholder).</summary>
    public IReadOnlyList<string> ExcludeGlobs { get; init; } = Array.Empty<string>();
}

public sealed class SaveFileInfo
{
    /// <summary>Placeholder inicial (sem &lt;&gt;), ex.: "winDocuments" ou "base".</summary>
    public required string Placeholder { get; init; }
    /// <summary>Caminho relativo à pasta do placeholder, com "/".</summary>
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    public long Size { get; init; }
    public DateTime LastWriteUtc { get; init; }
}

public sealed class SaveScanResult
{
    public List<SaveFileInfo> Files { get; } = new();
    public List<string> RegistryKeys { get; } = new();

    public long TotalBytes => Files.Sum(f => f.Size);
    public DateTime? NewestWriteUtc => Files.Count == 0 ? null : Files.Max(f => f.LastWriteUtc);
    public bool HasSaves => Files.Count > 0 || RegistryKeys.Count > 0;
}

/// <summary>Procura no disco os ficheiros de save de um jogo, segundo as regras do manifesto.</summary>
public static class SaveScanner
{
    private static readonly HashSet<string> IgnoredNames =
        new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "thumbs.db", ".ds_store" };

    public static SaveScanResult Scan(ManifestGame game, ResolveContext ctx, ScanOptions? options = null)
    {
        options ??= new ScanOptions();
        var result = new SaveScanResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rule in game.Files)
        {
            if (!(rule.Save || (options.IncludeConfigOnly && rule.Config))) continue;
            // Regra marcada "config" e "save" ao mesmo tempo: mantém-se (não dá para separar).
            if (!ctx.TryExpand(rule.Path, out var expanded)) continue;
            if (!Directory.Exists(expanded.BaseDir)) continue; // atalho rápido: nada a procurar

            foreach (var match in GlobExpander.Expand(expanded.FullPattern))
            {
                if (Directory.Exists(match))
                {
                    foreach (var file in EnumerateFilesSafe(match))
                        TryAdd(file, expanded, options, seen, result);
                }
                else if (File.Exists(match))
                {
                    TryAdd(match, expanded, options, seen, result);
                }
            }
        }

        foreach (var rule in game.Registry)
        {
            if (!(rule.Save || (options.IncludeConfigOnly && rule.Config))) continue;
            if (RegistrySnapshot.Exists(rule.Key))
                result.RegistryKeys.Add(rule.Key.Replace('\\', '/'));
        }

        return result;
    }

    private static IEnumerable<string> EnumerateFilesSafe(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Device,
                MaxRecursionDepth = 20,
            }).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static void TryAdd(string file, ExpandedPath expanded, ScanOptions options,
        HashSet<string> seen, SaveScanResult result)
    {
        if (IgnoredNames.Contains(Path.GetFileName(file))) return;
        if (!seen.Add(file)) return;

        string rel;
        try { rel = Path.GetRelativePath(expanded.BaseDir, file).Replace('\\', '/'); }
        catch (ArgumentException) { return; }

        // Fora da pasta base (".."): não é suposto acontecer; por segurança ignora.
        if (rel.StartsWith("../", StringComparison.Ordinal) || rel == ".." || Path.IsPathRooted(rel)) return;

        foreach (var ex in options.ExcludeGlobs)
            if (GlobPattern.IsMatch(ex, rel)) return;

        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        result.Files.Add(new SaveFileInfo
        {
            Placeholder = expanded.Placeholder,
            RelativePath = rel,
            FullPath = file,
            Size = info.Length,
            LastWriteUtc = info.LastWriteTimeUtc,
        });
    }
}
