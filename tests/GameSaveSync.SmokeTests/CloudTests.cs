using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameSaveSync.Core.Backup;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Paths;

namespace GameSaveSync.SmokeTests;

internal delegate void CheckFn(string name, bool ok, string? detail = null);

/// <summary>Cloud em memória: permite testar a sincronização entre "duas máquinas" sem rede.</summary>
internal sealed class FakeCloudStore : ICloudStore
{
    public Dictionary<(string Folder, string Name), byte[]> Files { get; } = new();

    public Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<string>>(Files.Keys.Select(k => k.Folder).Distinct().ToList());

    public Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string folder, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RemoteFile>>(
            Files.Where(f => f.Key.Folder == folder).Select(f => new RemoteFile(f.Key.Name, f.Value.Length)).ToList());

    public Task UploadAsync(string folder, string name, byte[] content, CancellationToken ct = default)
    {
        Files[(folder, name)] = content;
        return Task.CompletedTask;
    }

    public Task<byte[]> DownloadAsync(string folder, string name, CancellationToken ct = default) =>
        Files.TryGetValue((folder, name), out var b) ? Task.FromResult(b) : throw new CloudException("não existe: " + name);

    public Task DeleteAsync(string folder, string name, CancellationToken ct = default)
    {
        Files.Remove((folder, name));
        return Task.CompletedTask;
    }
}

internal sealed class FakeHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string? Auth)> Log { get; } = new();
    public Func<HttpRequestMessage, int, HttpResponseMessage> Responder { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Log.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.Parameter));
        return Task.FromResult(Responder(request, Log.Count));
    }
}

internal static class CloudTests
{
    internal sealed class Machine
    {
        public required string Name { get; init; }
        public required KnownFolders Folders { get; init; }
        public required UserSettings Settings { get; init; }
        public required SaveManager Manager { get; init; }
        public required CloudSyncService Sync { get; init; }
        public string? InstallDir { get; init; }

        public ResolveContext Ctx => new() { Folders = Folders, InstallDir = InstallDir };
        public string SavesDir => Path.Combine(Folders.Documents, "Cloud", "saves");
        public string SaveFile => Path.Combine(SavesDir, "slot1.sav");

        public void WriteSave(string text, int minutesOffset)
        {
            Directory.CreateDirectory(SavesDir);
            File.WriteAllText(SaveFile, text);
            File.SetLastWriteTimeUtc(SaveFile, new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc).AddMinutes(minutesOffset));
        }

