using System.Runtime.InteropServices;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>Win32 and DWM calls for the popups. All coordinates are physical pixels (the process is per-monitor v2 aware).</summary>
internal static partial class UiNative
{
    public const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_POPUP = unchecked((int)0x80000000);
    private const int GWL_EXSTYLE = -20;
    private const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    // DWMWINDOWATTRIBUTE and friends (dwmapi.h); 20, 33 need Windows 11 build 22000, 38 needs 22621.
    private const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33,
        DWMWA_SYSTEMBACKDROP_TYPE = 38;
    public const int DWMWCP_ROUND = 2, DWMWCP_ROUNDSMALL = 3;
    public const int DWMSBT_MAINWINDOW = 2, DWMSBT_TRANSIENTWINDOW = 3;

    public static void AddExStyle(nint hwnd, int flags) =>
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, GetWindowLongPtrW(hwnd, GWL_EXSTYLE) | flags);

    public static int ExStyle(nint hwnd) => (int)GetWindowLongPtrW(hwnd, GWL_EXSTYLE);

    /// <summary>Dark frame and backdrop, rounded corners. Best effort: older Windows simply ignores the attributes.</summary>
    public static void StyleFlyout(nint hwnd, int corners)
    {
        var on = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
    }

    /// <summary>
    /// Asks DWM to draw a system material (Mica, Acrylic) behind the whole window and extends the frame over the client
    /// area so it shows through transparent WPF pixels. False on Windows older than 11 22H2: keep an opaque background.
    /// </summary>
    public static bool TrySetBackdrop(nint hwnd, int type)
    {
        if (DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int)) < 0)
            return false;
        var all = new Margins(-1);
        return DwmExtendFrameIntoClientArea(hwnd, ref all) >= 0;
    }

    public static Rectangle WindowRect(nint hwnd) => GetWindowRect(hwnd, out var r) ? r.ToRectangle() : Rectangle.Empty;

    /// <summary>The visible bounds (without the invisible resize border), for screenshots.</summary>
    public static Rectangle VisibleRect(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var r, Marshal.SizeOf<Rect>()) >= 0 ? r.ToRectangle() : WindowRect(hwnd);

    public static void Move(nint hwnd, System.Drawing.Point p) =>
        SetWindowPos(hwnd, 0, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);

    /// <summary>Work area and effective DPI of the monitor showing <paramref name="r"/> (the primary one when none does).</summary>
    public static (Rectangle Work, int Dpi) MonitorOf(Rectangle r)
    {
        var rect = new Rect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
        var monitor = MonitorFromRect(ref rect, MONITOR_DEFAULTTOPRIMARY);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var work = GetMonitorInfoW(monitor, ref info) ? info.Work.ToRectangle() : r;
        return (work, GetDpiForMonitor(monitor, 0, out var dpi, out _) >= 0 && dpi > 0 ? (int)dpi : 96);
    }

    public static int Scale(int dips, int dpi) => (int)Math.Round(dips * dpi / 96.0);

    /// <summary>The mouse position in physical px, or null when Windows cannot tell (secure desktop).</summary>
    public static System.Drawing.Point? CursorPos() => GetCursorPos(out var p) ? new(p.X, p.Y) : null;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointL
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins(int all)
    {
        public int Left = all, Right = all, Top = all, Bottom = all;
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hwnd, int index);

    [LibraryImport("user32.dll")]
    private static partial nint SetWindowLongPtrW(nint hwnd, int index, nint value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out Rect rect);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromRect(ref Rect rect, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out PointL point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(nint hwnd, uint attribute, out Rect value, int size);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmExtendFrameIntoClientArea(nint hwnd, ref Margins margins);

    /// <summary>
    /// Lets Win32 popup menus follow the dark app mode, like the shell's own menus. Undocumented but unchanged since
    /// Windows 10 1903 and used by many apps: uxtheme ordinal 135 is SetPreferredAppMode (1 = allow dark), 136 FlushMenuThemes.
    /// </summary>
    public static void AllowDarkMenus()
    {
        if (Environment.OSVersion.Version.Build < 18362)
            return;
        SetPreferredAppMode(1);
        FlushMenuThemes();
    }

    [LibraryImport("uxtheme.dll", EntryPoint = "#135")]
    private static partial int SetPreferredAppMode(int mode);

    [LibraryImport("uxtheme.dll", EntryPoint = "#136")]
    private static partial void FlushMenuThemes();

    // Foreground and menus (WidgetMenu).
    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsWindowVisible(nint hwnd);

    /// <summary>The primary mouse button is down now. GetAsyncKeyState reads the physical buttons, so follow a swap.</summary>
    public static bool PrimaryButtonDown() => GetAsyncKeyState(GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON) < 0;

    private const int VK_LBUTTON = 1, VK_RBUTTON = 2, SM_SWAPBUTTON = 23;

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    public static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint tpmParams);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
}
