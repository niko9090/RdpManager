using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Funzioni di user32/shcore usate dall'interfaccia (scorciatoie, digitazione, DPI dei monitor).</summary>
internal static class NativeMethods
{
    public const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    public const int WM_ACTIVATEAPP = 0x001C, WM_ENDSESSION = 0x0016;

    public const uint INPUT_KEYBOARD = 1;
    public const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    /// <summary>Segno messo in dwExtraInfo sui tasti inviati dall'app stessa (digitazione nella sessione).</summary>
    public static readonly IntPtr OwnInputMarker = new(0x52444D31); // "RDM1"

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // MOUSEINPUT è il membro più grande dell'unione: la dimensione di INPUT deve tenerne conto.
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] // SendMessageW, come WinForms
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private const int SM_DIGITIZER = 94, SM_MAXIMUMTOUCHES = 95, WM_VSCROLL = 0x0115, SB_LINEUP = 0, SB_LINEDOWN = 1;

    /// <summary>Questo PC ha uno schermo (o digitalizzatore) a tocco pronto all'uso.</summary>
    public static bool HasTouchScreen()
    {
        try { return TouchPolicy.IsTouchCapable(GetSystemMetrics(SM_DIGITIZER), GetSystemMetrics(SM_MAXIMUMTOUCHES)); }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>L'evento del mouse che si sta gestendo nasce da un dito (o dalla penna), non dal mouse.</summary>
    public static bool LastInputWasTouch() => TouchPolicy.IsTouchOrigin(GetMessageExtraInfo().ToInt64());

    /// <summary>Scorre un controllo con barra verticale di <paramref name="rows"/> righe (positivo = verso il fondo).</summary>
    public static void ScrollRows(Control control, int rows)
    {
        if (!control.IsHandleCreated)
            return;
        for (int i = 0; i < Math.Abs(rows); i++)
            SendMessage(control.Handle, WM_VSCROLL, rows > 0 ? SB_LINEDOWN : SB_LINEUP, IntPtr.Zero);
    }

    private static IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, IntPtr lParam) => SendMessage(hWnd, msg, (IntPtr)wParam, lParam);

    private const int TVM_SELECTITEM = 0x110B, TVGN_DROPHILITE = 0x0008;

    /// <summary>
    /// Evidenzia <paramref name="node"/> come destinazione del trascinamento (come in Esplora file), senza cambiare la
    /// selezione; null toglie l'evidenziazione.
    /// </summary>
    public static void SetDropHighlight(TreeView tree, TreeNode? node)
    {
        if (!tree.IsHandleCreated)
            return;
        SendMessage(tree.Handle, TVM_SELECTITEM, TVGN_DROPHILITE, node is { TreeView: not null } ? node.Handle : IntPtr.Zero);
    }

    /// <summary>Tema visivo di una finestra: "DarkMode_Explorer" dà barre di scorrimento scure (Windows 10 1809+).</summary>
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    public static extern int SetWindowTheme(IntPtr hWnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>Riporta una finestra minimizzata com'era prima (ingrandita o normale).</summary>
    public const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    public const uint PW_RENDERFULLCONTENT = 0x2;

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(Point pt, uint dwFlags);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public const int WM_HOTKEY = 0x0312;

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Da quanto tempo l'utente non usa tastiera e mouse (in tutta la sessione di Windows).</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public int message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public Point pt;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] // DispatchMessageW, come WinForms: finestre Unicode
    public static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);


    /// <summary>Vero se la finestra in primo piano appartiene a questo processo.</summary>
    public static bool IsOwnProcessForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>DPI effettivo del monitor che contiene il punto (96 se non disponibile).</summary>
    public static int DpiAt(Point p)
    {
        try
        {
            var monitor = MonitorFromPoint(p, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var x, out _) == 0 && x > 0)
                return (int)x;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 96;
    }
}
