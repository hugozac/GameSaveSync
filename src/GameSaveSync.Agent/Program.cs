using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Config;
using GameSaveSync.Core.Ui;

// Agente em segundo plano: sem janela. Os resultados ficam em %LOCALAPPDATA%\GameSaveSync\agent.log
// e o estado em agent-status.json (ver com "gss agent status").
//
//   gss-agent.exe        arranca o agente (é o que o Windows faz ao iniciar sessão)
//   gss-agent.exe --ui   arranca o agente se for preciso e abre a interface (é o atalho do menu Iniciar)

var paths = AppPaths.Default();
var log = new FileAgentLog(Path.Combine(paths.DataDir, "agent.log"));
var openUi = args.Contains("--ui");

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    log.Write("ERRO", "Erro não tratado: " + e.ExceptionObject);

try
{
    if (openUi && AgentHost.IsRunning(paths))
    {
        // Já está a correr: só abre a janela.
        if (AgentStatus.TryLoad(paths)?.UiUrl is { } runningUrl) UiLauncher.OpenAppWindow(runningUrl);
        return 0;
    }

    var host = AgentHost.RunAsync(paths, log, CancellationToken.None,
        hostOptions: new AgentHostOptions { ShowTray = true });

    if (openUi)
    {
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                if (AgentStatus.TryLoad(paths)?.UiUrl is { } url)
                {
                    UiLauncher.OpenAppWindow(url);
                    return;
                }
                await Task.Delay(200);
            }
        });
    }

    return await host;
}
catch (Exception ex)
{
    log.Write("ERRO", ex.ToString());
    return 1;
}
