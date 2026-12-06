using System.Drawing;

namespace ClaudePetryk.Taskbar;

/// <summary>
/// Where the widget may go on the primary taskbar, in physical screen pixels. GapRect is the free space between the left
/// obstacle (the Widgets button, or the taskbar's left edge) and the first centred element (Start); its top and bottom are
/// the button band. Source names how the right bound was found: "uia:StartButton", "uia:TaskbarFrameRepeater" or "win32:Start".
/// </summary>
public sealed record TaskbarLayout(nint TrayHwnd, Rectangle TrayRect, int Dpi, Rectangle GapRect, int BandTop, int BandBottom,
    bool WidgetsButtonFound, string Source);

/// <param name="ForceTopLevel">Use the fallback surface (a): a top-most tool window instead of a child of Shell_TrayWnd.</param>
public sealed record TaskbarHostOptions(bool ForceTopLevel = false);

public enum PlacementFit { Full, Compact, Hidden }

/// <summary>Pure placement rules shared by the host (where) and the app (which widget mode fits).</summary>
public static class Placement
{
    /// <summary>Minimum free space, in physical px, between the widget and each bound of the gap.</summary>
    public const int Margin = 8;

    /// <summary>The widest mode that fits the gap with <paramref name="margin"/> on both sides, else Hidden.</summary>
    public static PlacementFit Decide(int gapWidth, int fullWidth, int compactWidth, int margin = Margin)
    {
        var room = gapWidth - 2 * margin;
        if (fullWidth > 0 && fullWidth <= room)
            return PlacementFit.Full;
        if (compactWidth > 0 && compactWidth <= room)
            return PlacementFit.Compact;
        return PlacementFit.Hidden;
    }

    /// <summary>
    /// The frame centred in the gap, or at its left edge when <paramref name="alignLeft"/> (no Widgets button: 
    /// the widget at the taskbar's left edge), keeping the margin on both sides; vertically centred in the band. Null when it
    /// does not fit.
    /// </summary>
    public static Rectangle? Place(Rectangle gap, int bandTop, int bandBottom, int width, int height, bool alignLeft = false,
        int margin = Margin)
    {
        if (width <= 0 || height <= 0 || width > gap.Width - 2 * margin || height > bandBottom - bandTop)
            return null;
        var left = alignLeft ? gap.Left + margin : gap.Left + (gap.Width - width) / 2;
        return new Rectangle(left, bandTop + (bandBottom - bandTop - height) / 2, width, height);
    }
}

/// <summary>One UI Automation element of the taskbar tree, as cached by a scan.</summary>
public readonly record struct UiaElementInfo(string AutomationId, string ClassName, Rectangle Rect, bool IsOffscreen, int ProcessId);

/// <summary>Pure geometry rules of the taskbar locator (unit-tested).</summary>
public static class TaskbarGeometry
{
    /// <summary>
    /// Index of the left obstacle: the visible element with the right-most right edge that lies entirely left of
    /// <paramref name="rightBound"/> on the taskbar band; -1 when there is none. Skipped: our own process (the widget is a
    /// child of the taskbar too), offscreen or empty elements, panes wider than half the taskbar (frames, the input site that
    /// reports DIPs), elements off the band (the Widgets flyout's own button floats above it) and containers spanning the
    /// whole free space. No AutomationId is assumed.
    /// </summary>
    public static int FindLeftObstacle(IReadOnlyList<UiaElementInfo> elements, Rectangle tray, int rightBound, int ownProcessId)
    {
        int best = -1, bestRight = int.MinValue;
        for (var i = 0; i < elements.Count; i++)
        {
            var (e, r) = (elements[i], elements[i].Rect);
            if (e.ProcessId == ownProcessId || e.IsOffscreen || r.Width <= 0 || r.Height <= 0 || r.Width * 2 > tray.Width
                || r.Right > rightBound || r.Left < tray.Left || r.Top < tray.Top - 2 || r.Bottom > tray.Bottom + 2
                || (r.Left <= tray.Left + 1 && r.Right >= rightBound - 1)
                || e.ClassName.StartsWith("ClaudePetryk", StringComparison.Ordinal))
                continue;
            if (r.Right > bestRight)
                (best, bestRight) = (i, r.Right);
        }
        return best;
    }

