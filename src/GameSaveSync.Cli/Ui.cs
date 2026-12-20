namespace GameSaveSync.Cli;

internal static class Ui
{
    public static void Write(string text, ConsoleColor? color = null)
    {
        if (color is null) { Console.Write(text); return; }
        var old = Console.ForegroundColor;
        Console.ForegroundColor = color.Value;
        Console.Write(text);
        Console.ForegroundColor = old;
    }

    public static void Line(string text = "", ConsoleColor? color = null)
    {
        Write(text, color);
        Console.WriteLine();
    }

    public static void Ok(string text) => Line("✔ " + text, ConsoleColor.Green);
    public static void Warn(string text) => Line("! " + text, ConsoleColor.Yellow);
    public static void Error(string text) => Line("✘ " + text, ConsoleColor.Red);
    public static void Dim(string text) => Line(text, ConsoleColor.DarkGray);
    public static void Title(string text)
    {
        Line();
        Line(text, ConsoleColor.Cyan);
        Line(new string('─', Math.Min(text.Length, 80)), ConsoleColor.DarkCyan);
    }

    public static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    public static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public static bool Confirm(string question, bool defaultYes)
    {
        Write($"{question} {(defaultYes ? "[S/n]" : "[s/N]")} ");
        var answer = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(answer)) return defaultYes;
        return answer is "s" or "sim" or "y" or "yes";
    }

    public static int UnknownCommand(string command)
    {
        Error($"Comando desconhecido: {command}");
        Line("Usa 'gss help' para ver os comandos disponíveis.");
        return 1;
    }

    /// <summary>Interpreta seleções como "1,3,5-8", "todos" ou "nenhum". Devolve null se for inválido.</summary>
    public static HashSet<int>? ParseSelection(string? input, int max)
    {
        var result = new HashSet<int>();
        var text = (input ?? "").Trim().ToLowerInvariant();
        if (text is "" or "nenhum" or "none" or "n" or "0") return result;
        if (text is "todos" or "all" or "t" or "a")
        {
            for (var i = 1; i <= max; i++) result.Add(i);
            return result;
        }

        foreach (var part in text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var dash = part.IndexOf('-');
            if (dash > 0)
            {
                if (!int.TryParse(part[..dash], out var a) || !int.TryParse(part[(dash + 1)..], out var b)) return null;
                if (a > b) (a, b) = (b, a);
                for (var i = a; i <= b; i++)
                {
                    if (i < 1 || i > max) return null;
                    result.Add(i);
                }
            }
            else
            {
                if (!int.TryParse(part, out var n) || n < 1 || n > max) return null;
                result.Add(n);
            }
        }
        return result;
    }

    public static void PrintHelp()
    {
        Line("GameSaveSync (gss) — backup e restauro de saves de jogos", ConsoleColor.Cyan);
        Line("Aplicação criada com ajuda de IA. Backups locais, sincronização com o OneDrive e agente automático.");
        Line();
        Line("Primeiros passos:");
        Line("  gss setup                      Assistente: analisa o PC e deixa-te escolher que jogos guardar");
        Line();
        Line("Comandos:");
        Line("  manifest update [--force]      Descarrega/atualiza a base de dados de saves (Ludusavi)");
        Line("  manifest import <ficheiro>     Importa um manifest.yaml local (offline)");
        Line("  manifest info                  Mostra a versão do manifesto em uso");
        Line("  scan [--deep] [--all]          Lista jogos e saves encontrados (--deep: procura também jogos");
        Line("                                 sem instalação detetada; --all: mostra também sem saves/desconhecidos)");
        Line("          [--folder <pasta>]     Pasta extra com jogos (ex.: D:\\Games); pode repetir-se");
        Line("  detect [texto]                 Mostra tudo o que foi detetado neste PC e de onde (Steam, GOG, Epic, Registo, Pasta);");
        Line("                                 útil quando um jogo aparece na plataforma errada");
        Line("  search <texto>                 Procura um jogo no manifesto");
        Line("  map <nome detetado> <nome>     Liga manualmente um programa detetado a um jogo do manifesto");
        Line("  track <texto>                  Passa a incluir um jogo nos backups");
        Line("  untrack <texto>                Deixa de incluir um jogo (os backups existentes ficam)");
        Line("  backup [texto] [--all]         Faz backup dos jogos escolhidos (ou de um só)");
        Line("  list [texto]                   Lista jogos com backup ou os snapshots de um jogo");
        Line("  restore <texto> [--snapshot <id>] [--no-safety] [--yes]");
        Line("                                 Restaura o último (ou um) snapshot; por defeito guarda antes os saves atuais");
        Line("  cloud login [--device-code]    Inicia sessão na conta Microsoft (OneDrive). --device-code mostra um");
        Line("                                 código para escreveres noutro dispositivo (ideal para a ROG Ally)");
        Line("  cloud status | logout          Estado da sessão / terminar sessão");
        Line("  sync [texto] [--keep-local|--keep-cloud]");
        Line("                                 Sincroniza com a cloud: envia saves novos, traz os da outra máquina");
        Line("                                 e deteta conflitos (nunca sobrescreve sem avisar)");
        Line("  ui                             Abre a interface (biblioteca de jogos com capas) numa janela própria");
        Line("  watch                          Sincronização automática nesta janela (Ctrl+C para parar)");
        Line("  agent install                  Instala o agente em segundo plano: arranca com o Windows, sem janela,");
        Line("                                 e sincroniza ao abrir/fechar jogos e de 5 em 5 minutos");
        Line("  agent status | log             Estado do agente / últimas linhas do registo");
        Line("  agent start | stop | uninstall Arrancar, parar ou remover o agente");
        Line("  config cloud-client-id <id>    Define o ID da aplicação registada na Microsoft (ver README)");
        Line("  config show                    Mostra a configuração");
        Line("  config backup-root <pasta>     Define a pasta dos backups");
        Line("  config add-folder <pasta>      Adiciona uma pasta de jogos a analisar");
        Line("  config exclude <jogo> <glob>   Exclui ficheiros (ex.: \"*.log\" ou \"Config/**\") dos backups de um jogo");
        Line("  config language <pt|en|auto>   Língua da interface gráfica, do ícone da bandeja e das notificações");
        Line("  config max-snapshots <n>       Número de versões a manter por jogo (por defeito 10)");
        Line();
        Dim("Dados em %LOCALAPPDATA%\\GameSaveSync (ou GSS_DATA_DIR).");
    }
}
