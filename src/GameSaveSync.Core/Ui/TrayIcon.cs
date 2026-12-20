using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Ui;

/// <summary>Ícone do agente na bandeja do Windows (junto ao relógio), com menu e avisos.</summary>
public interface ITrayIcon : IDisposable
{
    /// <summary>Mostra uma notificação do Windows.</summary>
    void Notify(string title, string text, bool warning = false);
}

/// <summary>Cria o ícone da bandeja (só no Windows; noutros sistemas devolve null).</summary>
public static class Tray
{
    public static ITrayIcon? TryStart(Action onOpen, Action onSyncNow, Action onQuit,
        Func<(string Open, string Sync, string Quit)> labels, Action<string>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            var tray = new WindowsTrayIcon(onOpen, onSyncNow, onQuit, labels);
            if (tray.Start(TimeSpan.FromSeconds(5))) return tray;

            log?.Invoke(Loc.T("tray.failed"));
            tray.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or Win32Exception
                                       or InvalidOperationException or MarshalDirectiveException)
        {
            log?.Invoke(Loc.T("tray.unavailable", ex.Message));
            return null;
        }
    }
}

/// <summary>
/// Implementação com chamadas diretas à API do Windows (sem WinForms, para o agente continuar pequeno).
/// Tem uma thread própria com um "janela" escondida que recebe os cliques do ícone.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTrayIcon : ITrayIcon
{
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmCommand = 0x0111;
    private const uint WmNull = 0x0000;
    private const uint WmUser = 0x0400;
    private const uint WmTray = WmUser + 1;
    private const uint WmNotifyRequest = WmUser + 2;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;

    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;
    private const uint NiifInfo = 0x1, NiifWarning = 0x2;
    private const uint MfString = 0x0, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2;

    private const int CmdOpen = 1, CmdSync = 2, CmdQuit = 3;

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Point pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Msg msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Msg msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern bool TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string message);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr ExtractIconW(IntPtr instance, string file, uint index);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);

    private readonly Action _onOpen;
    private readonly Action _onSync;
    private readonly Action _onQuit;
    private readonly ConcurrentQueue<(string Title, string Text, bool Warning)> _notifications = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private WndProc? _proc; // fica num campo para o coletor de lixo não o apagar enquanto o Windows o usa
    private Thread? _thread;
    private IntPtr _hwnd;
    private IntPtr _icon;
    private bool _ownsIcon;
    private uint _taskbarCreatedMessage;
    private volatile bool _started;

    private readonly Func<(string Open, string Sync, string Quit)> _labels;

    public WindowsTrayIcon(Action onOpen, Action onSync, Action onQuit, Func<(string Open, string Sync, string Quit)> labels)
    {
        _labels = labels;
        _onOpen = onOpen;
        _onSync = onSync;
        _onQuit = onQuit;
    }

    public bool Start(TimeSpan timeout)
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "GameSaveSync.Tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        return _ready.Wait(timeout) && _started;
    }

    public void Notify(string title, string text, bool warning = false)
    {
        if (!_started) return;
        _notifications.Enqueue((title, text, warning));
        PostMessageW(_hwnd, WmNotifyRequest, IntPtr.Zero, IntPtr.Zero); // tratado na thread da janela
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) PostMessageW(_hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    // ───────────── Thread da janela ─────────────

    private void Run()
    {
        try
        {
            var instance = GetModuleHandleW(null);
            var className = "GameSaveSync.Tray." + Guid.NewGuid().ToString("N");
            _proc = WindowProcedure;

            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = instance,
                lpszClassName = className,
            };
            if (RegisterClassExW(ref wc) == 0) return;

            // Janela normal mas nunca mostrada (não aparece na barra de tarefas): precisa de existir para receber
            // os cliques do ícone e a mensagem "TaskbarCreated" (quando o Explorador reinicia).
            _hwnd = CreateWindowExW(0, className, "GameSaveSync", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;

            LoadIcon(instance);
            _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
            _started = AddIcon();
        }
        finally
        {
            _ready.Set();
        }

        if (!_started) return;

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private void LoadIcon(IntPtr instance)
    {
        // O ícone do próprio executável (definido em <ApplicationIcon>).
        var exe = Environment.ProcessPath;
        if (exe is not null)
        {
            var icon = ExtractIconW(instance, exe, 0);
            if (icon.ToInt64() > 1) { _icon = icon; _ownsIcon = true; return; }
        }

        _icon = LoadIconW(IntPtr.Zero, (IntPtr)32512); // ícone padrão do Windows como alternativa
        _ownsIcon = false;
    }

    private NotifyIconData BaseData() => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = "",
    };

    private bool AddIcon()
    {
        var nid = BaseData();
        nid.uFlags = NifMessage | NifIcon | NifTip;
        nid.uCallbackMessage = WmTray;
        nid.hIcon = _icon;
        nid.szTip = "GameSaveSync";
        return Shell_NotifyIconW(NimAdd, ref nid);
    }

    private IntPtr WindowProcedure(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                AddIcon(); // o Explorador reiniciou: volta a pôr o ícone
                return IntPtr.Zero;
            }

            switch (msg)
            {
                case WmTray:
                {
                    var mouse = (uint)(lParam.ToInt64() & 0xFFFF);
                    if (mouse == WmLButtonUp) FireAndForget(_onOpen);
                    else if (mouse == WmRButtonUp) ShowMenu();
                    return IntPtr.Zero;
                }

                case WmCommand:
                {
                    switch ((int)(wParam.ToInt64() & 0xFFFF))
                    {
                        case CmdOpen: FireAndForget(_onOpen); break;
                        case CmdSync: FireAndForget(_onSync); break;
                        case CmdQuit: FireAndForget(_onQuit); break;
                    }
                    return IntPtr.Zero;
                }

                case WmNotifyRequest:
                    while (_notifications.TryDequeue(out var n)) ShowBalloon(n.Title, n.Text, n.Warning);
                    return IntPtr.Zero;

                case WmClose:
                    DestroyWindow(hWnd);
                    return IntPtr.Zero;

                case WmDestroy:
                {
                    var nid = BaseData();
                    Shell_NotifyIconW(NimDelete, ref nid);
                    if (_ownsIcon && _icon != IntPtr.Zero) DestroyIcon(_icon);
                    PostQuitMessage(0);
                    return IntPtr.Zero;
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or MarshalDirectiveException)
        {
            // Uma falha aqui nunca pode deitar abaixo o agente.
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    /// <summary>Executa a ação fora da thread da janela (para não bloquear o ícone enquanto ela corre).</summary>
    private static void FireAndForget(Action action) =>
        _ = Task.Run(() =>
        {
            try { action(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        });

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            var text = _labels(); // lido de cada vez: acompanha a língua escolhida nas definições
            AppendMenuW(menu, MfString, (UIntPtr)CmdOpen, text.Open);
            AppendMenuW(menu, MfString, (UIntPtr)CmdSync, text.Sync);
            AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(menu, MfString, (UIntPtr)CmdQuit, text.Quit);

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd); // obrigatório, senão o menu não fecha ao clicar fora
            TrackPopupMenu(menu, TpmRightButton, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void ShowBalloon(string title, string text, bool warning)
    {
        var nid = BaseData();
        nid.uFlags = NifInfo;
        nid.szInfoTitle = Truncate(title, 63);
        nid.szInfo = Truncate(text, 255);
        nid.dwInfoFlags = warning ? NiifWarning : NiifInfo;
        Shell_NotifyIconW(NimModify, ref nid);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
