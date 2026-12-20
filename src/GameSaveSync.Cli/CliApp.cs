using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Detection;
using GameSaveSync.Core.Ui;
using GameSaveSync.Core.Library;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Matching;
using GameSaveSync.Core.Paths;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Cli;

internal sealed class DirectProgress : IProgress<string>
{
    public void Report(string value) => Ui.Dim("  " + value);
}

internal sealed class CliApp
{
    private static readonly TimeSpan ManifestMaxAge = TimeSpan.FromDays(14);

    private readonly AppPaths _paths = AppPaths.Default();
    private readonly SettingsStore _settingsStore;
    private readonly UserSettings _settings;
    private ManifestDatabase? _db;

    private static readonly HttpClient Http = CreateHttp();

    public CliApp()
    {
        _settingsStore = new SettingsStore(_paths);
        _settings = _settingsStore.Load();
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GameSaveSync/0.1 (+https://github.com)");
        return http;
    }

    private void SaveSettings() => _settingsStore.Save(_settings);

    // ───────────────────────── Manifesto ─────────────────────────

    private async Task<bool> EnsureManifestAsync(bool allowDownload = true)
    {
        _db ??= ManifestDatabase.TryLoad(_paths);

        var meta = ManifestImporter.LoadMeta(_paths);
        var stale = _db is not null && meta is not null && DateTime.UtcNow - meta.DownloadedUtc > ManifestMaxAge;

        if (_db is not null && (!stale || !allowDownload)) return true;
        if (!allowDownload)
        {
            Ui.Error("Ainda não há manifesto. Corre primeiro: gss manifest update");
            return false;
        }

        try
        {
            Ui.Line(_db is null ? "A obter a base de dados de saves (só é preciso uma vez)…" : "A verificar atualizações do manifesto…");
            var result = await ManifestImporter.UpdateAsync(_paths, Http, force: false, new DirectProgress());
            _db = ManifestDatabase.TryLoad(_paths);
            if (result.Status == ManifestUpdateStatus.Updated)
                Ui.Ok($"Manifesto atualizado: {result.GameCount:N0} jogos conhecidos.");
        }
        catch (HttpRequestException ex)
        {
            if (_db is null)
            {
                Ui.Error($"Não consegui descarregar o manifesto: {ex.Message}");
                return false;
            }
            Ui.Warn("Sem ligação para atualizar o manifesto; a usar a versão guardada.");
        }

        return _db is not null;
    }

    public async Task<int> ManifestAsync(Args args)
    {
        var sub = args.Positional.FirstOrDefault()?.ToLowerInvariant() ?? "info";
        switch (sub)
        {
            case "update":
            {
                var result = await ManifestImporter.UpdateAsync(_paths, Http, args.Has("force"), new DirectProgress());
                if (result.Status == ManifestUpdateStatus.NotModified)
                    Ui.Ok($"O manifesto já está atualizado ({result.GameCount:N0} jogos).");
                else
                    Ui.Ok($"Manifesto atualizado: {result.GameCount:N0} jogos conhecidos.");
                return 0;
            }
            case "import":
            {
                var file = args.Positional.Skip(1).FirstOrDefault();
                if (file is null || !File.Exists(file)) { Ui.Error("Indica um ficheiro YAML existente."); return 1; }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = ManifestImporter.ImportLocalFile(_paths, file);
                Ui.Ok($"Importados {result.GameCount:N0} jogos em {sw.Elapsed.TotalSeconds:0.0}s.");
                return 0;
            }
            case "info":
            {
                var meta = ManifestImporter.LoadMeta(_paths);
                if (meta is null) { Ui.Warn("Sem manifesto. Corre: gss manifest update"); return 0; }
                Ui.Line($"Jogos:       {meta.GameCount:N0}");
                Ui.Line($"Atualizado:  {Ui.Local(meta.DownloadedUtc)}");
                Ui.Line($"Origem:      {meta.Source}");
                return 0;
            }
            default:
                return Ui.UnknownCommand("manifest " + sub);
        }
    }

    // ───────────────────────── Scan ─────────────────────────

    private LibraryScanResult RunScan(Args args, bool deep)
    {
        var extra = args.GetAll("folder").Where(Directory.Exists).ToList();
        var added = extra.Where(f => !_settings.ExtraGameFolders.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        _settings.ExtraGameFolders.AddRange(added);
        try
        {
            var scanner = new LibraryScanner(_db!, _settings);
            return scanner.Scan(deep, new DirectProgress());
        }
        finally
        {
            foreach (var f in added) _settings.ExtraGameFolders.Remove(f);
        }
    }

    public async Task<int> ScanAsync(Args args)
    {
        if (!await EnsureManifestAsync()) return 1;

        var result = RunScan(args, args.Has("deep"));
        PrintScan(result, showAll: args.Has("all"));
        return 0;
    }

    private void PrintScan(LibraryScanResult result, bool showAll)
    {
        Ui.Title($"Jogos com saves encontrados ({result.WithSaves.Count})");
        PrintGameTable(result.WithSaves);

        Ui.Line();
        Ui.Dim($"{result.InstalledCount} programas analisados · {result.WithSaves.Count} com saves · " +
               $"{result.WithoutSaves.Count} jogos sem saves · {result.Unmatched.Count} não reconhecidos");

        if (showAll)
        {
            if (result.WithoutSaves.Count > 0)
            {
                Ui.Title("Jogos reconhecidos mas sem saves (ainda não jogados?)");
                foreach (var g in result.WithoutSaves)
                    Ui.Line($"  {g.Name}  ({g.Installed?.Source})");
            }
            if (result.Unmatched.Count > 0)
            {
                Ui.Title("Programas não reconhecidos (podes ligá-los com 'gss map')");
                foreach (var u in result.Unmatched)
                    Ui.Line($"  {Ui.Cut(u.Name, 50),-50}  {u.InstallDir}");
            }
        }
    }

    private void PrintGameTable(IReadOnlyList<DetectedGame> games)
    {
        if (games.Count == 0) { Ui.Line("  (nenhum)"); return; }

        var width = Math.Clamp(games.Max(g => g.Name.Length), 12, 42);
        Ui.Line($"  {"#",3}  {"Jogo".PadRight(width)}  {"Origem",-8} {"Ficheiros",9}  {"Tamanho",9}  {"Último save",-16}  Backup", ConsoleColor.DarkGray);

        for (var i = 0; i < games.Count; i++)
        {
            var g = games[i];
            var tracked = _settings.TrackedGames.ContainsKey(g.Name);
            var source = g.Installed?.Source ?? "Saves";
            var files = g.Saves.Files.Count + g.Saves.RegistryKeys.Count;
            var newest = g.Saves.NewestWriteUtc is { } n ? Ui.Local(n) : "-";

            Ui.Write($"  {i + 1,3}  {Ui.Cut(g.Name, width).PadRight(width)}  {source,-8} {files,9}  {FileNames.HumanSize(g.Saves.TotalBytes),9}  {newest,-16}  ");
            Ui.Line(tracked ? "✔" : "·", tracked ? ConsoleColor.Green : ConsoleColor.DarkGray);
        }
    }

    // ───────────────────────── Setup (primeira execução) ─────────────────────────

    public async Task<int> SetupAsync(Args args)
    {
        Ui.Title("GameSaveSync — configuração inicial");

        if (!await EnsureManifestAsync()) return 1;

        Ui.Line("A analisar os jogos instalados neste PC…");
        var result = RunScan(args, args.Has("deep"));
        PrintScan(result, showAll: false);

        if (result.WithSaves.Count == 0)
        {
            Ui.Warn("Não encontrei saves de jogos conhecidos.");
            Ui.Line("Dicas: usa --folder <pasta> para indicar onde tens os jogos, ou --deep para procurar mesmo sem instalação detetada.");
            return 0;
        }

        Ui.Line();
        Ui.Line("Que jogos queres incluir nos backups?");
        Ui.Line("  Escreve números (ex.: 1,3,5-8), 'todos' ou 'nenhum'. Enter = manter os já marcados.", ConsoleColor.DarkGray);

        HashSet<int>? selection = null;
        while (selection is null)
        {
            Ui.Write("> ");
            var input = Console.ReadLine();
            if (string.IsNullOrWhiteSpace(input))
            {
                selection = new HashSet<int>();
                break;
            }
            selection = Ui.ParseSelection(input, result.WithSaves.Count);
            if (selection is null) Ui.Warn("Seleção inválida. Exemplo: 1,3,5-8");
        }

        var toBackup = new List<DetectedGame>();
        foreach (var i in selection.OrderBy(i => i))
        {
            var g = result.WithSaves[i - 1];
            _settings.TrackedGames[g.Name] = new TrackedGame
            {
                Name = g.Name,
                InstallDir = g.Installed?.InstallDir,
                StoreRoot = g.Installed?.StoreRoot,
                Source = g.Installed?.Source ?? "Saves",
                Exclude = _settings.TrackedGames.TryGetValue(g.Name, out var old) ? old.Exclude : new List<string>(),
            };
            toBackup.Add(g);
        }
        SaveSettings();

        if (toBackup.Count == 0)
        {
            Ui.Line("Nenhum jogo novo marcado. Podes usar 'gss track <jogo>' mais tarde.");
            return 0;
        }

        Ui.Ok($"{toBackup.Count} jogo(s) marcado(s) para backup.");
        if (Ui.Confirm("Fazer o primeiro backup agora?", defaultYes: true))
            RunBackups(toBackup.Select(g => (g.Manifest, g.CreateContext(), _settings.TrackedGames[g.Name])));

        Ui.Line();
        Ui.Dim($"Backups em: {_settings.EffectiveBackupRoot(_paths)}");
        Ui.Dim("Para sincronizar com outra máquina: gss config cloud-client-id <id>, gss cloud login e gss sync.");
        return 0;
    }

    // ───────────────────────── Procurar / mapear / track ─────────────────────────

    public async Task<int> SearchAsync(Args args)
    {
        var text = string.Join(' ', args.Positional);
        if (text.Length == 0) { Ui.Error("Uso: gss search <texto>"); return 1; }
        if (!await EnsureManifestAsync(allowDownload: false)) return 1;

        var hits = _db!.Search(text, 25).ToList();
        if (hits.Count == 0) { Ui.Warn("Nada encontrado."); return 0; }
        foreach (var g in hits)
            Ui.Line($"  {g.Name}   ({g.Files.Count} caminhos, {g.Registry.Count} chaves de registo)");
        return 0;
    }

    public async Task<int> MapAsync(Args args)
    {
        if (args.Positional.Count < 2) { Ui.Error("Uso: gss map \"<nome detetado>\" \"<nome no manifesto>\""); return 1; }
        if (!await EnsureManifestAsync(allowDownload: false)) return 1;

        var detected = args.Positional[0];
        var target = _db!.FindByName(args.Positional[1]);
        if (target is null)
        {
            Ui.Error("Esse nome não existe no manifesto. Usa 'gss search' para encontrar o nome exato.");
            return 1;
        }

        _settings.ManualMappings[GameMatcher.MappingKey(detected)] = target.Name;
        SaveSettings();
        Ui.Ok($"'{detected}' fica ligado a '{target.Name}'.");
        return 0;
    }

    public async Task<int> TrackAsync(Args args)
    {
        var text = string.Join(' ', args.Positional);
        if (text.Length == 0) { Ui.Error("Uso: gss track <texto do nome>"); return 1; }
        if (!await EnsureManifestAsync()) return 1;

        var result = RunScan(args, deep: true);
        var all = result.WithSaves.Concat(result.WithoutSaves).ToList();
        var matches = all.Where(g => g.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();

        var exact = matches.Where(g => g.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) matches = exact;

        if (matches.Count == 0) { Ui.Warn("Nenhum jogo reconhecido com esse nome."); return 1; }
        if (matches.Count > 1)
        {
            Ui.Warn("Vários jogos correspondem; sê mais específico:");
            foreach (var m in matches) Ui.Line("  " + m.Name);
            return 1;
        }

        var g = matches[0];
        _settings.TrackedGames[g.Name] = new TrackedGame
        {
            Name = g.Name,
            InstallDir = g.Installed?.InstallDir,
            StoreRoot = g.Installed?.StoreRoot,
                Source = g.Installed?.Source ?? "Saves",
            Exclude = _settings.TrackedGames.TryGetValue(g.Name, out var old) ? old.Exclude : new List<string>(),
        };
        SaveSettings();
        Ui.Ok($"'{g.Name}' passa a ser incluído nos backups. Corre 'gss backup \"{g.Name}\"' para guardar agora.");
        return 0;
    }

    public int Untrack(Args args)
    {
        var text = string.Join(' ', args.Positional);
        var matches = FindTracked(text);
        if (matches.Count != 1) { Ui.Warn(matches.Count == 0 ? "Nenhum jogo marcado com esse nome." : "Vários jogos correspondem; sê mais específico."); return 1; }

        _settings.TrackedGames.Remove(matches[0].Name);
        SaveSettings();
        Ui.Ok($"'{matches[0].Name}' deixou de ser incluído (os backups já feitos ficam guardados).");
        return 0;
    }

    private List<TrackedGame> FindTracked(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return _settings.TrackedGames.Values.ToList();
        var exact = _settings.TrackedGames.Values.Where(t => t.Name.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1) return exact;
        return _settings.TrackedGames.Values.Where(t => t.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    // ───────────────────────── Backup ─────────────────────────

    public async Task<int> BackupAsync(Args args)
    {
        if (!await EnsureManifestAsync(allowDownload: false)) return 1;

        var text = string.Join(' ', args.Positional);
        var targets = FindTracked(text).Where(t => t.Enabled).ToList();
        if (targets.Count == 0)
        {
            Ui.Warn(text.Length == 0
                ? "Ainda não marcaste nenhum jogo. Corre 'gss setup' ou 'gss track <jogo>'."
                : "Nenhum jogo marcado com esse nome.");
            return 1;
        }

        var items = new List<(ManifestGame, ResolveContext, TrackedGame)>();
        foreach (var t in targets)
        {
            var game = _db!.FindByName(t.Name);
            if (game is null) { Ui.Warn($"'{t.Name}' já não existe no manifesto; ignorado."); continue; }
            items.Add((game, new ResolveContext { InstallDir = t.InstallDir, StoreRoot = t.StoreRoot }, t));
        }

        RunBackups(items);
        return 0;
    }

    private void RunBackups(IEnumerable<(ManifestGame Game, ResolveContext Ctx, TrackedGame Tracked)> items)
    {
        var manager = new SaveManager(_paths, _settings);
        Ui.Title("A fazer backups");

        foreach (var (game, ctx, tracked) in items)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = manager.Backup(game, ctx, tracked);

            switch (r.Status)
            {
                case BackupStatus.Created:
                    Ui.Ok($"{game.Name}: {r.Snapshot!.Files.Count} ficheiro(s), {FileNames.HumanSize(r.Snapshot.TotalBytes)} ({sw.ElapsedMilliseconds} ms)");
                    break;
                case BackupStatus.Unchanged:
                    Ui.Line($"= {game.Name}: sem alterações desde o último backup", ConsoleColor.DarkGray);
                    break;
                case BackupStatus.NothingToBackup:
                    Ui.Warn($"{game.Name}: não encontrei saves para guardar");
                    break;
                default:
                    Ui.Error($"{game.Name}: {r.Error}");
                    break;
            }
            foreach (var w in r.Warnings) Ui.Warn("  " + w);
        }
    }

    // ───────────────────────── Listar ─────────────────────────

    public int List(Args args)
    {
        var manager = new SaveManager(_paths, _settings);
        var text = string.Join(' ', args.Positional);

        var names = _settings.TrackedGames.Keys
            .Concat(manager.Store.GamesWithBackups())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (text.Length > 0)
        {
            var exact = names.Where(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
            names = exact.Count == 1 ? exact : names.Where(n => n.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (names.Count == 0) { Ui.Warn("Nada para listar."); return 0; }

        if (text.Length > 0 && names.Count == 1)
        {
            var snaps = manager.Store.List(names[0]);
            Ui.Title($"{names[0]} — {snaps.Count} snapshot(s)");
            foreach (var s in snaps)
            {
                var m = s.Metadata;
                Ui.Line($"  {m.SnapshotId}  {Ui.Local(m.CreatedUtc)}  {m.MachineName,-16} {m.Reason,-12} {m.Files.Count + m.Registry.Count,4} itens  {FileNames.HumanSize(m.TotalBytes),9}");
            }
            return 0;
        }

        Ui.Title($"Jogos ({names.Count})");
        foreach (var n in names)
        {
            var snaps = manager.Store.List(n);
            var tracked = _settings.TrackedGames.ContainsKey(n);
            var last = snaps.Count > 0 ? Ui.Local(snaps[0].Metadata.CreatedUtc) : "-";
            Ui.Write($"  {(tracked ? "✔" : "·")} ", tracked ? ConsoleColor.Green : ConsoleColor.DarkGray);
            Ui.Line($"{Ui.Cut(n, 44),-44}  {snaps.Count,3} snapshot(s)  último: {last}");
        }
        return 0;
    }

    // ───────────────────────── Restaurar ─────────────────────────

    public async Task<int> RestoreAsync(Args args)
    {
        if (!await EnsureManifestAsync(allowDownload: false)) return 1;

        var text = string.Join(' ', args.Positional);
        if (text.Length == 0) { Ui.Error("Uso: gss restore <nome do jogo>"); return 1; }

        var manager = new SaveManager(_paths, _settings);
        var names = _settings.TrackedGames.Keys.Concat(manager.Store.GamesWithBackups())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var exact = names.Where(n => n.Equals(text, StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = exact.Count == 1 ? exact : names.Where(n => n.Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();

        if (matches.Count != 1)
        {
            Ui.Warn(matches.Count == 0 ? "Nenhum jogo com backups tem esse nome." : "Vários jogos correspondem; sê mais específico.");
            return 1;
        }

        var name = matches[0];
        var game = _db!.FindByName(name);
        if (game is null) { Ui.Error("Este jogo já não existe no manifesto."); return 1; }

        var snapshots = manager.Store.List(name);
        if (snapshots.Count == 0) { Ui.Warn("Não há backups deste jogo."); return 1; }

        var wanted = args.Get("snapshot");
        var snapshot = wanted is null
            ? snapshots[0]
            : snapshots.FirstOrDefault(s => s.Metadata.SnapshotId.StartsWith(wanted, StringComparison.OrdinalIgnoreCase));
        if (snapshot is null) { Ui.Error("Snapshot não encontrado. Vê os ids com 'gss list \"" + name + "\"'."); return 1; }

        var tracked = _settings.TrackedGames.GetValueOrDefault(name);
        var ctx = new ResolveContext { InstallDir = tracked?.InstallDir, StoreRoot = tracked?.StoreRoot };
        var m = snapshot.Metadata;

        Ui.Line($"Vou restaurar '{name}' a partir do backup de {Ui.Local(m.CreatedUtc)} (máquina {m.MachineName}, {m.Files.Count + m.Registry.Count} itens).");
        if (!args.Has("no-safety"))
            Ui.Dim("Os saves atuais serão guardados primeiro num snapshot de segurança.");

        if (!args.Has("yes") && !Ui.Confirm("Continuar?", defaultYes: false))
        {
            Ui.Line("Cancelado.");
            return 0;
        }

        var result = manager.Restore(game, snapshot, ctx, tracked, safetyBackup: !args.Has("no-safety"));

        if (result.Aborted)
        {
            foreach (var w in result.Warnings) Ui.Error(w);
            return 1;
        }

        if (result.SafetyBackup?.Status == BackupStatus.Created)
            Ui.Dim($"Backup de segurança criado: {result.SafetyBackup.Snapshot!.SnapshotId}");

        Ui.Ok($"{result.FilesRestored} ficheiro(s) restaurado(s)" +
              (result.RegistryKeysRestored > 0 ? $", {result.RegistryKeysRestored} chave(s) de registo" : "") +
              (result.Skipped > 0 ? $", {result.Skipped} ignorado(s)" : "") + ".");
        foreach (var w in result.Warnings) Ui.Warn("  " + w);
        return result.Skipped > 0 && result.FilesRestored == 0 ? 1 : 0;
    }


    // ───────────────────────── Cloud (OneDrive) ─────────────────────────

    private (OneDriveSession Session, OneDriveStore Store)? CreateCloud(bool requireLogin)
    {
        if (string.IsNullOrWhiteSpace(_settings.CloudClientId))
        {
            Ui.Error("Falta o ID da aplicação Microsoft. Corre: gss config cloud-client-id <id>  (ver README, secção Cloud)");
            return null;
        }

        var auth = new MicrosoftAuth(Http, _settings.CloudClientId!);
        var session = new OneDriveSession(auth, TokenStore.ForDataDir(_paths.DataDir));
        if (requireLogin && !session.IsLoggedIn)
        {
            Ui.Error("Ainda não iniciaste sessão. Corre: gss cloud login");
            return null;
        }
        return (session, new OneDriveStore(Http, session));
    }

    private static void OpenBrowser(string url)
    {
        Ui.Dim("Se o browser não abrir, copia este endereço:");
        Ui.Dim(url);
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public async Task<int> CloudAsync(Args args)
    {
        var sub = args.Positional.FirstOrDefault()?.ToLowerInvariant() ?? "status";

        switch (sub)
        {
            case "login":
            {
                var cloud = CreateCloud(requireLogin: false);
                if (cloud is null) return 1;
                var (session, store) = cloud.Value;

                try
                {
                    if (args.Has("device-code"))
                        await session.LoginAsync(a => a.LoginDeviceCodeAsync(m => Ui.Line(m, ConsoleColor.Yellow)));
                    else
                    {
                        Ui.Line("A abrir o browser para iniciares sessão na Microsoft…");
                        await session.LoginAsync(a => a.LoginInteractiveAsync(OpenBrowser));
                    }

                    var folders = await store.ListFoldersAsync();
                    Ui.Ok($"Sessão iniciada. {folders.Count} jogo(s) com backups na cloud.");
                    Ui.Dim("Os backups ficam em OneDrive › Aplicações › (nome da app registada).");
                    return 0;
                }
                catch (Exception ex) when (ex is CloudException or HttpListenerException or HttpRequestException)
                {
                    Ui.Error(ex.Message);
                    if (ex is HttpListenerException)
                        Ui.Line("Não consegui abrir a porta local para o login; tenta: gss cloud login --device-code");
                    return 1;
                }
            }

            case "logout":
            {
                var cloud = CreateCloud(requireLogin: false);
                cloud?.Session.Logout();
                if (cloud is null) TokenStore.ForDataDir(_paths.DataDir).Clear();
                Ui.Ok("Sessão terminada neste PC (os backups na cloud ficam intactos).");
                return 0;
            }

            case "status":
            {
                Ui.Line($"ID da aplicação:  {(string.IsNullOrWhiteSpace(_settings.CloudClientId) ? "(não definido)" : _settings.CloudClientId)}");
                var cloud = CreateCloud(requireLogin: false);
                if (cloud is null) return 0;
                var (session, store) = cloud.Value;
                Ui.Line($"Sessão:           {(session.IsLoggedIn ? "iniciada" : "não iniciada")}");
                if (!session.IsLoggedIn) return 0;

                try
                {
                    var folders = await store.ListFoldersAsync();
                    Ui.Line($"Jogos na cloud:   {folders.Count}");
                }
                catch (Exception ex) when (ex is CloudException or HttpRequestException)
                {
                    Ui.Warn("Não consegui contactar o OneDrive: " + ex.Message);
                }
                return 0;
            }

            default:
                return Ui.UnknownCommand("cloud " + sub);
        }
    }

    public async Task<int> SyncAsync(Args args)
    {
        var cloudPair = CreateCloud(requireLogin: true);
        if (cloudPair is null) return 1;
        if (!await EnsureManifestAsync()) return 1;

        var choice = args.Has("keep-local") ? ConflictChoice.KeepLocal
                   : args.Has("keep-cloud") ? ConflictChoice.KeepCloud
                   : ConflictChoice.Ask;
        if (args.Has("keep-local") && args.Has("keep-cloud"))
        {
            Ui.Error("Escolhe só uma: --keep-local ou --keep-cloud.");
            return 1;
        }

        var text = string.Join(' ', args.Positional);
        var manager = new SaveManager(_paths, _settings, Environment.MachineName);
        var sync = new CloudSyncService(cloudPair.Value.Store, manager, _settings);
        var outcomes = new List<SyncOutcome>();

        Ui.Title("A sincronizar com o OneDrive");

        try
        {
            // 1. Jogos que já estão marcados nesta máquina.
            foreach (var tracked in FindTracked(text).Where(t => t.Enabled).ToList())
            {
                var game = _db!.FindByName(tracked.Name);
                if (game is null) { Ui.Warn($"'{tracked.Name}' já não existe no manifesto; ignorado."); continue; }

                var ctx = new ResolveContext { InstallDir = tracked.InstallDir, StoreRoot = tracked.StoreRoot };
                var outcome = await sync.SyncGameAsync(game, ctx, tracked, choice);
                outcomes.Add(outcome);
                PrintOutcome(outcome);
                SaveSettings(); // guarda o estado de sincronização já, mesmo que o resto falhe
            }

            // 2. Jogos que a outra máquina já guardou e que esta ainda não conhece.
            if (text.Length == 0)
            {
                var remote = await sync.DiscoverRemoteGamesAsync();
                var fresh = remote.Where(r => !_settings.TrackedGames.ContainsKey(r.GameName)).ToList();

                if (fresh.Count > 0)
                {
                    Ui.Line();
                    Ui.Line($"{fresh.Count} jogo(s) com backups de outra máquina:", ConsoleColor.Cyan);

                    LibraryScanResult? local = null;
                    foreach (var r in fresh)
                    {
                        var game = _db!.FindByName(r.GameName);
                        if (game is null)
                        {
                            Ui.Warn($"{r.GameName}: não existe no manifesto desta versão; ignorado.");
                            continue;
                        }

                        // O jogo está instalado aqui? (precisamos da pasta para saves dentro da pasta do jogo)
                        local ??= RunScan(args, deep: false);
                        var installed = local.WithSaves.Concat(local.WithoutSaves)
                            .FirstOrDefault(g => g.Name.Equals(r.GameName, StringComparison.OrdinalIgnoreCase))?.Installed;

                        var needsInstallDir = r.Latest.Files.Any(f => f.Placeholder is "base" or "root");
                        if (installed is null && needsInstallDir)
                        {
                            Ui.Warn($"{r.GameName}: há saves na cloud, mas o jogo não foi encontrado neste PC. " +
                                    "Instala-o (ou usa --folder <pasta dos jogos>) e corre 'gss sync' de novo.");
                            continue;
                        }

                        var tracked = new TrackedGame
                        {
                            Name = r.GameName,
                            InstallDir = installed?.InstallDir,
                            StoreRoot = installed?.StoreRoot,
                        };
                        var ctx = new ResolveContext { InstallDir = tracked.InstallDir, StoreRoot = tracked.StoreRoot };
                        var outcome = await sync.SyncGameAsync(game, ctx, tracked, choice);

                        // Só passa a marcar o jogo se os saves realmente ficaram aqui (ou já estavam iguais).
                        if (outcome.Action is SyncAction.Restored or SyncAction.InSync or SyncAction.Uploaded)
                            _settings.TrackedGames[r.GameName] = tracked;

                        outcomes.Add(outcome);
                        PrintOutcome(outcome);
                        SaveSettings();
                    }
                }
            }
        }
        catch (NotLoggedInException ex)
        {
            Ui.Error(ex.Message);
            return 1;
        }
        catch (Exception ex) when (ex is CloudException or HttpRequestException)
        {
            Ui.Error("Falha de rede ou do OneDrive: " + ex.Message);
            return 2;
        }

        Ui.Line();
        var restored = outcomes.Count(o => o.Action == SyncAction.Restored);
        var uploaded = outcomes.Count(o => o.Action == SyncAction.Uploaded);
        var conflicts = outcomes.Count(o => o.Action == SyncAction.Conflict);
        Ui.Dim($"{outcomes.Count} jogo(s): {uploaded} enviado(s), {restored} restaurado(s), " +
               $"{outcomes.Count(o => o.Action == SyncAction.InSync)} já iguais, {conflicts} em conflito.");
        return conflicts > 0 || outcomes.Any(o => o.Action == SyncAction.Failed) ? 1 : 0;
    }

    private static void PrintOutcome(SyncOutcome o)
    {
        switch (o.Action)
        {
            case SyncAction.Uploaded:
                Ui.Line($"↑ {o.Game}: {o.Message}", ConsoleColor.Green); break;
            case SyncAction.Restored:
                Ui.Line($"↓ {o.Game}: {o.Message}", ConsoleColor.Green); break;
            case SyncAction.InSync:
            case SyncAction.NothingToSync:
                Ui.Line($"= {o.Game}: {o.Message}", ConsoleColor.DarkGray); break;
            case SyncAction.Conflict:
                Ui.Warn($"{o.Game}: {o.Message}"); break;
            case SyncAction.PendingInstall:
                Ui.Warn($"{o.Game}: {o.Message}"); break;
            default:
                Ui.Error($"{o.Game}: {o.Message}"); break;
        }
    }


    // ───────────────────────── Agente automático ─────────────────────────

    private sealed class ConsoleAgentLog : IAgentLog
    {
        public void Write(string level, string message)
        {
            var color = level switch { "AVISO" => ConsoleColor.Yellow, "ERRO" => ConsoleColor.Red, _ => ConsoleColor.Gray };
            Ui.Line($"{DateTime.Now:HH:mm:ss}  {message}", color);
        }
    }

    public async Task<int> WatchAsync()
    {
        if (AgentHost.IsRunning(_paths))
        {
            Ui.Warn("Já há um agente a correr em segundo plano. Pára-o primeiro com: gss agent stop");
            return 1;
        }

        Ui.Line("Sincronização automática ativa (Ctrl+C para parar).", ConsoleColor.Cyan);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        return await AgentHost.RunAsync(_paths, new ConsoleAgentLog(), cts.Token);
    }

    private static string? AgentExePath()
    {
        foreach (var name in new[] { "gss-agent.exe", "gss-agent" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static void StartAgentProcess(string exe) =>
        Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        });

    private bool StopAgentAndWait()
    {
        if (!AgentHost.IsRunning(_paths)) return true;
        AgentHost.RequestStop(_paths);
        for (var i = 0; i < 40; i++)
        {
            Thread.Sleep(250);
            if (!AgentHost.IsRunning(_paths)) return true;
        }
        return false;
    }

    public int Agent(Args args)
    {
        var sub = args.Positional.FirstOrDefault()?.ToLowerInvariant() ?? "status";

        switch (sub)
        {
            case "install":
            {
                var exe = AgentExePath();
                if (exe is null) { Ui.Error("Não encontrei o gss-agent.exe ao lado do gss.exe (ver README, secção Agente)."); return 1; }
                if (!OperatingSystem.IsWindows()) { Ui.Error("O arranque com o Windows só existe no Windows."); return 1; }

                AgentInstaller.SetAutostart(exe, true);
                Ui.Ok("O agente vai arrancar sempre que iniciares sessão no Windows.");

                if (AgentInstaller.TryCreateShortcut(exe))
                    Ui.Ok("Atalho «GameSaveSync» criado no menu Iniciar (abre a interface).");
                else
                    Ui.Dim("Não consegui criar o atalho no menu Iniciar; podes abrir a interface com: gss ui");

                if (!AgentHost.IsRunning(_paths))
                {
                    StartAgentProcess(exe);
                    Ui.Ok("Agente iniciado agora em segundo plano.");
                }
                if (string.IsNullOrWhiteSpace(_settings.CloudClientId))
                    Ui.Warn("Falta configurar a cloud (gss config cloud-client-id e gss cloud login); o agente espera por isso.");
                Ui.Dim("Abre a interface com: gss ui (ou pelo atalho do menu Iniciar). Estado: gss agent status");
                return 0;
            }

            case "uninstall":
            {
                if (OperatingSystem.IsWindows())
                {
                    AgentInstaller.SetAutostart(null, false);
                    AgentInstaller.RemoveShortcut();
                }
                var stopped = StopAgentAndWait();
                Ui.Ok(stopped ? "Agente removido do arranque e parado." : "Removido do arranque; o agente ainda não parou (tenta: gss agent stop).");
                return 0;
            }

            case "start":
            {
                var exe = AgentExePath();
                if (exe is null) { Ui.Error("Não encontrei o gss-agent.exe ao lado do gss.exe."); return 1; }
                if (AgentHost.IsRunning(_paths)) { Ui.Line("O agente já está a correr."); return 0; }
                StartAgentProcess(exe);
                Ui.Ok("Agente iniciado em segundo plano.");
                return 0;
            }

            case "stop":
            {
                if (!AgentHost.IsRunning(_paths)) { Ui.Line("O agente não está a correr."); return 0; }
                if (StopAgentAndWait()) Ui.Ok("Agente parado.");
                else { Ui.Warn("O agente não respondeu a tempo."); return 1; }
                return 0;
            }

            case "log":
            {
                var logFile = Path.Combine(_paths.DataDir, "agent.log");
                if (!File.Exists(logFile)) { Ui.Line("Ainda não há registo do agente."); return 0; }
                foreach (var line in File.ReadLines(logFile).TakeLast(40)) Ui.Line(line);
                return 0;
            }

            case "status":
            {
                var running = AgentHost.IsRunning(_paths);
                Ui.Line($"Agente:        {(running ? "a correr" : "parado")}", running ? ConsoleColor.Green : ConsoleColor.Yellow);
                if (OperatingSystem.IsWindows())
                    Ui.Line($"Arranca com o Windows:  {(AgentInstaller.IsAutostartEnabled() ? "sim" : "não (gss agent install)")}");

                var st = AgentStatus.TryLoad(_paths);
                if (st is null) { Ui.Dim("Ainda não há estado registado."); return 0; }

                if (running)
                    Ui.Line($"A correr desde: {Ui.Local(st.StartedUtc)}");
                if (st.RunningGames.Count > 0)
                    Ui.Line($"Jogos abertos:  {string.Join(", ", st.RunningGames)}");
                if (st.LastSyncActivityUtc is { } last)
                    Ui.Line($"Última atividade de sincronização: {Ui.Local(last)}");
                if (!string.IsNullOrEmpty(st.LastWarning))
                    Ui.Warn(st.LastWarning);

                foreach (var (name, g) in st.Games.OrderByDescending(kv => kv.Value.AtUtc).Take(10))
                    Ui.Line($"  {Ui.Local(g.AtUtc)}  {Ui.Cut(name, 36),-36}  {g.Message}", ConsoleColor.DarkGray);
                return 0;
            }

            default:
                return Ui.UnknownCommand("agent " + sub);
        }
    }


    // ───────────────────────── Interface ─────────────────────────

    private string? RunningUiUrl() =>
        AgentHost.IsRunning(_paths) ? AgentStatus.TryLoad(_paths)?.UiUrl : null;

    private async Task<string?> WaitForUiUrlAsync(int seconds)
    {
        for (var i = 0; i < seconds * 5; i++)
        {
            if (RunningUiUrl() is { } url) return url;
            await Task.Delay(200);
        }
        return null;
    }

    public async Task<int> UiAsync()
    {
        var url = RunningUiUrl();

        if (url is null)
        {
            var exe = AgentExePath();
            if (exe is not null)
            {
                Ui.Line("A iniciar o agente em segundo plano…", ConsoleColor.Gray);
                StartAgentProcess(exe);
                url = await WaitForUiUrlAsync(15);
            }
            else
            {
                // Sem o gss-agent.exe ao lado: corre o agente nesta janela enquanto a interface estiver aberta.
                Ui.Warn("Não encontrei o gss-agent.exe; o agente corre nesta janela (Ctrl+C para parar).");
                using var cts = new CancellationTokenSource();
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

                var host = AgentHost.RunAsync(_paths, new ConsoleAgentLog(), cts.Token);
                url = await WaitForUiUrlAsync(15);
                if (url is not null) UiLauncher.OpenAppWindow(url);
                return await host;
            }
        }

        if (url is null)
        {
            Ui.Error("Não consegui abrir a interface. Vê o registo com: gss agent log");
            return 1;
        }

        UiLauncher.OpenAppWindow(url);
        Ui.Ok($"Interface aberta ({url}).");
        return 0;
    }

    // ───────────────────────── Diagnóstico da deteção ─────────────────────────

    public int Detect(Args args)
    {
        var text = string.Join(' ', args.Positional);
        var extra = args.GetAll("folder").Where(Directory.Exists).ToList();
        var added = extra.Where(f => !_settings.ExtraGameFolders.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList();
        _settings.ExtraGameFolders.AddRange(added);

        List<GameSaveSync.Core.Detection.InstalledGame> games;
        try { games = GameDetectionService.CreateDefault(_settings).DetectAll(); }
        finally { foreach (var f in added) _settings.ExtraGameFolders.Remove(f); }

        if (text.Length > 0)
            games = games.Where(g => g.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                                     (g.InstallDir?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();

        Ui.Title($"Programas detetados ({games.Count})");
        foreach (var g in games)
            Ui.Line($"  {g.Source,-8} {Ui.Cut(g.Name, 38),-38}  {g.InstallDir}");

        Ui.Line();
        Ui.Dim(string.Join(" · ", games.GroupBy(g => g.Source).OrderBy(x => x.Key).Select(x => $"{x.Key}: {x.Count()}")));
        if (games.Count == 0)
            Ui.Dim("Nada encontrado. Se os jogos estão numa pasta própria: gss config add-folder <pasta>");
        return 0;
    }

    // ───────────────────────── Configuração ─────────────────────────

    public int Config(Args args)
    {
        var sub = args.Positional.FirstOrDefault()?.ToLowerInvariant() ?? "show";
        var rest = args.Positional.Skip(1).ToList();

        switch (sub)
        {
            case "show":
                Ui.Line($"Dados:             {_paths.DataDir}");
                Ui.Line($"Pasta de backups:  {_settings.EffectiveBackupRoot(_paths)}");
                Ui.Line($"Versões por jogo:  {_settings.MaxSnapshotsPerGame}");
                Ui.Line($"Pastas extra:      {(_settings.ExtraGameFolders.Count == 0 ? "(nenhuma)" : string.Join("; ", _settings.ExtraGameFolders))}");
                Ui.Line($"Jogos marcados:    {_settings.TrackedGames.Count}");
                Ui.Line($"Língua interface:  {_settings.Language}");
                Ui.Line($"ID app Microsoft:  {(string.IsNullOrWhiteSpace(_settings.CloudClientId) ? "(não definido)" : _settings.CloudClientId)}");
                foreach (var t in _settings.TrackedGames.Values.Where(t => t.Exclude.Count > 0))
                    Ui.Line($"  exclusões de {t.Name}: {string.Join(", ", t.Exclude)}");
                return 0;

            case "backup-root":
                if (rest.Count != 1) { Ui.Error("Uso: gss config backup-root <pasta>"); return 1; }
                Directory.CreateDirectory(rest[0]);
                _settings.BackupRoot = Path.GetFullPath(rest[0]);
                SaveSettings();
                Ui.Ok($"Backups passam a ficar em {_settings.BackupRoot} (os antigos não são movidos).");
                return 0;

            case "add-folder":
                if (rest.Count != 1 || !Directory.Exists(rest[0])) { Ui.Error("Indica uma pasta existente."); return 1; }
                var full = Path.GetFullPath(rest[0]);
                if (!_settings.ExtraGameFolders.Contains(full, StringComparer.OrdinalIgnoreCase))
                    _settings.ExtraGameFolders.Add(full);
                SaveSettings();
                Ui.Ok($"Pasta adicionada: {full}");
                return 0;

            case "exclude":
            {
                if (rest.Count != 2) { Ui.Error("Uso: gss config exclude \"<jogo>\" \"<glob>\""); return 1; }
                var matches = FindTracked(rest[0]);
                if (matches.Count != 1) { Ui.Warn("O jogo tem de estar marcado para backup (e o nome ser único)."); return 1; }
                if (!matches[0].Exclude.Contains(rest[1], StringComparer.OrdinalIgnoreCase))
                    matches[0].Exclude.Add(rest[1]);
                SaveSettings();
                Ui.Ok($"'{rest[1]}' será ignorado nos backups de {matches[0].Name}.");
                return 0;
            }

            case "cloud-client-id":
                if (rest.Count != 1 || !Guid.TryParse(rest[0], out var clientGuid))
                { Ui.Error("Indica o ID da aplicação (formato 00000000-0000-0000-0000-000000000000)."); return 1; }
                _settings.CloudClientId = clientGuid.ToString();
                SaveSettings();
                Ui.Ok("ID da aplicação guardado. Agora corre: gss cloud login");
                return 0;

            case "language":
                if (rest.Count != 1 || !GameSaveSync.Core.Util.Loc.IsValidSetting(rest[0]))
                { Ui.Error("Uso: gss config language <pt|en|auto>"); return 1; }
                _settings.Language = rest[0];
                SaveSettings();
                Ui.Ok($"Língua da interface: {rest[0]} (a linha de comandos continua em português).");
                return 0;

            case "max-snapshots":
                if (rest.Count != 1 || !int.TryParse(rest[0], out var n) || n < 1 || n > 500)
                { Ui.Error("Indica um número entre 1 e 500."); return 1; }
                _settings.MaxSnapshotsPerGame = n;
                SaveSettings();
                Ui.Ok($"Passam a ser mantidas {n} versões por jogo.");
                return 0;

            default:
                return Ui.UnknownCommand("config " + sub);
        }
    }
}
