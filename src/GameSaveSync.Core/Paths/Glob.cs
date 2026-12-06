using System.Text;
using System.Text.RegularExpressions;

namespace GameSaveSync.Core.Paths;

/// <summary>Converte padrões glob (* ? **) em expressões regulares.</summary>
public static class GlobPattern
{
    public static bool HasWildcard(string s) => s.IndexOfAny(new[] { '*', '?' }) >= 0;

    /// <summary>Regex para um segmento único (sem separadores).</summary>
    public static Regex SegmentRegex(string segment)
    {
        var sb = new StringBuilder("^");
        foreach (var c in segment)
        {
            sb.Append(c switch
            {
                '*' => "[^/\\\\]*",
                '?' => "[^/\\\\]",
                _ => Regex.Escape(c.ToString()),
            });
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Verifica se um caminho relativo (com "/") corresponde a um padrão de exclusão.
    /// Padrões sem "/" aplicam-se apenas ao nome do ficheiro (ex.: "*.log").
    /// </summary>
    public static bool IsMatch(string pattern, string relativePath)
    {
        var p = pattern.Replace('\\', '/').Trim();
        var path = relativePath.Replace('\\', '/');
        if (p.Length == 0) return false;

        if (!p.Contains('/'))
            return SegmentRegex(p).IsMatch(path[(path.LastIndexOf('/') + 1)..]);

        var sb = new StringBuilder("^");
        for (var i = 0; i < p.Length; i++)
        {
            var c = p[i];
            if (c == '*' && i + 1 < p.Length && p[i + 1] == '*')
            {
                sb.Append(".*");
                i++;
                if (i + 1 < p.Length && p[i + 1] == '/') i++; // "**/" também casa com zero pastas
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return Regex.IsMatch(path, sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>Expande um caminho com wildcards para os ficheiros/pastas que realmente existem.</summary>
public static class GlobExpander
{
    private static readonly EnumerationOptions TopLevel = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Device,
        RecurseSubdirectories = false,
    };

    private static readonly EnumerationOptions Recursive = new()
    {
        IgnoreInaccessible = true,
        // Não ignoramos reparse points: ficheiros do OneDrive "só online" são reparse points.
        AttributesToSkip = FileAttributes.Device,
        RecurseSubdirectories = true,
        MaxRecursionDepth = 20,
    };

    public static IEnumerable<string> Expand(string pattern)
    {
        var normalized = pattern.Replace('/', Path.DirectorySeparatorChar)
                                .Replace('\\', Path.DirectorySeparatorChar);

        var root = Path.GetPathRoot(normalized) ?? "";
        var remainder = normalized[root.Length..];
        var segments = remainder.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        // Sem wildcards: verificação direta (o caso mais comum e mais rápido).
        if (!GlobPattern.HasWildcard(normalized))
        {
            if (File.Exists(normalized) || Directory.Exists(normalized))
                return new[] { normalized };
            return Array.Empty<string>();
        }

        IEnumerable<string> current = new[] { root.Length > 0 ? root : "." };
        for (var i = 0; i < segments.Length; i++)
        {
            var seg = segments[i];
            var last = i == segments.Length - 1;
            current = Step(current, seg, last).ToList(); // materializa para evitar reavaliações
            if (!current.Any()) return Array.Empty<string>();
        }

        return current.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> Step(IEnumerable<string> parents, string segment, bool last)
    {
        foreach (var parent in parents)
        {
            if (segment == "**")
            {
                yield return parent;
                if (!last)
                {
                    foreach (var d in SafeEnumerate(parent, "*", Recursive, dirsOnly: true))
                        yield return d;
                }
                continue;
            }

            if (!GlobPattern.HasWildcard(segment))
            {
                var p = Path.Combine(parent, segment);
                if (last ? (File.Exists(p) || Directory.Exists(p)) : Directory.Exists(p))
                    yield return p;
                continue;
            }

            var rx = GlobPattern.SegmentRegex(segment);
            foreach (var entry in SafeEnumerate(parent, "*", TopLevel, dirsOnly: !last))
            {
                if (rx.IsMatch(Path.GetFileName(entry)))
                    yield return entry;
            }
        }
    }

    private static IEnumerable<string> SafeEnumerate(string dir, string filter, EnumerationOptions opts, bool dirsOnly)
    {
        List<string> entries;
        try
        {
            entries = (dirsOnly
                ? Directory.EnumerateDirectories(dir, filter, opts)
                : Directory.EnumerateFileSystemEntries(dir, filter, opts)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            entries = new List<string>();
        }

        foreach (var e in entries) yield return e;
    }
}
