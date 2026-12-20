using System.Globalization;

namespace GameSaveSync.Core.Util;

/// <summary>
/// Textos da aplicação em português (pt) e inglês (en). A língua escolhe-se nas definições
/// ("pt", "en" ou "auto" = a do Windows). A linha de comandos mantém o português.
/// </summary>
public static class Loc
{
    private static volatile string _language = "pt";

    /// <summary>Língua em uso: "pt" ou "en".</summary>
    public static string Language
    {
        get => _language;
        set => _language = value == "en" ? "en" : "pt";
    }

    public static bool IsValidSetting(string? setting) => setting is "pt" or "en" or "auto";

    /// <summary>Converte a definição ("pt", "en", "auto") na língua efetiva.</summary>
    public static string Effective(string? setting) => setting switch
    {
        "en" => "en",
        "auto" => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("pt", StringComparison.OrdinalIgnoreCase) ? "pt" : "en",
        _ => "pt",
    };

    public static void Apply(string? setting) => Language = Effective(setting);

    public static string T(string key, params object[] args)
    {
        if (!Table.TryGetValue(key, out var entry)) return key;
        var format = _language == "en" ? entry.En : entry.Pt;
        return args.Length == 0 ? format : string.Format(CultureInfo.InvariantCulture, format, args);
    }

    internal static IReadOnlyDictionary<string, (string Pt, string En)> All => Table;

