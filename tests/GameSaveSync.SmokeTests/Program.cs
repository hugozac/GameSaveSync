using System.Text;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Detection;
using GameSaveSync.Core.Library;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Matching;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Saves;

// Testes de fumo sem dependências externas: correm em Windows e Linux (`dotnet run`).
// Devolvem código de saída 1 se alguma verificação falhar.

var failures = 0;
var checks = 0;

void Check(string name, bool condition, string? detail = null)
{
    checks++;
    if (condition) { Console.WriteLine($"  ok   {name}"); return; }
    failures++;
    Console.WriteLine($"  FAIL {name}{(detail is null ? "" : "  -> " + detail)}");
}

const string SampleYaml = """
---
"Test Game":
  files:
    "<winDocuments>/My Games/TestGame/saves":
      tags:
        - save
      when:
        - os: windows
    "<winDocuments>/My Games/TestGame/graphics.ini":
      tags:
        - config
    "<base>/data/profile.sav":
      tags:
        - save
    "<winAppData>/TestGame/*.dat":
      tags:
        - save
    "<xdgData>/testgame":
      tags:
        - save
      when:
        - os: linux
  installDir:
    TestGame: {}
  steam:
    id: 4242
"Old Name":
  alias: "Test Game"
"Other Game":
  files:
    "<winLocalAppData>/Other":
      tags:
        - save
  gog:
    id: 777
"Cyberpunk 2077":
  files:
    "<winLocalAppData>/CD Projekt Red/Cyberpunk 2077":
      tags:
        - save
  steam:
    id: 1091500
""";

var root = Path.Combine(Path.GetTempPath(), "gss-smoke-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);

KnownFolders MakeFolders(string machine)
{
    var home = Path.Combine(root, machine, "home");
    return new KnownFolders
    {
        Home = home,
        AppData = Path.Combine(home, "AppData", "Roaming"),
        LocalAppData = Path.Combine(home, "AppData", "Local"),
        LocalAppDataLow = Path.Combine(home, "AppData", "LocalLow"),
        Documents = Path.Combine(home, "Documents"),
        Public = Path.Combine(root, machine, "public"),
        ProgramData = Path.Combine(root, machine, "programdata"),
        WinDir = Path.Combine(root, machine, "windows"),
        UserName = "tester",
    };
}

void Write(string path, string content, DateTime? utc = null)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
    if (utc is not null) File.SetLastWriteTimeUtc(path, utc.Value);
}

