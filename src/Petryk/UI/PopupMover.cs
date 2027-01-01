using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace Petryk.UI;

/// <summary>Puts a window where <see cref="PopupPlacement"/> says.</summary>
internal static class PopupMover
{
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
        var p = PopupPlacement.Above(anchor, size, UiNative.Scale(PopupPlacement.GapDips, dpi), work);
        if (p != r.Location)
            UiNative.Move(hwnd, p);
    }
}
