using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Cloud;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Manifest;
using GameSaveSync.Core.Ui;

namespace GameSaveSync.SmokeTests;

internal static class UiTests
{
    private static byte[] FakeJpeg()
    {
        var b = new byte[1200];
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
        new Random(7).NextBytes(b.AsSpan(4));
        return b;
    }

    private sealed class ArtHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Contains("/apps/4242/library_600x900.jpg"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeJpeg()) });
            if (url.Contains("/apps/5555/"))      // "página de erro" HTML: não pode ser guardada como capa
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', 500)) });
            if (url.Contains("steamgriddb.com/api/v2/search"))
                return Task.FromResult(Json("{\"success\":true,\"data\":[{\"id\":99,\"name\":\"Grid Game\"}]}"));
            if (url.Contains("steamgriddb.com/api/v2/grids/game/99"))
                return Task.FromResult(Json("{\"success\":true,\"data\":[{\"url\":\"https://cdn2.steamgriddb.com/grid/x.png\"}]}"));
            if (url.Contains("cdn2.steamgriddb.com"))
            {
                var png = new byte[800]; png[0] = 0x89; png[1] = 0x50; png[2] = 0x4E; png[3] = 0x47;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(png) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class ManifestHandler : HttpMessageHandler
    {
        public volatile bool Fail = true;
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Fail) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            const string yaml = "---\n\"Jogo Um\":\n  files:\n    \"<winDocuments>/Um\":\n      tags:\n        - save\n" +
                                "\"Jogo Dois\":\n  files:\n    \"<winDocuments>/Dois\":\n      tags:\n        - save\n";
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(yaml, Encoding.UTF8, "text/plain") };
            resp.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"");
            return Task.FromResult(resp);
        }
    }

    public static async Task RunAsync(CheckFn check, string root)
    {
        root = Path.Combine(root, "ui");
        Directory.CreateDirectory(root);

        // ───────────── Capas ─────────────
        Console.WriteLine("Capas dos jogos");
        var artHandler = new ArtHandler();
        var gridKey = (string?)null;
        var art = new ArtService(Path.Combine(root, "art"), new HttpClient(artHandler), () => gridKey);

        var steamGame = new ManifestGame { Name = "Jogo: Edição/Especial", SteamId = 4242 };
        var img1 = await art.GetAsync(steamGame);
        check("capa de jogo Steam obtida da CDN", img1 is { ContentType: "image/jpeg" } && img1.Data.Length == 1200);
        var callsAfterFirst = artHandler.Calls;
        var img2 = await art.GetAsync(steamGame);
        check("segunda vez vem da cache (sem pedidos de rede)", img2 is not null && artHandler.Calls == callsAfterFirst);
        check("nome com caracteres inválidos não parte a cache", Directory.GetFiles(Path.Combine(root, "art"), "*.jpg").Length == 1);

        var htmlErr = await art.GetAsync(new ManifestGame { Name = "Página de erro", SteamId = 5555 });
        check("resposta que não é imagem é recusada", htmlErr is null);
        var before = artHandler.Calls;
        await art.GetAsync(new ManifestGame { Name = "Página de erro", SteamId = 5555 });
        check("falhas ficam em cache durante uns dias (não insiste)", artHandler.Calls == before);

        var noArt = await art.GetAsync(new ManifestGame { Name = "Sem capa" });
        check("sem ID Steam nem chave: sem capa (a interface mostra as iniciais)", noArt is null);

        gridKey = "chave-teste";
        var grid = await art.GetAsync(new ManifestGame { Name = "Grid Game" });
        check("com chave SteamGridDB procura a capa por nome", grid is { ContentType: "image/png" });

        // ───────────── Servidor da interface ─────────────
        Console.WriteLine("Interface local (API)");
        var paths = new AppPaths(Path.Combine(root, "data"));
        Directory.CreateDirectory(paths.DataDir);
        var settingsStore = new SettingsStore(paths);
        settingsStore.Save(new UserSettings { BackupRoot = Path.Combine(root, "backups"), MaxSnapshotsPerGame = 5 });

        var installDir = Path.Combine(root, "games", "UiGame");
        Directory.CreateDirectory(Path.Combine(installDir, "saves"));
        File.WriteAllText(Path.Combine(installDir, "saves", "slot1.sav"), "UI-1");

        var uiGame = new ManifestGame
        {
            Name = "Ui Game",
            SteamId = 4242,
            Files = { new ManifestFileRule { Path = "<base>/saves", Save = true } },
        };
        var otherGame = new ManifestGame { Name = "Jogo Da Cloud", Files = { new ManifestFileRule { Path = "<base>/s", Save = true } } };
        var db = new ManifestDatabase(new ManifestCache { Games = { uiGame, otherGame } });

        var fakeCloud = new FakeCloudStore();
        var running = new List<string>();
        var games = new GameService(paths, settingsStore, () => db, () => fakeCloud, () => null, () => running.ToList(), remoteRefreshInterval: TimeSpan.FromMilliseconds(150));

        var http = new HttpClient(artHandler);
        var cloudAccess = new CloudAccess(paths, settingsStore, http);
        var syncRequests = 0;
        var server = UiServer.TryStart(0, games, cloudAccess, art, settingsStore, paths, () => Interlocked.Increment(ref syncRequests));
        check("servidor local arranca", server is not null);
        if (server is null) return;

        using (server)
        using (var client = new HttpClient { BaseAddress = new Uri(server.Url) })
        {
            async Task<(HttpStatusCode Status, JsonElement Body)> Post(string path, object? body, bool token = true, string? origin = null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
                if (token) req.Headers.Add("X-GSS-Token", server.Token);
                if (origin is not null) req.Headers.Add("Origin", origin);
                using var resp = await client.SendAsync(req);
                var text = await resp.Content.ReadAsStringAsync();
                JsonElement el = default;
                try { el = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
                return (resp.StatusCode, el);
            }

            async Task<JsonElement> Get(string path) =>
                JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.Clone();

            // Página e segurança
            using (var pageResp = await client.GetAsync("/"))
            {
                var html = await pageResp.Content.ReadAsStringAsync();
                check("página principal é servida", pageResp.StatusCode == HttpStatusCode.OK && html.Contains("GameSaveSync"));
                check("o token vem embutido na página (para os pedidos de ação)", html.Contains(server.Token) && !html.Contains("{{TOKEN}}"));
                check("política de segurança bloqueia recursos externos",
                    pageResp.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.First().Contains("default-src 'self'"));
            }

            // Ícones da aplicação (o Edge usa-os na janela e na barra de tarefas)
            var iconBytes = await client.GetByteArrayAsync("/icon.png");
            check("/icon.png devolve um PNG", iconBytes.Length > 1000 && iconBytes[0] == 0x89 && iconBytes[1] == 0x50 && iconBytes[2] == 0x4E);
            var icoBytes = await client.GetByteArrayAsync("/favicon.ico");
            check("/favicon.ico devolve um ícone válido", icoBytes.Length > 500 && icoBytes[0] == 0 && icoBytes[1] == 0 && icoBytes[2] == 1 && icoBytes[3] == 0);
            var logoBytes = await client.GetByteArrayAsync("/logo.png");
            var emblemBytes = await client.GetByteArrayAsync("/emblem.png");
            check("logo e emblema são servidos", logoBytes.Length > 1000 && logoBytes[1] == 0x50 && emblemBytes.Length > 1000 && emblemBytes[1] == 0x50);
            foreach (var font in new[] { "press-start-2p", "vt323" })
            {
                using var fontResp = await client.GetAsync($"/fonts/{font}.woff2");
                var fontBytes = await fontResp.Content.ReadAsByteArrayAsync();
                check($"fonte {font} é servida como woff2", fontResp.StatusCode == HttpStatusCode.OK && fontResp.Content.Headers.ContentType?.MediaType == "font/woff2"
                      && fontBytes.Length > 3000 && fontBytes[0] == 'w' && fontBytes[1] == 'O' && fontBytes[2] == 'F' && fontBytes[3] == '2');
            }
            using (var badFont = await client.GetAsync("/fonts/../../secret.txt"))
                check("caminhos de ficheiros fora da lista não são servidos", badFont.StatusCode == HttpStatusCode.NotFound || badFont.StatusCode == HttpStatusCode.BadRequest);
            var pageHtml = await client.GetStringAsync("/");
            check("a página usa as fontes locais (sem CDN)", pageHtml.Contains("/fonts/vt323.woff2") && !pageHtml.Contains("fonts.googleapis"));
            check("a página declara o ícone", (await client.GetStringAsync("/")).Contains("href=\"/icon.png\""));

            var noToken = await Post("/api/untrack", new { name = "x" }, token: false);
            check("ação sem token é recusada (403)", noToken.Status == HttpStatusCode.Forbidden);
            var badOrigin = await Post("/api/untrack", new { name = "x" }, origin: "https://evil.example");
            check("ação vinda de outro site é recusada (403)", badOrigin.Status == HttpStatusCode.Forbidden);

            // Ligação própria para este pedido: o servidor de testes do .NET em Linux deixa a ligação num estado estranho
            // depois de recusar um Host desconhecido (no Windows, o http.sys responde 400 sozinho).
            using (var evilClient = new HttpClient { BaseAddress = new Uri(server.Url) })
            using (var evil = new HttpRequestMessage(HttpMethod.Get, "/api/state"))
            {
                evil.Headers.Host = "evil.example";
                evil.Headers.ConnectionClose = true;
                using var evilResp = await evilClient.SendAsync(evil);
                var evilBody = await evilResp.Content.ReadAsStringAsync();
                check("pedido com Host de outro site é recusado", evilResp.StatusCode != HttpStatusCode.OK || !evilBody.Contains("machine"));
            }

            // Estado inicial
            var st0 = await Get("/api/state");
            check("estado inclui máquina, cloud e manifesto", st0.GetProperty("machine").GetString()!.Length > 0 &&
                  st0.GetProperty("manifest").GetProperty("games").GetInt32() == 2);
            check("sem ID da aplicação: a interface é avisada", !st0.GetProperty("cloud").GetProperty("hasClientId").GetBoolean());
            check("sem jogos ainda", st0.GetProperty("cards").GetArrayLength() == 0);

            // Definições
            var badId = await Post("/api/settings", new { cloudClientId = "isto-nao-e-um-guid" });
            check("ID da aplicação inválido é recusado (400)", badId.Status == HttpStatusCode.BadRequest);
            var goodId = await Post("/api/settings", new { cloudClientId = "11111111-2222-3333-4444-555555555555", steamGridDbKey = "abc" });
            check("definições válidas são guardadas", goodId.Status == HttpStatusCode.OK &&
                  settingsStore.Load().CloudClientId == "11111111-2222-3333-4444-555555555555" &&
                  settingsStore.Load().SteamGridDbApiKey == "abc");
            check("a chave SteamGridDB nunca volta nas respostas", !(await client.GetStringAsync("/api/state")).Contains("abc\""));

            // Marcar um jogo, backup, snapshots
            games.Track("Ui Game", installDir, null, "Steam");
            var bk = await Post("/api/backup", new { name = "Ui Game" });
            check("backup pela API", bk.Status == HttpStatusCode.OK && bk.Body.GetProperty("status").GetString() == "Created");

            var snaps = await Get("/api/snapshots?name=" + Uri.EscapeDataString("Ui Game"));
            check("lista de versões", snaps.GetArrayLength() == 1 && snaps[0].GetProperty("items").GetInt32() == 1);

            var st1 = await Get("/api/state");
            var card = st1.GetProperty("cards").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Ui Game");
            check("cartão do jogo marcado (por sincronizar, com pasta e versão)",
                card.GetProperty("tracked").GetBoolean() && card.GetProperty("state").GetString() == "new" &&
                card.GetProperty("installed").GetBoolean() && card.GetProperty("snapshotCount").GetInt32() == 1);
            check("cartão traz o ID Steam para a capa", card.GetProperty("steamId").GetInt64() == 4242);
            check("cartão traz a plataforma de origem (para o indicador Steam/GOG/Epic)", card.GetProperty("source").GetString() == "Steam");

            // Sincronizar pela API (cloud simulada)
            var sync1 = await Post("/api/sync", new { name = "Ui Game", choice = "ask" });
            check("sincronizar pela API envia para a cloud", sync1.Body.GetProperty("action").GetString() == "Uploaded",
                sync1.Body.ToString());
            var st2 = await Get("/api/state");
            var card2 = st2.GetProperty("cards").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Ui Game");
            check("depois de sincronizar o estado é 'synced'", card2.GetProperty("state").GetString() == "synced");

            // Jogo aberto: nada é tocado
            running.Add("Ui Game");
            var syncRunning = await Post("/api/sync", new { name = "Ui Game", choice = "ask" });
            check("jogo aberto: sincronizar é recusado", syncRunning.Body.GetProperty("action").GetString() == "Failed");
            var bkRunning = await Post("/api/backup", new { name = "Ui Game" });
            check("jogo aberto: backup é recusado", bkRunning.Body.GetProperty("status").GetString() == "Failed");
            var snapId = snaps[0].GetProperty("id").GetString()!;
            var restRunning = await Post("/api/restore", new { name = "Ui Game", snapshotId = snapId });
            check("jogo aberto: restauro é recusado", restRunning.Body.GetProperty("aborted").GetBoolean());
            var st3 = await Get("/api/state");
            check("cartão mostra 'a jogar'",
                st3.GetProperty("cards").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Ui Game")
                   .GetProperty("state").GetString() == "running");
            running.Clear();

            // Restauro
            File.WriteAllText(Path.Combine(installDir, "saves", "slot1.sav"), "ESTRAGADO");
            var rest = await Post("/api/restore", new { name = "Ui Game", snapshotId = snapId });
            check("restauro pela API devolve o save", rest.Status == HttpStatusCode.OK && !rest.Body.GetProperty("aborted").GetBoolean() &&
                  File.ReadAllText(Path.Combine(installDir, "saves", "slot1.sav")) == "UI-1");
            var restBad = await Post("/api/restore", new { name = "Ui Game", snapshotId = "naoexiste" });
            check("versão inexistente dá erro legível (400)", restBad.Status == HttpStatusCode.BadRequest);

            // Língua: trocar para inglês muda a página, o estado e as mensagens; voltar a pt repõe tudo.
            var badLang = await Post("/api/settings", new { language = "fr" });
            check("língua inválida é recusada (400)", badLang.Status == HttpStatusCode.BadRequest);

            var pageBefore = await client.GetStringAsync("/");
            check("por defeito a página vem em português", pageBefore.Contains("const LANG = \"pt\" === \"en\"") && pageBefore.Contains("<html lang=\"pt\">"));

            var setEn = await Post("/api/settings", new { language = "en" });
            check("trocar para inglês é aceite e fica guardado", setEn.Status == HttpStatusCode.OK && settingsStore.Load().Language == "en");
            var stEn = await Get("/api/state");
            check("o estado indica a língua efetiva", stEn.GetProperty("language").GetProperty("effective").GetString() == "en" &&
                  stEn.GetProperty("language").GetProperty("setting").GetString() == "en");
            var pageEn = await client.GetStringAsync("/");
            check("a página é servida em inglês", pageEn.Contains("const LANG = \"en\" === \"en\"") && pageEn.Contains("<html lang=\"en\">"));
            var cardEn = stEn.GetProperty("cards").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Ui Game");
            check("textos do servidor em inglês (estado do cartão)", cardEn.GetProperty("stateText").GetString()!.StartsWith("Synced"),
                  cardEn.GetProperty("stateText").GetString());
            var noGame = await Post("/api/sync", new { name = "Nao Existe", choice = "ask" });
            check("mensagens de resposta em inglês", noGame.Body.GetProperty("message").GetString() == "Nothing to do (is the game tracked?).");
            running.Add("Ui Game");
            var refusedEn = await Post("/api/backup", new { name = "Ui Game" });
            check("erros de jogo aberto em inglês", refusedEn.Body.GetProperty("error").GetString() == "The game is running: close it before backing up.");
            running.Clear();
            var noToken2 = await Post("/api/untrack", new { name = "x" }, token: false);
            check("erros de segurança também em inglês", noToken2.Body.GetProperty("error").GetString() == "Request not authorized.");

            await Post("/api/settings", new { language = "pt" });
            var stPt = await Get("/api/state");
            check("voltar a português repõe os textos", stPt.GetProperty("language").GetProperty("effective").GetString() == "pt" &&
                  stPt.GetProperty("cards").EnumerateArray().First(c => c.GetProperty("name").GetString() == "Ui Game")
                      .GetProperty("stateText").GetString()!.StartsWith("Sincronizado"));

            // Jogo só na cloud (guardado por outra máquina)
            var other = CloudTests.NewMachine(Path.Combine(root, "outra"), "ALLY", fakeCloud);
            var otherDir = Path.Combine(root, "outra", "ALLY", "g");
            Directory.CreateDirectory(Path.Combine(otherDir, "s"));
            File.WriteAllText(Path.Combine(otherDir, "s", "a.sav"), "DA-ALLY");
            var otherCtx = new GameSaveSync.Core.Paths.ResolveContext { Folders = other.Folders, InstallDir = otherDir };
            await other.Sync.SyncGameAsync(otherGame, otherCtx, new TrackedGame { Name = otherGame.Name, InstallDir = otherDir });

            JsonElement cloudCard = default;
            var found = false;
            for (var i = 0; i < 40 && !found; i++)   // a descoberta corre em segundo plano
            {
                var s = await Get("/api/state");
                foreach (var c in s.GetProperty("cards").EnumerateArray())
                    if (c.GetProperty("name").GetString() == "Jogo Da Cloud") { cloudCard = c; found = true; }
                if (!found) await Task.Delay(100);
            }
            check("jogo guardado por outra máquina aparece como 'na cloud'", found && cloudCard.GetProperty("state").GetString() == "cloud");
            check("mostra de que máquina veio", found && cloudCard.GetProperty("lastMachine").GetString() == "ALLY");

            // Pedidos de ação
            var sa = await Post("/api/sync-all", new { });
            check("'sincronizar tudo' pede ao motor uma ronda", sa.Status == HttpStatusCode.Accepted && syncRequests == 1);

            var un = await Post("/api/untrack", new { name = "Ui Game" });
            check("deixar de acompanhar pela API", un.Status == HttpStatusCode.OK && !settingsStore.Load().TrackedGames.ContainsKey("Ui Game"));

            // Capas pelo servidor
            using (var artResp = await client.GetAsync("/art?name=" + Uri.EscapeDataString("Ui Game")))
                check("endpoint de capas devolve a imagem", artResp.StatusCode == HttpStatusCode.OK &&
                      artResp.Content.Headers.ContentType?.MediaType == "image/jpeg");
            gridKey = null; // sem chave, um jogo sem ID Steam não tem capa
            using (var noArtResp = await client.GetAsync("/art?name=" + Uri.EscapeDataString("Jogo Da Cloud")))
                check("jogo sem capa: 404 (a interface usa as iniciais)", noArtResp.StatusCode == HttpStatusCode.NotFound);
        }

        // ───────────── O agente serve a interface ─────────────
        Console.WriteLine("Agente com interface");
        var agentPaths = new AppPaths(Path.Combine(root, "agentui"));
        Directory.CreateDirectory(agentPaths.DataDir);
        var agentLog = new MemoryLog();
        var agentTask = Task.Run(() => AgentHost.RunAsync(agentPaths, agentLog, CancellationToken.None,
            hostOptions: new AgentHostOptions { UiPort = 0, AutoManifest = false }));

        string? url = null;
        for (var i = 0; i < 50 && url is null; i++)
        {
            url = AgentStatus.TryLoad(agentPaths)?.UiUrl;
            if (url is null) await Task.Delay(100);
        }
        check("agente publica o endereço da interface no estado", url is not null);
        if (url is not null)
        {
            using var c2 = new HttpClient { BaseAddress = new Uri(url) };
            var state = JsonDocument.Parse(await c2.GetStringAsync("/api/state")).RootElement;
            check("a interface do agente responde", state.GetProperty("cloud").GetProperty("problem").GetString()!.Length > 0);
        }
        AgentHost.RequestStop(agentPaths);
        var ended = await Task.WhenAny(agentTask, Task.Delay(6000)) == agentTask;
        check("agente pára e fecha a interface", ended && await WaitGone(url));

        await NewMachineAsync(check, root);
    }

    private static async Task NewMachineAsync(CheckFn check, string root)
    {
        Console.WriteLine("Máquina nova (só o gss-agent.exe)");
        var paths = new AppPaths(Path.Combine(root, "newmachine"));
        Directory.CreateDirectory(paths.DataDir);
        var handler = new ManifestHandler();
        var task = Task.Run(() => AgentHost.RunAsync(paths, new MemoryLog(), CancellationToken.None,
            http: new HttpClient(handler), hostOptions: new AgentHostOptions { UiPort = 0 }));

        string? url = null;
        for (var i = 0; i < 80 && url is null; i++)
        {
            url = AgentStatus.TryLoad(paths)?.UiUrl;
            if (url is null) await Task.Delay(100);
        }
        check("o agente numa máquina nova arranca", url is not null);
        if (url is null) return;

        using var client = new HttpClient { BaseAddress = new Uri(url) };
        async Task<JsonElement> State() => JsonDocument.Parse(await client.GetStringAsync("/api/state")).RootElement.Clone();

        JsonElement manifest = default;
        for (var i = 0; i < 60; i++)
        {
            manifest = (await State()).GetProperty("manifest");
            if (manifest.GetProperty("state").GetString() == "error") break;
            await Task.Delay(100);
        }
        check("sem rede: a interface é avisada de que falta a base de dados",
            manifest.GetProperty("state").GetString() == "error" && manifest.GetProperty("games").GetInt32() == 0 &&
            manifest.GetProperty("message").GetString()!.Contains("Não consegui descarregar"));

        // Volta a rede e o utilizador carrega em «Tentar de novo».
        handler.Fail = false;
        var page = await client.GetStringAsync("/");
        var token = System.Text.RegularExpressions.Regex.Match(page, "const TOKEN = \"([0-9A-F]+)\"").Groups[1].Value;
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/manifest/refresh") { Content = JsonContent.Create(new { }) })
        {
            req.Headers.Add("X-GSS-Token", token);
            using var resp = await client.SendAsync(req);
            check("«Tentar de novo» é aceite", resp.StatusCode == HttpStatusCode.Accepted);
        }

        for (var i = 0; i < 80; i++)
        {
            manifest = (await State()).GetProperty("manifest");
            if (manifest.GetProperty("games").GetInt32() > 0) break;
            await Task.Delay(100);
        }
        check("a base de dados descarrega-se sozinha e a interface vê os jogos",
            manifest.GetProperty("games").GetInt32() == 2 && manifest.GetProperty("state").GetString() == "ok");
        check("fica guardada no disco para as próximas vezes", File.Exists(paths.ManifestCacheFile));

        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/autostart") { Content = JsonContent.Create(new { enabled = true }) })
        {
            req.Headers.Add("X-GSS-Token", token);
            using var resp = await client.SendAsync(req);
            check("arranque com o Windows só a partir do gss-agent.exe (aqui recusa)", resp.StatusCode == HttpStatusCode.BadRequest);
        }
        var st = await State();
        check("a interface sabe que o arranque automático não está disponível aqui", !st.GetProperty("autostart").GetProperty("supported").GetBoolean());

        AgentHost.RequestStop(paths);
        await Task.WhenAny(task, Task.Delay(6000));
    }

    private static async Task<bool> WaitGone(string? url)
    {
        if (url is null) return false;
        using var c = new HttpClient { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(1) };
        for (var i = 0; i < 20; i++)
        {
            try { await c.GetStringAsync("/api/state"); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return true; }
            await Task.Delay(100);
        }
        return false;
    }

    private sealed class MemoryLog : IAgentLog
    {
        public void Write(string level, string message) { }
    }
}