try
{
    // ───────────── Normalização de nomes ─────────────
    Console.WriteLine("Normalização de nomes");
    Check("versão com 'v' removida", NameNormalizer.Strict("Hades v1.38290") == "hades");
    Check("marcas registadas removidas", NameNormalizer.Strict("Cyberpunk 2077™") == "cyberpunk2077");
    Check("etiquetas entre parênteses removidas", NameNormalizer.Strict("Cyberpunk 2077 (x64) [FitGirl Repack]") == "cyberpunk2077");
    Check("edição removida na forma larga", NameNormalizer.Loose("Cyberpunk 2077: Ultimate Edition") == "cyberpunk2077");
    Check("edição mantida na forma estrita", NameNormalizer.Strict("Age of Empires II: Definitive Edition") == "ageofempiresiidefinitiveedition");
    Check("'The' inicial removido na forma larga", NameNormalizer.Loose("The Witcher 3: Wild Hunt") == NameNormalizer.Loose("Witcher 3: Wild Hunt"));
    Check("algarismos não são confundidos com versões", NameNormalizer.Strict("Left 4 Dead 2") == "left4dead2");
    Check("acentos removidos", NameNormalizer.Strict("Pokémon Café") == "pokemoncafe");

    // ───────────── Globs ─────────────
    Console.WriteLine("Globs");
    var g = Path.Combine(root, "glob");
    Write(Path.Combine(g, "a", "x1.sav"), "1");
    Write(Path.Combine(g, "a", "x2.sav"), "2");
    Write(Path.Combine(g, "b", "deep", "y.sav"), "3");
    Write(Path.Combine(g, "b", "z.txt"), "4");

    Check("wildcard num ficheiro", GlobExpander.Expand(Path.Combine(g, "a", "*.sav")).Count() == 2);
    Check("wildcard numa pasta", GlobExpander.Expand(Path.Combine(g, "*", "z.txt")).Count() == 1);
    Check("** apanha subpastas", GlobExpander.Expand(Path.Combine(g, "**", "y.sav")).Count() == 1);
    Check("sem correspondência devolve vazio", !GlobExpander.Expand(Path.Combine(g, "nada", "*.sav")).Any());
    Check("exclusão por nome (*.log)", GlobPattern.IsMatch("*.log", "sub/debug.log"));
    Check("exclusão por caminho (Config/**)", GlobPattern.IsMatch("Config/**", "Config/gfx/video.ini"));
    Check("exclusão não apanha o que não deve", !GlobPattern.IsMatch("Config/**", "Saves/slot1.sav"));

    // ───────────── Manifesto ─────────────
    Console.WriteLine("Manifesto");
    var appPaths = new AppPaths(Path.Combine(root, "appdata"));
    ManifestCache cache;
    using (var reader = new StringReader(SampleYaml))
        cache = ManifestImporter.Import(reader, "teste");

    Check("jogos importados (alias não conta)", cache.Games.Count == 3, $"count={cache.Games.Count}");
    Check("alias guardado", cache.Aliases.TryGetValue("Old Name", out var al) && al == "Test Game");

    var testGame = cache.Games.First(x => x.Name == "Test Game");
    Check("regra do Linux filtrada", !testGame.Files.Any(f => f.Path.Contains("xdgData")));
    Check("tag config detetada", testGame.Files.Any(f => f.Path.EndsWith("graphics.ini") && f.Config && !f.Save));
    Check("steam id lido", testGame.SteamId == 4242);

    ManifestImporter.SaveCache(appPaths, cache);
    var db = ManifestDatabase.TryLoad(appPaths);
    Check("cache carrega do disco", db is not null && db.Games.Count == 3);
    db ??= new ManifestDatabase(cache);

    // ───────────── Matching ─────────────
    Console.WriteLine("Matching");
    var settings = new UserSettings();
    var matcher = new GameMatcher(db, settings);

    Check("por Steam ID", matcher.Match(new InstalledGame("qualquer", null, "Steam") { SteamAppId = 4242 })?.Method == MatchMethod.SteamId);
    Check("por GOG ID", matcher.Match(new InstalledGame("qualquer", null, "GOG") { GogId = 777 })?.Game.Name == "Other Game");
    Check("por nome com versão", matcher.Match(new InstalledGame("Test Game v1.2.3", null, "Registo"))?.Game.Name == "Test Game");
    Check("por alias", matcher.Match(new InstalledGame("Old Name", null, "Registo"))?.Game.Name == "Test Game");
    Check("por pasta de instalação", matcher.Match(new InstalledGame("Xyz Launcher", Path.Combine(root, "Games", "TestGame"), "Pasta"))?.Method == MatchMethod.InstallFolder);
    Check("por nome largo (edição)", matcher.Match(new InstalledGame("Cyberpunk 2077: Ultimate Edition", null, "Registo"))?.Game.Name == "Cyberpunk 2077");
    Check("desconhecido não corresponde", matcher.Match(new InstalledGame("Notepad++", null, "Registo")) is null);

    settings.ManualMappings[GameMatcher.MappingKey("Meu Jogo Estranho")] = "Other Game";
    Check("mapeamento manual", matcher.Match(new InstalledGame("Meu Jogo Estranho", null, "Pasta"))?.Method == MatchMethod.Manual);

    // ───────────── Scan, backup e restauro (máquina A -> máquina B) ─────────────
    Console.WriteLine("Scan, backup e restauro");
    var foldersA = MakeFolders("A");
    var installA = Path.Combine(root, "A", "Games", "TestGame");
    var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "saves", "slot1.sav"), "SLOT-1", t0);
    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "saves", "slot2.sav"), "SLOT-2", t0);
    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "saves", "sub", "x.sav"), "SUB-X", t0);
    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "saves", "debug.log"), "log", t0);
    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "graphics.ini"), "[Video]\nRes=3840x2160", t0);
    Write(Path.Combine(foldersA.AppData, "TestGame", "a.dat"), "DAT-A", t0);
    Write(Path.Combine(foldersA.AppData, "TestGame", "b.dat"), "DAT-B", t0);
    Write(Path.Combine(foldersA.AppData, "TestGame", "notes.txt"), "não é um save", t0);
    Write(Path.Combine(installA, "data", "profile.sav"), "PROFILE", t0);

    var ctxA = new ResolveContext { Folders = foldersA, InstallDir = installA };
    var scanAll = SaveScanner.Scan(testGame, ctxA);
    Check("scan encontra 7 ficheiros", scanAll.Files.Count == 7, $"found={scanAll.Files.Count}");
    Check("definições gráficas (config) NÃO entram", !scanAll.Files.Any(f => f.RelativePath.EndsWith("graphics.ini")));
    Check("ficheiros fora do padrão não entram", !scanAll.Files.Any(f => f.RelativePath.EndsWith("notes.txt")));
    Check("ficheiro dentro da pasta de instalação entra (<base>)", scanAll.Files.Any(f => f.Placeholder == "base" && f.RelativePath == "data/profile.sav"));

    var scanExcl = SaveScanner.Scan(testGame, ctxA, new ScanOptions { ExcludeGlobs = new[] { "*.log" } });
    Check("exclusão do utilizador (*.log)", scanExcl.Files.Count == 6 && !scanExcl.Files.Any(f => f.RelativePath.EndsWith(".log")));

    var scanCfg = SaveScanner.Scan(testGame, ctxA, new ScanOptions { IncludeConfigOnly = true });
    Check("opção para incluir config funciona", scanCfg.Files.Any(f => f.RelativePath.EndsWith("graphics.ini")));

    var scanNoInstall = SaveScanner.Scan(testGame, new ResolveContext { Folders = foldersA });
    Check("sem pasta de instalação, regras <base> são ignoradas", scanNoInstall.Files.Count == 6);

    var settingsA = new UserSettings { BackupRoot = Path.Combine(root, "backups"), MaxSnapshotsPerGame = 3 };
    var managerA = new SaveManager(appPaths, settingsA, machineName: "PC-FIXO");
    var tracked = new TrackedGame { Name = "Test Game", InstallDir = installA, Exclude = new List<string> { "*.log" } };

    var b1 = managerA.Backup(testGame, ctxA, tracked);
    Check("primeiro backup criado", b1.Status == BackupStatus.Created && b1.Snapshot!.Files.Count == 6, b1.Status + " " + b1.Error);
    Check("snapshot guarda placeholders, não caminhos absolutos",
        b1.Snapshot!.Files.All(f => !Path.IsPathRooted(f.RelativePath) && f.Placeholder.Length > 0));
    Check("snapshot regista a máquina de origem", b1.Snapshot.MachineName == "PC-FIXO");

    var b2 = managerA.Backup(testGame, ctxA, tracked);
    Check("sem alterações -> 'Unchanged'", b2.Status == BackupStatus.Unchanged);
    Check("continua a haver 1 snapshot", managerA.Store.List("Test Game").Count == 1);

    Write(Path.Combine(foldersA.Documents, "My Games", "TestGame", "saves", "slot1.sav"), "SLOT-1-v2", t0.AddHours(1));
    var b3 = managerA.Backup(testGame, ctxA, tracked);
    Check("save alterado -> novo snapshot", b3.Status == BackupStatus.Created);
    Check("agora há 2 snapshots", managerA.Store.List("Test Game").Count == 2);

    // Segunda máquina (ROG Ally): pastas diferentes e jogo instalado noutro sítio.
    var foldersB = MakeFolders("B");
    var installB = Path.Combine(root, "B", "D", "Jogos", "TestGame");
    Directory.CreateDirectory(installB);
    var ctxB = new ResolveContext { Folders = foldersB, InstallDir = installB };

    var settingsB = new UserSettings { BackupRoot = settingsA.BackupRoot, MaxSnapshotsPerGame = 3 };
    var managerB = new SaveManager(appPaths, settingsB, machineName: "ROG-ALLY");
    var latest = managerB.Store.GetLatest("Test Game")!;

    var r1 = managerB.Restore(testGame, latest, ctxB, tracked: null);
    Check("restauro na máquina B", r1.FilesRestored == 6 && r1.Skipped == 0, $"restored={r1.FilesRestored} skipped={r1.Skipped} {string.Join("; ", r1.Warnings)}");
    Check("conteúdo restaurado em Documentos correto",
        File.ReadAllText(Path.Combine(foldersB.Documents, "My Games", "TestGame", "saves", "slot1.sav")) == "SLOT-1-v2");
    Check("subpastas restauradas",
        File.ReadAllText(Path.Combine(foldersB.Documents, "My Games", "TestGame", "saves", "sub", "x.sav")) == "SUB-X");
    Check("ficheiro de <base> foi para a pasta de instalação da máquina B",
        File.ReadAllText(Path.Combine(installB, "data", "profile.sav")) == "PROFILE");
    Check("AppData da máquina B recebeu os .dat", File.Exists(Path.Combine(foldersB.AppData, "TestGame", "a.dat")));
    Check("definições gráficas NÃO foram copiadas", !File.Exists(Path.Combine(foldersB.Documents, "My Games", "TestGame", "graphics.ini")));
    Check("data de modificação preservada", File.GetLastWriteTimeUtc(Path.Combine(foldersB.AppData, "TestGame", "a.dat")) == t0);
    Check("sem saves locais -> sem backup de segurança", r1.SafetyBackup?.Status == BackupStatus.NothingToBackup);

    // Restaurar o snapshot antigo por cima de saves diferentes cria um backup de segurança.
    Write(Path.Combine(foldersB.AppData, "TestGame", "a.dat"), "PROGRESSO-NOVO-NA-B", t0.AddHours(5));
    var oldest = managerB.Store.List("Test Game").Last();
    var r2 = managerB.Restore(testGame, oldest, ctxB, tracked: null);
    Check("backup de segurança criado antes de restaurar", r2.SafetyBackup?.Status == BackupStatus.Created);
    Check("backup de segurança tem o progresso que ia ser perdido",
        r2.SafetyBackup?.Snapshot?.Reason == "pre-restore" && r2.SafetyBackup.Snapshot.Files.Any(f => f.RelativePath.EndsWith("a.dat")));
    Check("conteúdo antigo restaurado", File.ReadAllText(Path.Combine(foldersB.AppData, "TestGame", "a.dat")) == "DAT-A");
    Check("máximo de 3 snapshots respeitado", managerB.Store.List("Test Game").Count <= 3);

    // Sem pasta de instalação conhecida, o que depende de <base> é ignorado com aviso (não rebenta).
    var r3 = new RestoreService().Restore(managerB.Store.GetLatest("Test Game")!, new ResolveContext { Folders = MakeFolders("C") });
    Check("jogo não instalado: ignora <base> com aviso", r3.Skipped >= 1 && r3.Warnings.Any(w => w.Contains("<base>")));

    // ───────────── Segurança e utilitários ─────────────
    Console.WriteLine("Segurança e utilitários");
    Check("caminho com '..' é recusado", RestoreService.SafeCombine(foldersB.Documents, "../../etc/passwd") is null);
    Check("caminho absoluto é recusado", RestoreService.SafeCombine(foldersB.Documents, "/etc/passwd") is null);
    Check("caminho normal é aceite", RestoreService.SafeCombine(foldersB.Documents, "My Games/X/slot.sav") is not null);

    Check("nome de pasta seguro", GameSaveSync.Core.Util.FileNames.Safe("Sid Meier's Civilization VI: Gathering Storm") == "Sid Meier's Civilization VI_ Gathering Storm");
    Check("nome reservado do Windows", GameSaveSync.Core.Util.FileNames.Safe("CON") == "_CON");

    var steamapps = Path.Combine(root, "steam", "steamapps");
    Directory.CreateDirectory(Path.Combine(steamapps, "common", "Hades"));
    var acf = Path.Combine(steamapps, "appmanifest_1145360.acf");
    File.WriteAllText(acf, "\"AppState\"\n{\n\t\"appid\"\t\t\"1145360\"\n\t\"name\"\t\t\"Hades\"\n\t\"installdir\"\t\t\"Hades\"\n}\n", Encoding.UTF8);
    var steamGame = SteamDetector.ParseAcf(acf, steamapps, Path.Combine(root, "steam"));
    Check("appmanifest do Steam lido", steamGame is { Name: "Hades", SteamAppId: 1145360 });

    var merged = GameDetectionService.Merge(new[]
    {
        new InstalledGame("Hades", Path.Combine(steamapps, "common", "Hades"), "Registo"),
        new InstalledGame("Hades", Path.Combine(steamapps, "common", "Hades"), "Steam") { SteamAppId = 1145360 },
    });
    Check("duplicados juntos, ficam os IDs da loja", merged.Count == 1 && merged[0].SteamAppId == 1145360 && merged[0].Source == "Steam");

    if (OperatingSystem.IsWindows())
    {
        Check("pasta a partir de DisplayIcon", RegistryUninstallDetector.DirFromExePath("\"C:\\Games\\X\\game.exe\",0") == "C:\\Games\\X");
        Check("pasta a partir de UninstallString", RegistryUninstallDetector.DirFromExePath("C:\\Games\\X\\unins000.exe /SILENT") == "C:\\Games\\X");
    }

    // ───────────── Deteção por pasta + scan completo ─────────────
    Console.WriteLine("Scan da biblioteca");
    var gamesDir = Path.Combine(root, "A", "Games");
    Directory.CreateDirectory(Path.Combine(gamesDir, "Programa Desconhecido"));
    var detection = new GameDetectionService(new IGameDetector[] { new FolderScanDetector(new[] { gamesDir }) });
    var scanner = new LibraryScanner(db, new UserSettings(), detection, foldersA);
    var lib = scanner.Scan();
    Check("jogo com saves reconhecido pela pasta", lib.WithSaves.Any(x => x.Name == "Test Game"));
    Check("pasta desconhecida listada como não reconhecida", lib.Unmatched.Any(x => x.Name == "Programa Desconhecido"));

    // ───────────── Idioma ─────────────
    Console.WriteLine("Idioma (pt/en)");
    var placeholders = new System.Text.RegularExpressions.Regex(@"\{(\d+)\}");
    var badKeys = new List<string>();
    foreach (var (key, (ptText, enText)) in GameSaveSync.Core.Util.Loc.All)
    {
        var a = placeholders.Matches(ptText).Select(m => m.Value).OrderBy(x => x).ToList();
        var b = placeholders.Matches(enText).Select(m => m.Value).OrderBy(x => x).ToList();
        if (string.IsNullOrWhiteSpace(ptText) || string.IsNullOrWhiteSpace(enText) || !a.SequenceEqual(b)) badKeys.Add(key);
    }
    Check("todas as mensagens existem em pt e en, com os mesmos marcadores {0}, {1}…", badKeys.Count == 0, string.Join(", ", badKeys));
    var untranslated = GameSaveSync.Core.Util.Loc.All.Count(kv => kv.Value.Pt == kv.Value.En);
    Check("quase todas as mensagens estão mesmo traduzidas", untranslated <= 3, $"iguais={untranslated}");
    Check("chave desconhecida devolve a própria chave (nunca rebenta)", GameSaveSync.Core.Util.Loc.T("nao.existe") == "nao.existe");
    Check("'auto' segue a língua do sistema e valores estranhos caem no português",
        GameSaveSync.Core.Util.Loc.Effective("auto") is "pt" or "en" && GameSaveSync.Core.Util.Loc.Effective("xx") == "pt" && GameSaveSync.Core.Util.Loc.Effective("en") == "en");
    Check("definições válidas", GameSaveSync.Core.Util.Loc.IsValidSetting("pt") && GameSaveSync.Core.Util.Loc.IsValidSetting("en") &&
        GameSaveSync.Core.Util.Loc.IsValidSetting("auto") && !GameSaveSync.Core.Util.Loc.IsValidSetting("fr"));
    GameSaveSync.Core.Util.Loc.Language = "en";
    Check("mensagem em inglês com argumentos", GameSaveSync.Core.Util.Loc.T("ago.min", 5) == "5 min ago");
    GameSaveSync.Core.Util.Loc.Language = "pt";
    Check("mensagem em português com argumentos", GameSaveSync.Core.Util.Loc.T("ago.min", 5) == "há 5 min");

    // ───────────── Deteção Epic ─────────────
    Console.WriteLine("Deteção da Epic Games");
    var epicRoot = Path.Combine(root, "epic");
    var manifests = Path.Combine(epicRoot, "Manifests");
    Directory.CreateDirectory(manifests);
    var gameA = Path.Combine(epicRoot, "Games", "AlanWake2");
    var gameB = Path.Combine(epicRoot, "Games", "Control");
    var gameDlc = Path.Combine(epicRoot, "Games", "SoloDlc");
    var gameOnlyInDat = Path.Combine(epicRoot, "Games", "Hades");
    foreach (var d in new[] { gameA, gameB, gameDlc, gameOnlyInDat }) Directory.CreateDirectory(d);

    string J(string path) => path.Replace("\\", "\\\\");          // escapa "\" para JSON
    File.WriteAllText(Path.Combine(manifests, "A.item"),
        "{\"DisplayName\":\"Alan Wake 2\",\"AppName\":\"Kiwi\",\"MainGameAppName\":\"Kiwi\",\"InstallLocation\":\"" + J(gameA) + "\"}");
    // A Epic também escreve caminhos com "/" e o launcher pode deixar um separador no fim.
    File.WriteAllText(Path.Combine(manifests, "B.item"),
        "{\"DisplayName\":\"Control\",\"InstallLocation\":\"" + gameB.Replace('\\', '/') + "/\"}");
    File.WriteAllText(Path.Combine(manifests, "C.item"),     // DLC: partilha a pasta mas não é o jogo
        "{\"DisplayName\":\"Alan Wake 2 Soundtrack\",\"AppName\":\"Dlc\",\"MainGameAppName\":\"Kiwi\",\"InstallLocation\":\"" + J(gameA) + "\"}");
    File.WriteAllText(Path.Combine(manifests, "D.item"),     // instalação por acabar
        "{\"DisplayName\":\"Meio Instalado\",\"bIsIncompleteInstall\":true,\"InstallLocation\":\"" + J(gameDlc) + "\"}");
    File.WriteAllText(Path.Combine(manifests, "E.item"), "isto não é json");

    var dat = Path.Combine(epicRoot, "LauncherInstalled.dat");
    File.WriteAllText(dat, "{\"InstallationList\":[{\"InstallLocation\":\"" + J(gameOnlyInDat) + "\",\"AppName\":\"Hades\"}," +
        "{\"InstallLocation\":\"" + J(gameA) + "\",\"AppName\":\"Kiwi\"},{\"InstallLocation\":\"" + J(Path.Combine(epicRoot, "naoexiste")) + "\"}]}");

    var epic = new EpicDetector(new[] { manifests }, dat).Detect().ToList();
    Check("Epic: lê os manifestos .item", epic.Any(g => g.Name == "Alan Wake 2" && g.Source == "Epic"));
    Check("Epic: caminhos com '/' e separador final são normalizados", epic.Any(g => g.Name == "Control" && g.InstallDir == gameB));
    Check("Epic: extras (DLC) não aparecem como jogos", !epic.Any(g => g.Name.Contains("Soundtrack")));
    Check("Epic: instalações incompletas são ignoradas", !epic.Any(g => g.Name == "Meio Instalado"));
    Check("Epic: ficheiro inválido não estraga a deteção", epic.Count >= 2);
    Check("Epic: LauncherInstalled.dat apanha o que falta nos manifestos", epic.Any(g => g.InstallDir == gameOnlyInDat && g.Name == "Hades"));
    Check("Epic: sem duplicados entre manifesto e LauncherInstalled", epic.Count(g => g.InstallDir == gameA) == 1);
    Check("Epic: pastas que já não existem são ignoradas", !epic.Any(g => g.InstallDir!.EndsWith("naoexiste")));

    // O mesmo jogo encontrado por duas vias fica como Epic (e não como "repack").
    var viaRegistry = new InstalledGame("Alan Wake 2", gameA, "Registo");
    var epicMerged = GameDetectionService.Merge(new[] { viaRegistry, epic.First(g => g.InstallDir == gameA) });
    Check("Epic + Registo no mesmo sítio: fica Epic", epicMerged.Count == 1 && epicMerged[0].Source == "Epic");

    // Marcador .egstore: um jogo da Epic que só foi encontrado por registo/pasta continua a ser reconhecido como Epic.
    var egOnly = Path.Combine(epicRoot, "Games", "Marcado");
    Directory.CreateDirectory(Path.Combine(egOnly, ".egstore"));
    var plain = Path.Combine(epicRoot, "Games", "Normal");
    Directory.CreateDirectory(plain);
    var marked = GameDetectionService.ApplyMarkers(new List<InstalledGame>
    {
        new("Marcado", egOnly, "Pasta"),
        new("Normal", plain, "Registo"),
        new("Da Steam", egOnly, "Steam"),
    });
    Check("pasta com .egstore é reconhecida como Epic", marked[0].Source == "Epic");
    Check("pasta sem .egstore continua como estava", marked[1].Source == "Registo");
    Check("jogos de outras lojas não são alterados", marked[2].Source == "Steam");

    // Mesmo jogo encontrado em duas instalações com os mesmos saves: vence a origem mais fiável.
    var dupGame = new ManifestGame { Name = "Jogo Duplicado", Files = { new ManifestFileRule { Path = "<winDocuments>/Dup/saves", Save = true } } };
    var dupDb = new ManifestDatabase(new ManifestCache { Games = { dupGame } });
    var dupFolders = new KnownFolders
    {
        Home = Path.Combine(epicRoot, "home"), AppData = Path.Combine(epicRoot, "home", "AppData"), LocalAppData = Path.Combine(epicRoot, "home", "Local"),
        LocalAppDataLow = Path.Combine(epicRoot, "home", "Low"), Documents = Path.Combine(epicRoot, "home", "Documents"),
        Public = Path.Combine(epicRoot, "pub"), ProgramData = Path.Combine(epicRoot, "pd"), WinDir = "", UserName = "t",
    };
    Directory.CreateDirectory(Path.Combine(dupFolders.Documents, "Dup", "saves"));
    File.WriteAllText(Path.Combine(dupFolders.Documents, "Dup", "saves", "a.sav"), "x");
    var dupDirA = Path.Combine(epicRoot, "Games", "Dup1"); var dupDirB = Path.Combine(epicRoot, "Games", "Dup2");
    Directory.CreateDirectory(dupDirA); Directory.CreateDirectory(dupDirB);
    for (var attempt = 0; attempt < 6; attempt++)   // o resultado não pode depender da ordem de processamento
    {
        var order = attempt % 2 == 0
            ? new[] { new InstalledGame("Jogo Duplicado", dupDirA, "Registo"), new InstalledGame("Jogo Duplicado", dupDirB, "Epic") }
            : new[] { new InstalledGame("Jogo Duplicado", dupDirB, "Epic"), new InstalledGame("Jogo Duplicado", dupDirA, "Registo") };
        var dupScan = new LibraryScanner(dupDb, new UserSettings(), new GameDetectionService(new IGameDetector[] { new FixedDetector(order) }), dupFolders).Scan();
        Check($"duas instalações do mesmo jogo: ganha a Epic (tentativa {attempt + 1})",
            dupScan.WithSaves.Count == 1 && dupScan.WithSaves[0].Installed?.Source == "Epic");
    }

    // ───────────── Cloud ─────────────
    await GameSaveSync.SmokeTests.CloudTests.RunAsync(Check, root);
    await GameSaveSync.SmokeTests.AutoSyncTests.RunAsync(Check, root);
    await GameSaveSync.SmokeTests.UiTests.RunAsync(Check, root);
}
finally
{
    try { Directory.Delete(root, recursive: true); } catch (IOException) { }
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? $"Tudo OK ({checks} verificações)." : $"{failures} de {checks} verificações falharam.");
return failures == 0 ? 0 : 1;

internal sealed class FixedDetector : IGameDetector
{
    private readonly IEnumerable<InstalledGame> _games;
    public FixedDetector(IEnumerable<InstalledGame> games) => _games = games;
    public string Name => "fixo";
    public IEnumerable<InstalledGame> Detect() => _games;
}