    /// <summary>
    /// The layout for a horizontal taskbar, or null when there is no usable right bound (then the widget hides rather than
    /// guess). <paramref name="leftBound"/> is the left obstacle's right edge (null = none: start at the taskbar's left edge);
    /// <paramref name="band"/> is the button band (null = the whole taskbar height).
    /// </summary>
    public static TaskbarLayout? Compose(nint trayHwnd, Rectangle trayRect, int dpi, int? rightBound, Rectangle? band, int? leftBound,
        string source)
    {
        if (rightBound is not { } right || trayRect.Width <= 0 || trayRect.Height >= trayRect.Width
            || right <= trayRect.Left || right > trayRect.Right)
            return null;
        var (top, bottom) = (trayRect.Top, trayRect.Bottom);
        if (band is { Height: > 0 } b && Math.Max(top, b.Top) < Math.Min(bottom, b.Bottom))
            (top, bottom) = (Math.Max(top, b.Top), Math.Min(bottom, b.Bottom));
        var found = leftBound is { } l && l > trayRect.Left;
        var left = found ? Math.Min(leftBound!.Value, right) : trayRect.Left;
        return new TaskbarLayout(trayHwnd, trayRect, dpi, Rectangle.FromLTRB(left, top, right, bottom), top, bottom, found, source);
    }

    /// <summary>
    /// Left bound to assume while UIA has not answered on a taskbar yet: room for the Widgets button (weather, up to ~160 DIP
    /// at the left edge) unless it is switched off; null = none.
    /// </summary>
    public static int? AssumedLeftBound(Rectangle tray, int dpi, bool widgetsOff) =>
        widgetsOff ? null : tray.Left + (int)Math.Ceiling(160 * dpi / 96.0);

    /// <summary>A window that covers the whole monitor (within <paramref name="tolerance"/> px): fullscreen.</summary>
    public static bool CoversMonitor(Rectangle window, Rectangle monitor, int tolerance = 2) =>
        window.Left <= monitor.Left + tolerance && window.Top <= monitor.Top + tolerance
        && window.Right >= monitor.Right - tolerance && window.Bottom >= monitor.Bottom - tolerance;

    /// <summary>An auto-hidden taskbar slides (mostly) off its monitor.</summary>
    public static bool IsTrayHidden(Rectangle tray, Rectangle monitor) => !monitor.Contains(tray);

    /// <summary>"(left,top,right,bottom) WxH" for logs and diagnostics.</summary>
    public static string Format(Rectangle r) => FormattableString.Invariant($"({r.Left},{r.Top},{r.Right},{r.Bottom}) {r.Width}x{r.Height}");
}

/// <summary>
/// Applies a new value only after it was offered twice in a row, so transient states (an icon animation, a half-moved
/// taskbar) never reach the screen. Not thread-safe.
/// </summary>
public sealed class StabilityFilter<T>
{
    private T? _pending;
    private bool _hasPending;

    public StabilityFilter(T? initial = default) => Applied = initial;

    public T? Applied { get; private set; }

    /// <summary>True when a differing value waits for its confirming second offer.</summary>
    public bool HasPending => _hasPending;

    /// <summary>Returns true when <paramref name="value"/> became the applied value.</summary>
    public bool Offer(T? value)
    {
        var eq = EqualityComparer<T?>.Default;
        if (eq.Equals(value, Applied))
        {
            _hasPending = false;
            return false;
        }
        if (_hasPending && eq.Equals(value, _pending))
        {
            (Applied, _hasPending, _pending) = (value, false, default);
            return true;
        }
        (_pending, _hasPending) = (value, true);
        return false;
    }
}
