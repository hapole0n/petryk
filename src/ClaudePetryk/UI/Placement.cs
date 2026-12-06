using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace ClaudePetryk.UI;

/// <summary>Popup geometry in physical pixels.</summary>
public static class Placement
{
    public const int GapDips = 8;

    /// <summary>
    /// Top-left corner for a window of <paramref name="size"/>: centred on <paramref name="anchor"/> and
    /// <paramref name="gap"/> px above it, kept <paramref name="gap"/> px inside <paramref name="work"/>.
    /// Goes below the anchor only when it does not fit above but fits below (a taskbar at the top of the screen).
    /// </summary>
    public static Point Above(Rectangle anchor, Size size, int gap, Rectangle work)
    {
        var x = Math.Max(work.Left + gap, Math.Min(anchor.Left + (anchor.Width - size.Width) / 2, work.Right - gap - size.Width));
        var above = Math.Min(anchor.Top, work.Bottom) - gap - size.Height;
        var below = Math.Max(anchor.Bottom, work.Top) + gap;
        var y = above >= work.Top + gap || below + size.Height > work.Bottom - gap ? Math.Max(above, work.Top + gap) : below;
        return new Point(x, y);
    }

    /// <summary>Moves a borderless WPF window (handle created, layout done) above <paramref name="anchor"/>.</summary>
    internal static void MoveAbove(Window window, Rectangle anchor)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0)
            return;
        var (work, dpi) = UiNative.MonitorOf(anchor);
        var r = UiNative.WindowRect(hwnd);
        // WPF's layout size is final before the HWND follows it (SizeChanged comes first), so size from layout.
        var scale = VisualTreeHelper.GetDpi(window);
        var size = window.ActualHeight > 0
            ? new Size((int)Math.Round(window.ActualWidth * scale.DpiScaleX), (int)Math.Round(window.ActualHeight * scale.DpiScaleY))
            : r.Size;
        var p = Above(anchor, size, UiNative.Scale(GapDips, dpi), work);
        if (p != r.Location)
            UiNative.Move(hwnd, p);
    }
}
