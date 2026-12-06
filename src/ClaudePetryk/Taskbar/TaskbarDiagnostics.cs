using System.Globalization;
using System.Text;

namespace ClaudePetryk.Taskbar;

/// <summary>The taskbar section of --diagnostics: one full locator pass on its own UIA thread, with a timeout. ASCII only.</summary>
public static class TaskbarDiagnostics
{
    public static string Describe()
    {
        using var worker = new UiaWorker();
        using var done = new ManualResetEventSlim();
        TaskbarScan? scan = null;
        worker.TryPost(full: true, s =>
        {
            scan = s;
            done.Set();
        });
        if (!done.Wait(TimeSpan.FromSeconds(10)) || scan is null)
            return "Taskbar: the UI Automation pass did not finish within 10 s (Explorer busy or hung?)";
        if (scan.Tray is not { } tray)
            return "Taskbar: Shell_TrayWnd not found (Explorer not running?)";

        var inv = CultureInfo.InvariantCulture;
        string F(System.Drawing.Rectangle? r) => r is { } v ? TaskbarGeometry.Format(v) : "none";
        var text = new StringBuilder();
        void Line(string line) => text.AppendLine(line);
        Line("Taskbar (primary):");
        Line(string.Create(inv, $"  Shell_TrayWnd 0x{tray.Hwnd:X}: {F(tray.Rect)}, DPI {tray.Dpi} ({tray.Dpi * 100 / 96} %), ")
            + $"monitor {F(tray.Monitor)}{(tray.MonitorIsPrimary ? " primary" : "")}, "
            + $"{(TaskbarGeometry.IsTrayHidden(tray.Rect, tray.Monitor) ? "slid off screen (auto-hide)" : "fully on screen")}");
        Line($"  hidden Win32 'Start' window: {F(tray.Win32Start)}");
        Line(scan.UiaError is { } error
            ? $"  UIA: failed ({error})"
            : string.Create(inv, $"  UIA: {scan.ElementCount} elements in {scan.Elapsed.TotalMilliseconds:0} ms; StartButton {F(scan.UiaStart)}")
              + (scan.UiaRepeaterLeft is { } rl ? string.Create(inv, $"; TaskbarFrameRepeater children start at x={rl}") : ""));
        Line(scan.LeftObstacle is { } name
            ? $"  left obstacle (Widgets button?): '{name}' {F(scan.LeftRect)}"
            : "  left obstacle (Widgets button?): none, the gap starts at the taskbar's left edge");
        if (scan.Layout is { } l)
        {
            Line(string.Create(inv, $"  gap: {F(l.GapRect)}, button band y {l.BandTop}..{l.BandBottom}, right bound from {l.Source}"));
            Line(string.Create(inv, $"  room for the widget: {Math.Max(0, l.GapRect.Width - 2 * Placement.Margin)} px (gap minus 2 x {Placement.Margin} px margin)"));
        }
        else
            Line("  gap: none (no right bound found: the widget stays hidden)");
        Line($"  taskbar theme: {(ThemeReader.IsTaskbarLight() ? "light" : "dark")}");
        Line("  window mode: child of Shell_TrayWnd (default); fallback: top-most tool window (ForceTopLevel, after 3 failed embeddings"
             + " until Explorer restarts, or a restart after a hung surface thread)");
        return text.ToString().TrimEnd();
    }
}
