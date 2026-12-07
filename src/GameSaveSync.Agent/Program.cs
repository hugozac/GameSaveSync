using GameSaveSync.Core.Auto;
using GameSaveSync.Core.Config;

// Agente em segundo plano: sem janela. Os resultados ficam em %LOCALAPPDATA%\GameSaveSync\agent.log
// e o estado em agent-status.json (ver com "gss agent status").

var paths = AppPaths.Default();
var log = new FileAgentLog(Path.Combine(paths.DataDir, "agent.log"));

AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    log.Write("ERRO", "Erro não tratado: " + e.ExceptionObject);

try
{
    return await AgentHost.RunAsync(paths, log, CancellationToken.None);
}
catch (Exception ex)
{
    log.Write("ERRO", ex.ToString());
    return 1;
}
