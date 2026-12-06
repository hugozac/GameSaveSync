using System.Text.RegularExpressions;

namespace GameSaveSync.Core.Paths;

/// <summary>Pastas especiais do Windows usadas pelos placeholders do manifesto.</summary>
public sealed class KnownFolders
{
    public required string Home { get; init; }
    public required string AppData { get; init; }
    public required string LocalAppData { get; init; }
    public required string LocalAppDataLow { get; init; }
    public required string Documents { get; init; }
    public required string Public { get; init; }
    public required string ProgramData { get; init; }
    public required string WinDir { get; init; }
    public required string UserName { get; init; }

    public static KnownFolders FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Em casos raros (contas especiais, ambientes de teste) o sistema devolve vazio: usa locais por defeito.
        static string Or(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

        return new KnownFolders
        {
            Home = home,
            AppData = Or(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Path.Combine(home, "AppData", "Roaming")),
            LocalAppData = Or(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Path.Combine(home, "AppData", "Local")),
            LocalAppDataLow = Path.Combine(home, "AppData", "LocalLow"),
            // Já respeita o redirecionamento de "Documentos" para o OneDrive.
            Documents = Or(Environment.GetFolderPath(Environment.SpecialFolder.Personal),
                Path.Combine(home, "Documents")),
            Public = Environment.GetEnvironmentVariable("PUBLIC")
                     ?? Path.Combine(Path.GetDirectoryName(home) ?? home, "Public"),
            ProgramData = Or(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Path.Combine(Path.GetPathRoot(home) ?? "", "ProgramData")),
            WinDir = Environment.GetEnvironmentVariable("WINDIR") ?? "",
            UserName = Environment.UserName,
        };
    }
}

/// <summary>Caminho de manifesto já expandido: placeholder inicial + pasta base + padrão relativo.</summary>
public sealed record ExpandedPath(string Placeholder, string BaseDir, string RelativePattern)
{
    /// <summary>Padrão completo (pode conter * ? **), com separadores da plataforma.</summary>
    public string FullPattern => RelativePattern.Length == 0
        ? BaseDir
        : Path.Combine(BaseDir, RelativePattern.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>
/// Sabe resolver placeholders do manifesto (&lt;winDocuments&gt;, &lt;base&gt;, ...) para esta máquina.
/// </summary>
public sealed partial class ResolveContext
{
    public KnownFolders Folders { get; init; } = KnownFolders.FromEnvironment();
    public string? InstallDir { get; init; }
    public string? StoreRoot { get; init; }

    [GeneratedRegex(@"^<([A-Za-z0-9]+)>")]
    private static partial Regex LeadingPlaceholder();

    [GeneratedRegex(@"<([A-Za-z0-9]+)>")]
    private static partial Regex AnyPlaceholder();

    private string? GameFolderName =>
        InstallDir is null ? null : Path.GetFileName(InstallDir.TrimEnd('\\', '/'));

    /// <summary>Pasta a que um placeholder inicial corresponde nesta máquina (ou null).</summary>
    public string? ResolvePlaceholderDir(string name) => name switch
    {
        "home" => Folders.Home,
        "winAppData" => Folders.AppData,
        "winLocalAppData" => Folders.LocalAppData,
        "winLocalAppDataLow" => Folders.LocalAppDataLow,
        "winDocuments" => Folders.Documents,
        "winPublic" => Folders.Public,
        "winProgramData" => Folders.ProgramData,
        "winDir" => string.IsNullOrEmpty(Folders.WinDir) ? null : Folders.WinDir,
        "base" => InstallDir,
        "root" => StoreRoot ?? (InstallDir is null ? null : Path.GetDirectoryName(InstallDir.TrimEnd('\\', '/'))),
        _ => null,
    };

    /// <summary>Expande um caminho do manifesto. Devolve false se não for aplicável a esta máquina.</summary>
    public bool TryExpand(string template, out ExpandedPath result)
    {
        result = null!;
        var t = template.Replace('\\', '/');

        var lead = LeadingPlaceholder().Match(t);
        if (!lead.Success) return false;

        var placeholder = lead.Groups[1].Value;
        var baseDir = ResolvePlaceholderDir(placeholder);
        if (string.IsNullOrEmpty(baseDir)) return false;

        var rest = t[lead.Length..].TrimStart('/');
        var failed = false;

        rest = AnyPlaceholder().Replace(rest, m =>
        {
            switch (m.Groups[1].Value)
            {
                case "storeUserId": return "*";
                case "osUserName": return Folders.UserName;
                case "game":
                    if (GameFolderName is { Length: > 0 } g) return g;
                    failed = true; return "";
                default:
                    failed = true; return "";
            }
        });

        if (failed) return false;

        result = new ExpandedPath(placeholder, baseDir, rest.TrimEnd('/'));
        return true;
    }
}
