using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Auto;

/// <summary>
/// Arranque com o Windows e atalho do menu Iniciar. Usado pela linha de comandos (gss agent install)
/// e pelas definições da interface, para que uma máquina nova só precise do gss-agent.exe.
/// </summary>
public static class AgentInstaller
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "GameSaveSync";

    /// <summary>Só faz sentido no Windows e quando quem corre é o gss-agent.exe (não o gss.exe).</summary>
    public static bool IsSupportedFor(string? exePath) =>
        OperatingSystem.IsWindows() && exePath is not null &&
        Path.GetFileName(exePath).StartsWith("gss-agent", StringComparison.OrdinalIgnoreCase);

    public static bool IsAutostartEnabled() => OperatingSystem.IsWindows() && QueryAutostart();

    /// <summary>Liga ou desliga o arranque com o Windows (o valor aponta para o executável do agente, sem argumentos).</summary>
    public static void SetAutostart(string? exePath, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        WriteAutostart(exePath, enabled);
    }

    public static string StartMenuShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "GameSaveSync.lnk");

    public static void RemoveShortcut()
    {
        try { File.Delete(StartMenuShortcutPath()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Cria o atalho "GameSaveSync" no menu Iniciar (abre a interface, sem janela de consola).</summary>
    public static bool TryCreateShortcut(string agentExe)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            static string Q(string s) => s.Replace("'", "''");
            var script =
                $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{Q(StartMenuShortcutPath())}');" +
                $"$s.TargetPath='{Q(agentExe)}';$s.Arguments='--ui';" +
                $"$s.WorkingDirectory='{Q(Path.GetDirectoryName(agentExe)!)}';" +
                $"$s.IconLocation='{Q(agentExe)},0';" +
                "$s.Description='GameSaveSync';$s.Save()";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

            using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            return p is not null && p.WaitForExit(20000) && p.ExitCode == 0 && File.Exists(StartMenuShortcutPath());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool QueryAutostartWindows()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(RunValueName) is string;
    }

    private static bool QueryAutostart()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return QueryAutostartWindows(); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static void WriteAutostartWindows(string? exePath, bool enabled)
    {
        if (enabled)
        {
            if (exePath is null) throw new ArgumentNullException(nameof(exePath));
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath);
            key.SetValue(RunValueName, $"\"{exePath}\"");
        }
        else
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }

    private static void WriteAutostart(string? exePath, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { WriteAutostartWindows(exePath, enabled); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(Loc.T("err.autostart.windows", ex.Message), ex);
        }
    }
}