        public string ReadSave() => File.ReadAllText(SaveFile);
    }

    internal static KnownFolders FoldersFor(string root, string machine)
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
            WinDir = "",
            UserName = machine,
        };
    }

    internal static Machine NewMachine(string root, string name, ICloudStore cloud, int keep = 10, string? installDir = null)
    {
        var settings = new UserSettings
        {
            BackupRoot = Path.Combine(root, name, "backups"),
            MaxSnapshotsPerGame = keep,
            MachineId = name,
        };
        var manager = new SaveManager(new AppPaths(Path.Combine(root, name, "data")), settings, name);
        return new Machine
        {
            Name = name,
            Folders = FoldersFor(root, name),
            Settings = settings,
            Manager = manager,
            Sync = new CloudSyncService(cloud, manager, settings),
            InstallDir = installDir,
        };
    }

    public static async Task RunAsync(CheckFn check, string root)
    {
        root = Path.Combine(root, "cloud");
        Directory.CreateDirectory(root);

        var game = new ManifestGame
        {
            Name = "Cloud Game: Edição Especial",
            Files = { new ManifestFileRule { Path = "<winDocuments>/Cloud/saves", Save = true } },
        };
        var tracked = new TrackedGame { Name = game.Name };

        // ───────────── Sincronização entre duas máquinas ─────────────
        Console.WriteLine("Sincronização na cloud (PC fixo <-> Ally)");
        var cloud = new FakeCloudStore();
        var pc = NewMachine(root, "PC", cloud, keep: 3);
        var ally = NewMachine(root, "ALLY", cloud, keep: 3);

        var empty = await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        check("sem saves em lado nenhum -> nada a sincronizar", empty.Action == SyncAction.NothingToSync, empty.Action + " " + empty.Message);

        pc.WriteSave("A1", 0);
        var s1 = await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        check("PC: primeiro envio", s1.Action == SyncAction.Uploaded && s1.Uploaded == 1, s1.Action + " " + s1.Message);
        check("cloud recebeu .zip e .json", cloud.Files.Keys.Count(k => k.Name.EndsWith(".zip")) == 1 && cloud.Files.Keys.Count(k => k.Name.EndsWith(".json")) == 1);
        check("pasta na cloud tem nome seguro", cloud.Files.Keys.All(k => !k.Folder.Contains(':')));

        var s2 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked);
        check("Ally (vazia): restaura da cloud", s2.Action == SyncAction.Restored, s2.Action + " " + s2.Message);
        check("save da Ally igual ao do PC", ally.ReadSave() == "A1");

        var s3 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked);
        check("Ally: segunda sincronização já está igual", s3.Action == SyncAction.InSync, s3.Action + " " + s3.Message);

        pc.WriteSave("A2", 10);
        var s4 = await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        check("PC jogou: envia a nova versão", s4.Action == SyncAction.Uploaded, s4.Action + " " + s4.Message);

        var s5 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked);
        check("Ally: cloud mais recente -> restaura", s5.Action == SyncAction.Restored && ally.ReadSave() == "A2", s5.Action + " " + s5.Message);

        // Conflito: as duas máquinas jogaram sem sincronizar.
        pc.WriteSave("A3", 20);
        ally.WriteSave("B3", 30);
        var s6 = await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        check("PC envia A3", s6.Action == SyncAction.Uploaded, s6.Action + " " + s6.Message);

        var s7 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked);
        check("Ally: conflito detetado", s7.Action == SyncAction.Conflict, s7.Action + " " + s7.Message);
        check("em conflito nada é sobrescrito", ally.ReadSave() == "B3");

        var s8 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked, ConflictChoice.KeepCloud);
        check("resolver com --keep-cloud restaura", s8.Action == SyncAction.Restored && ally.ReadSave() == "A3", s8.Action + " " + s8.Message);
        var safety = ally.Manager.Store.List(game.Name).Where(s => s.Metadata.Reason == "pre-restore").ToList();
        check("o progresso perdido ficou num snapshot de segurança", safety.Count >= 1);

        // Conflito resolvido a favor do local.
        pc.WriteSave("A4", 40);
        ally.WriteSave("B4", 50);
        await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        var s9 = await ally.Sync.SyncGameAsync(game, ally.Ctx, tracked, ConflictChoice.KeepLocal);
        check("resolver com --keep-local envia", s9.Action == SyncAction.Uploaded, s9.Action + " " + s9.Message);
        var s10 = await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        check("PC recebe a versão da Ally", s10.Action == SyncAction.Restored && pc.ReadSave() == "B4", s10.Action + " " + s10.Message);

        // Retenção: a cloud não cresce para sempre.
        for (var i = 0; i < 6; i++)
        {
            pc.WriteSave("loop-" + i, 100 + i);
            await pc.Sync.SyncGameAsync(game, pc.Ctx, tracked);
        }
        var jsonCount = cloud.Files.Keys.Count(k => k.Name.EndsWith(".json"));
        var zipCount = cloud.Files.Keys.Count(k => k.Name.EndsWith(".zip"));
        check("cloud mantém só as últimas 3 versões", jsonCount == 3 && zipCount == 3, $"json={jsonCount} zip={zipCount}");
        var localNonSafety = pc.Manager.Store.List(game.Name).Count;
        check("PC não volta a descarregar versões antigas já podadas", localNonSafety <= 3 + 2, $"local={localNonSafety}");

        // ───────────── Descoberta numa máquina nova ─────────────
        Console.WriteLine("Máquina nova a descobrir backups");
        var remote = await pc.Sync.DiscoverRemoteGamesAsync();
        check("descoberta encontra o jogo com o nome verdadeiro (com acentos e ':')",
            remote.Count == 1 && remote[0].GameName == game.Name, string.Join(",", remote.Select(r => r.GameName)));

        var fresh = NewMachine(root, "NOVO", cloud, keep: 3);
        var s11 = await fresh.Sync.SyncGameAsync(game, fresh.Ctx, new TrackedGame { Name = game.Name });
        check("máquina nova replica o save mais recente", s11.Action == SyncAction.Restored && fresh.ReadSave() == "loop-5", s11.Action + " " + s11.Message);

        // ───────────── Jogo que depende da pasta de instalação ─────────────
        Console.WriteLine("Jogo com saves na pasta de instalação");
        var baseGame = new ManifestGame
        {
            Name = "Base Game",
            Files = { new ManifestFileRule { Path = "<base>/data", Save = true } },
        };
        var install = Path.Combine(root, "PC", "Games", "BaseGame");
        var pc2 = NewMachine(root, "PC2", cloud, installDir: install);
        Directory.CreateDirectory(Path.Combine(install, "data"));
        File.WriteAllText(Path.Combine(install, "data", "p.sav"), "BASE");
        var b1 = await pc2.Sync.SyncGameAsync(baseGame, pc2.Ctx, new TrackedGame { Name = "Base Game", InstallDir = install });
        check("PC2 envia saves da pasta do jogo", b1.Action == SyncAction.Uploaded, b1.Action + " " + b1.Message);

        var noInstall = NewMachine(root, "SEMJOGO", cloud);
        var b2 = await noInstall.Sync.SyncGameAsync(baseGame, noInstall.Ctx, new TrackedGame { Name = "Base Game" });
        check("sem o jogo instalado: fica pendente, sem rebentar", b2.Action == SyncAction.PendingInstall, b2.Action + " " + b2.Message);
        check("pendente não marca como sincronizado", !noInstall.Settings.SyncBases.ContainsKey("Base Game"));

        var withInstall = NewMachine(root, "ALLY2", cloud, installDir: Path.Combine(root, "ALLY2", "D", "Jogos", "BaseGame"));
        var b3 = await withInstall.Sync.SyncGameAsync(baseGame, withInstall.Ctx, new TrackedGame { Name = "Base Game" });
        check("com o jogo instalado noutra pasta: restaura lá",
            b3.Action == SyncAction.Restored &&
            File.ReadAllText(Path.Combine(root, "ALLY2", "D", "Jogos", "BaseGame", "data", "p.sav")) == "BASE",
            b3.Action + " " + b3.Message);

        // ───────────── OneDrive (HTTP simulado) ─────────────
        Console.WriteLine("OneDrive / Microsoft Graph (HTTP simulado)");
        var tokenCalls = new List<bool>();
        var handler = new FakeHandler();
        var http = new HttpClient(handler);
        var store = new OneDriveStore(http, (ct, force) => { tokenCalls.Add(force); return Task.FromResult("tok" + tokenCalls.Count); });

        handler.Responder = (req, n) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("page2"))
                return Json("{\"value\":[{\"name\":\"b.zip\",\"size\":5}]}");
            if (url.Contains("Nao%20Existe"))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return Json("{\"value\":[{\"name\":\"a.zip\",\"size\":10},{\"name\":\"sub\",\"folder\":{},\"size\":0}]," +
                        "\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/page2\"}");
        };

        var listed = await store.ListFilesAsync("Cloud Game: Edição");
        check("listar ficheiros segue a paginação e ignora pastas", listed.Select(f => f.Name).SequenceEqual(new[] { "a.zip", "b.zip" }));
        check("nome da pasta é codificado no URL", handler.Log[0].Url.Contains("Cloud%20Game%3A%20Edi%C3%A7%C3%A3o"), handler.Log[0].Url);
        check("pedido leva o token Bearer", handler.Log[0].Auth == "tok1");
        check("pasta inexistente devolve lista vazia", (await store.ListFilesAsync("Nao Existe")).Count == 0);

        handler.Log.Clear();
        tokenCalls.Clear();
        handler.Responder = (req, n) => n == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
        var downloaded = await store.DownloadAsync("Jogo", "x.zip");
        check("token expirado: renova e repete uma vez", handler.Log.Count == 2 && tokenCalls.SequenceEqual(new[] { false, true }) && downloaded.Length == 3);

        handler.Log.Clear();
        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.OK);
        await store.UploadAsync("Jogo", "a b.zip", new byte[] { 9 });
        check("upload usa PUT no caminho da pasta da app", handler.Log[0].Method == HttpMethod.Put &&
              handler.Log[0].Url.StartsWith("https://graph.microsoft.com/v1.0/me/drive/special/approot:/Jogo/a%20b.zip:/content"), handler.Log[0].Url);

        handler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden)
        { Content = new StringContent("{\"error\":{\"message\":\"Sem permissão\"}}") };
        var failed = false;
        try { await store.UploadAsync("Jogo", "a.zip", new byte[] { 1 }); }
        catch (CloudException ex) { failed = ex.Message.Contains("403") && ex.Message.Contains("Sem permissão"); }
        check("erros do Graph viram mensagens legíveis", failed);

        // ───────────── Login (PKCE e renovação) ─────────────
        Console.WriteLine("Login Microsoft (PKCE)");
        var (verifier, challenge) = MicrosoftAuth.CreatePkce();
        var expected = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        check("PKCE: challenge = SHA256(verifier) em base64url", challenge == expected && verifier.Length >= 43);

        var authHandler = new FakeHandler();
        var auth = new MicrosoftAuth(new HttpClient(authHandler), "client-123");
        var authUrl = auth.BuildAuthorizeUrl("http://localhost:5000/", challenge, "xyz");
        check("URL de login tem client, S256, scope da pasta da app e offline_access",
            authUrl.Contains("client_id=client-123") && authUrl.Contains("code_challenge_method=S256") &&
            authUrl.Contains("Files.ReadWrite.AppFolder") && authUrl.Contains("offline_access") && authUrl.Contains("state=xyz"));
        check("não pede acesso a todo o OneDrive", !authUrl.Contains("Files.ReadWrite.All") && !authUrl.Contains("Files.ReadWrite%20"));

        authHandler.Responder = (req, _) => Json("{\"access_token\":\"AT\",\"refresh_token\":\"RT2\",\"expires_in\":3600}");
        var tokens = await auth.RefreshAsync("RT1");
        check("renovação devolve novos tokens", tokens.AccessToken == "AT" && tokens.RefreshToken == "RT2" && tokens.ExpiresUtc > DateTime.UtcNow.AddMinutes(50));

        authHandler.Responder = (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
        { Content = new StringContent("{\"error\":\"invalid_grant\",\"error_description\":\"Token expirado\\r\\nTrace ID: abc\"}") };
        var code = "";
        try { await auth.RefreshAsync("RT1"); } catch (AuthException ex) { code = ex.ErrorCode ?? ""; }
        check("erros de login trazem o código do servidor", code == "invalid_grant");

        // Sessão: guarda e reutiliza o refresh token.
        var tokenFile = Path.Combine(root, "token.bin");
        var tokenStore = new TokenStore(tokenFile);
        tokenStore.Save("RT-secreto");
        check("refresh token guardado e lido de volta", tokenStore.Load() == "RT-secreto");
        if (!OperatingSystem.IsWindows())
            check("(neste sistema o token não é cifrado; no Windows usa DPAPI)", true);
        else
            check("token está cifrado no disco (DPAPI)", !Encoding.UTF8.GetString(File.ReadAllBytes(tokenFile)).Contains("RT-secreto"));

        authHandler.Responder = (_, _) => Json("{\"access_token\":\"AT-novo\",\"refresh_token\":\"RT-novo\",\"expires_in\":3600}");
        var session = new OneDriveSession(auth, tokenStore);
        var at = await session.GetAccessTokenAsync();
        check("sessão renova com o token guardado", at == "AT-novo");
        check("sessão guarda o refresh token mais recente", tokenStore.Load() == "RT-novo");
        session.Logout();
        check("logout apaga o token", !tokenStore.HasToken);

        var notLoggedIn = false;
        try { await session.GetAccessTokenAsync(); } catch (NotLoggedInException) { notLoggedIn = true; }
        check("sem token: pede login", notLoggedIn);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
