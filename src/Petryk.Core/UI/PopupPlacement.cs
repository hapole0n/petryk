using System.Drawing;

namespace Petryk.UI;

/// <summary>Where a popup of the widget goes, in physical pixels.</summary>
public static class PopupPlacement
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
}
