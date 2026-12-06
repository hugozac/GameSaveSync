using GameSaveSync.Core.Config;
using GameSaveSync.Core.Detection;
using GameSaveSync.Core.Manifest;

namespace GameSaveSync.Core.Matching;

public enum MatchMethod
{
    Manual,
    SteamId,
    GogId,
    Name,
    InstallFolder,
    LooseName,
    FolderName,
}

public sealed record MatchResult(ManifestGame Game, MatchMethod Method, bool Ambiguous = false);

/// <summary>Liga um jogo detetado no PC a uma entrada do manifesto.</summary>
public sealed class GameMatcher
{
    private readonly ManifestDatabase _db;
    private readonly UserSettings _settings;

    public GameMatcher(ManifestDatabase db, UserSettings settings)
    {
        _db = db;
        _settings = settings;
    }

    /// <summary>Chave usada para guardar mapeamentos manuais de um jogo detetado.</summary>
    public static string MappingKey(string detectedName) => NameNormalizer.Strict(detectedName);

    public MatchResult? Match(InstalledGame game)
    {
        // 1. Mapeamento manual do utilizador.
        if (_settings.ManualMappings.TryGetValue(MappingKey(game.Name), out var manualName) &&
            _db.FindByName(manualName) is { } manual)
            return new MatchResult(manual, MatchMethod.Manual);

        // 2. Identificadores das lojas (os mais fiáveis).
        if (game.SteamAppId is { } steam && _db.FindBySteamId(steam) is { } bySteam)
            return new MatchResult(bySteam, MatchMethod.SteamId);

        if (game.GogId is { } gog && _db.FindByGogId(gog) is { } byGog)
            return new MatchResult(byGog, MatchMethod.GogId);

        // 3. Nome (forma estrita).
        var strict = NameNormalizer.Strict(game.Name);
        var byName = _db.FindByStrictName(strict);
        if (byName.Count > 0)
            return new MatchResult(byName[0], MatchMethod.Name, byName.Count > 1);

        // 4. Nome da pasta de instalação igual a um installDir do manifesto (só se for inequívoco).
        var folder = game.InstallDir is null ? null : Path.GetFileName(game.InstallDir.TrimEnd('\\', '/'));
        if (!string.IsNullOrEmpty(folder) && folder.Length >= 4)
        {
            var byDir = _db.FindByInstallDir(folder);
            if (byDir.Count == 1)
                return new MatchResult(byDir[0], MatchMethod.InstallFolder);
        }

        // 5. Nome (forma larga: sem edições, sem "The").
        var loose = NameNormalizer.Loose(game.Name);
        var byLoose = _db.FindByLooseName(loose);
        if (loose.Length >= 3 && byLoose.Count > 0)
            return new MatchResult(byLoose[0], MatchMethod.LooseName, byLoose.Count > 1);

        // 6. Nome da pasta como se fosse o nome do jogo (útil em repacks com nomes de pasta limpos).
        if (!string.IsNullOrEmpty(folder))
        {
            var byFolderName = _db.FindByStrictName(NameNormalizer.Strict(folder));
            if (byFolderName.Count > 0)
                return new MatchResult(byFolderName[0], MatchMethod.FolderName, byFolderName.Count > 1);

            var looseFolder = NameNormalizer.Loose(folder);
            var byLooseFolder = _db.FindByLooseName(looseFolder);
            if (looseFolder.Length >= 3 && byLooseFolder.Count > 0)
                return new MatchResult(byLooseFolder[0], MatchMethod.FolderName, byLooseFolder.Count > 1);
        }

        return null;
    }
}