    private static readonly Dictionary<string, (string Pt, string En)> Table = new()
    {
        // ── Geral ──
        ["ago.now"] = ("agora mesmo", "just now"),
        ["ago.min"] = ("há {0} min", "{0} min ago"),
        ["ago.hour"] = ("há {0} h", "{0} h ago"),
        ["ago.day"] = ("há {0} d", "{0} d ago"),
        ["err.notfound"] = ("Não encontrado.", "Not found."),
        ["err.method"] = ("Método não permitido.", "Method not allowed."),
        ["err.host"] = ("Host inválido.", "Invalid host."),
        ["err.unauthorized"] = ("Pedido não autorizado.", "Request not authorized."),
        ["err.ui.missing"] = ("Interface não encontrada.", "Interface not found."),
        ["err.clientid"] = ("O ID da aplicação tem de ter o formato 00000000-0000-0000-0000-000000000000.",
            "The application ID must look like 00000000-0000-0000-0000-000000000000."),
        ["err.language"] = ("Língua inválida.", "Invalid language."),
        ["err.autostart"] = ("O arranque com o Windows só pode ser alterado a partir do gss-agent.exe (no Windows).",
            "Starting with Windows can only be changed from gss-agent.exe (on Windows)."),
        ["err.autostart.windows"] = ("O Windows não deixou alterar o arranque automático: {0}",
            "Windows didn't allow changing automatic startup: {0}"),

        // ── Jogos ──
        ["game.unknown"] = ("Jogo desconhecido.", "Unknown game."),
        ["game.version.notfound"] = ("Versão não encontrada.", "Version not found."),
        ["game.running.sync"] = ("O jogo está aberto: fecha-o antes de sincronizar.", "The game is running: close it before syncing."),
        ["game.running.backup"] = ("O jogo está aberto: fecha-o antes de fazer backup.", "The game is running: close it before backing up."),
        ["game.running.restore"] = ("O jogo está aberto: fecha-o antes de restaurar.", "The game is running: close it before restoring."),
        ["manifest.missing"] = ("Ainda não há manifesto de jogos.", "There is no game database yet."),
        ["manifest.missing.cli"] = ("Ainda não há manifesto de jogos (gss manifest update).", "There is no game database yet (gss manifest update)."),
        ["cloud.notconfigured"] = ("Cloud não configurada.", "Cloud not configured."),
        ["busy.sync"] = ("A sincronizar…", "Syncing…"),
        ["busy.backup"] = ("A fazer backup…", "Backing up…"),
        ["busy.restore"] = ("A restaurar…", "Restoring…"),
        ["state.running"] = ("A jogar — sincronização em pausa", "Playing — sync paused"),
        ["state.conflict"] = ("Conflito: as duas máquinas mudaram", "Conflict: both machines changed"),
        ["state.pending"] = ("Instala o jogo para trazer os saves", "Install the game to bring the saves"),
        ["state.cloud"] = ("Guardado na cloud", "Stored in the cloud"),
        ["state.untracked"] = ("Só backups locais", "Local backups only"),
        ["state.new"] = ("Ainda não sincronizado", "Not synced yet"),
        ["state.synced"] = ("Sincronizado {0}", "Synced {0}"),
        ["sync.nothing.untracked"] = ("Nada a fazer (o jogo está marcado?).", "Nothing to do (is the game tracked?)."),
        ["sync.nothing"] = ("Nada a fazer.", "Nothing to do."),

        // ── Sincronização ──
        ["sync.none"] = ("Sem saves aqui nem na cloud.", "No saves here or in the cloud."),
        ["sync.insync"] = ("Já está sincronizado.", "Already in sync."),
        ["sync.uploaded"] = ("Enviado para a cloud.", "Uploaded to the cloud."),
        ["sync.uploaded.items"] = ("Enviado para a cloud ({0} itens).", "Uploaded to the cloud ({0} items)."),
        ["sync.nothing.upload"] = ("Sem saves para enviar.", "No saves to upload."),
        ["sync.backupfailed"] = ("Falhou o backup local: {0}", "Local backup failed: {0}"),
        ["sync.conflict"] = ("Conflito: os saves aqui e na cloud (última versão de {0}, {1}) são diferentes. Usa --keep-local ou --keep-cloud.",
            "Conflict: the saves here and in the cloud (latest version from {0}, {1}) are different. Use --keep-local or --keep-cloud."),
        ["sync.pending"] = ("Há saves na cloud, mas não os consegui colocar aqui (o jogo está instalado e marcado?). {0}",
            "There are saves in the cloud, but I couldn't put them here (is the game installed and tracked?). {0}"),
        ["sync.restored"] = ("Restaurado da cloud (versão de {0}, {1}){2}.", "Restored from the cloud (version from {0}, {1}){2}."),
        ["sync.restored.skipped"] = (" ({0} ignorado(s))", " ({0} skipped)"),

        // ── Backup e restauro ──
        ["backup.unreadable"] = ("Não foi possível ler '{0}': {1}", "Couldn't read '{0}': {1}"),
        ["backup.registry.skipped"] = ("Chave de registo ignorada: {0}", "Registry key skipped: {0}"),
        ["restore.unknownfolder"] = ("'{0}': a pasta <{1}> não é conhecida nesta máquina (o jogo está instalado?).",
            "'{0}': the <{1}> folder is not known on this machine (is the game installed?)."),
        ["restore.unsafe"] = ("Caminho inseguro ignorado: {0}", "Unsafe path ignored: {0}"),
        ["restore.missingentry"] = ("Entrada em falta no backup: {0}", "Entry missing from the backup: {0}"),
        ["restore.corrupt"] = ("'{0}': o conteúdo no backup está corrompido (hash diferente).", "'{0}': the content in the backup is corrupted (hash mismatch)."),
        ["restore.ioerror"] = ("'{0}': {1} (o jogo está a correr?)", "'{0}': {1} (is the game running?)"),
        ["restore.registry"] = ("Não foi possível restaurar a chave de registo {0}.", "Couldn't restore the registry key {0}."),
        ["restore.safetyfailed"] = ("Falhou o backup de segurança dos saves atuais; restauro cancelado: {0}",
            "The safety backup of the current saves failed; restore cancelled: {0}"),

        // ── Cloud e login ──
        ["cloud.problem.noclient"] = ("Falta o ID da aplicação Microsoft (gss config cloud-client-id).", "The Microsoft application ID is missing (gss config cloud-client-id)."),
        ["cloud.problem.nologin"] = ("Sem sessão iniciada (gss cloud login).", "Not signed in (gss cloud login)."),
        ["cloud.login.noclient"] = ("Falta o ID da aplicação Microsoft.", "The Microsoft application ID is missing."),
        ["cloud.notloggedin"] = ("Sem sessão iniciada. Corre: gss cloud login", "Not signed in. Run: gss cloud login"),
        ["token.dpapi"] = ("Não foi possível cifrar o token (DPAPI).", "Couldn't encrypt the token (DPAPI)."),
        ["auth.timeout"] = ("Tempo esgotado à espera do login no browser.", "Timed out waiting for the browser sign-in."),
        ["auth.invalid"] = ("Resposta de login inválida.", "Invalid sign-in response."),
        ["auth.denied"] = ("Login recusado: {0}", "Sign-in denied: {0}"),
        ["auth.devicecode"] = ("Abre {0} (no telemóvel ou noutro PC) e escreve o código: {1}", "Open {0} (on your phone or another PC) and enter the code: {1}"),
        ["auth.expired"] = ("O código expirou. Tenta de novo.", "The code expired. Try again."),
        ["auth.error"] = ("Erro {0}", "Error {0}"),
        ["auth.servererror"] = ("Erro {0} no servidor de login.", "Error {0} from the sign-in server."),
        ["auth.page.ok.title"] = ("Sessão iniciada ✔", "Signed in ✔"),
        ["auth.page.ok.text"] = ("Já podes fechar esta janela e voltar ao GameSaveSync.", "You can close this window and go back to GameSaveSync."),
        ["auth.page.fail.title"] = ("Não foi possível iniciar sessão", "Couldn't sign in"),
        ["auth.page.fail.text"] = ("Volta ao GameSaveSync para ver o motivo.", "Go back to GameSaveSync to see why."),
        ["onedrive.toolarge"] = ("'{0}' é demasiado grande para envio simples ({1} MB).", "'{0}' is too large for a simple upload ({1} MB)."),
        ["onedrive.failed"] = ("OneDrive: falhou ao {0} ({1}). {2}", "OneDrive: failed to {0} ({1}). {2}"),
        ["onedrive.act.upload"] = ("enviar {0}", "upload {0}"),
        ["onedrive.act.download"] = ("descarregar {0}", "download {0}"),
        ["onedrive.act.delete"] = ("apagar {0}", "delete {0}"),
        ["onedrive.act.list"] = ("listar ficheiros", "list files"),

        // ── Base de dados de jogos ──
        ["manifest.first"] = ("A descarregar a base de dados de jogos (só na primeira vez; são uns 18 MB)…", "Downloading the game database (first time only; about 18 MB)…"),
        ["manifest.check"] = ("A verificar atualizações da base de dados de jogos…", "Checking for game database updates…"),
        ["manifest.updated"] = ("Base de dados de jogos atualizada ({0} jogos).", "Game database updated ({0} games)."),
        ["manifest.uptodate"] = ("A base de dados de jogos já está atualizada.", "The game database is already up to date."),
        ["manifest.fail.first"] = ("Não consegui descarregar a base de dados de jogos ({0}). Vou tentar de novo daqui a pouco.",
            "I couldn't download the game database ({0}). I'll try again shortly."),
        ["manifest.fail.update"] = ("Não consegui atualizar a base de dados de jogos; continua a usar a versão guardada.",
            "I couldn't update the game database; still using the saved version."),

        // ── Agente, bandeja e notificações ──
        ["engine.started"] = ("Sincronização automática iniciada.", "Automatic sync started."),
        ["engine.stopped"] = ("Sincronização automática parada.", "Automatic sync stopped."),
        ["engine.gamestarted"] = ("{0} abriu: a sincronização deste jogo fica em pausa.", "{0} opened: syncing for this game is paused."),
        ["engine.gameexited"] = ("{0} fechou: a enviar os saves dentro de instantes.", "{0} closed: uploading the saves shortly."),
        ["engine.resumed"] = ("O PC acordou: a sincronizar.", "The PC woke up: syncing."),
        ["engine.failed"] = ("Não foi possível sincronizar ({0}). Nova tentativa mais tarde.", "Couldn't sync ({0}). Will retry later."),
        ["agent.already"] = ("Já existe um agente a correr.", "An agent is already running."),
        ["agent.started"] = ("Agente iniciado (PID {0}).", "Agent started (PID {0})."),
        ["agent.stopped"] = ("Agente parado.", "Agent stopped."),
        ["agent.ui.failed"] = ("Não consegui abrir a interface local.", "Couldn't open the local interface."),
        ["agent.ui.at"] = ("Interface em {0}", "Interface at {0}"),
        ["tray.active"] = ("Ícone na bandeja ativo.", "Tray icon active."),
        ["tray.failed"] = ("Não consegui criar o ícone da bandeja.", "Couldn't create the tray icon."),
        ["tray.unavailable"] = ("Ícone da bandeja indisponível: {0}", "Tray icon unavailable: {0}"),
        ["tray.open"] = ("Abrir GameSaveSync", "Open GameSaveSync"),
        ["tray.sync"] = ("Sincronizar agora", "Sync now"),
        ["tray.quit"] = ("Sair", "Quit"),
        ["notify.conflict.title"] = ("Conflito de saves", "Save conflict"),
        ["notify.conflict.text"] = ("{0}: as duas máquinas mudaram. Abre o GameSaveSync para resolver.", "{0}: both machines changed. Open GameSaveSync to resolve it."),
        ["notify.restored.title"] = ("Save atualizado", "Save updated"),
        ["notify.restored.text"] = ("{0}: trouxe o save mais recente da cloud.", "{0}: brought the latest save from the cloud."),
    };
}
