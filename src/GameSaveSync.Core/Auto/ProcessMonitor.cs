using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using GameSaveSync.Core.Config;

namespace GameSaveSync.Core.Auto;

public sealed record RunningProcess(int Pid, string ExePath);

public interface IProcessMonitor
{
    IReadOnlyList<RunningProcess> Snapshot();
}

/// <summary>
/// Lista os processos em execução com o caminho do executável. No Windows usa uma chamada leve
/// (PROCESS_QUERY_LIMITED_INFORMATION), que funciona mesmo para jogos a correr como administrador.
/// </summary>
public sealed class SystemProcessMonitor : IProcessMonitor
{
    public IReadOnlyList<RunningProcess> Snapshot()
    {
        var result = new List<RunningProcess>();

        Process[] processes;
        try { processes = Process.GetProcesses(); }
        catch (InvalidOperationException) { return result; }

        foreach (var p in processes)
        {
            using (p)
            {
                try
                {
                    var path = OperatingSystem.IsWindows() ? NativeMethods.QueryPath(p.Id) : LinuxPath(p.Id);
                    if (!string.IsNullOrEmpty(path))
                        result.Add(new RunningProcess(p.Id, path));
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) { }
            }
        }
        return result;
    }

    private static string? LinuxPath(int pid)
    {
        try { return new FileInfo($"/proc/{pid}/exe").LinkTarget; }
        catch (IOException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static class NativeMethods
    {
        private const uint ProcessQueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref uint size);

        public static string? QueryPath(int pid)
        {
            var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                var size = (uint)sb.Capacity;
                return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString(0, (int)size) : null;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}

/// <summary>Decide que jogos marcados estão a correr: qualquer processo cujo executável esteja na pasta do jogo.</summary>
public static class GameRunDetector
{
    public static HashSet<string> RunningGames(IEnumerable<TrackedGame> tracked, IReadOnlyList<RunningProcess> processes)
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in tracked)
        {
            if (string.IsNullOrWhiteSpace(game.InstallDir)) continue; // sem pasta conhecida não dá para detetar

            var prefix = NormalizeDir(game.InstallDir);
            if (prefix is null) continue;

            // O separador final evita confundir "C:\Games\Foo" com "C:\Games\Foo2".
            if (processes.Any(p => p.ExePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                running.Add(game.Name);
        }
        return running;
    }

    private static string? NormalizeDir(string dir)
    {
        try
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            // Nunca tratar uma raiz de disco como "pasta do jogo" (todos os processos estariam lá).
            return full.Length <= 3 ? null : full + Path.DirectorySeparatorChar;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
