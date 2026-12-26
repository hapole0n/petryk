using System.Windows.Interop;
using static Petryk.UI.UiNative;
using Point = System.Drawing.Point;

namespace Petryk.UI;

/// <summary>
/// Right-click menu: a native Win32 popup menu, the pattern Windows documents for notification icons.
/// A hidden owner window of ours takes the foreground first, or a click elsewhere would not close the menu; afterwards
/// the foreground goes back to the previous window, so no invisible window keeps the keyboard. UI thread only.
/// A WPF ContextMenu on a hidden owner passed the same checks (<c>--dev-ui &lt;folder&gt; menu-test</c>); this one was kept
/// because it is the documented pattern and looks like the shell's own menus with no styling.
/// </summary>
public sealed class WidgetMenu
{
    private const uint MF_SEPARATOR = 0x800, MF_CHECKED = 0x8, WM_NULL = 0;
    private const uint TPM_RIGHTBUTTON = 0x2, TPM_BOTTOMALIGN = 0x20, TPM_RETURNCMD = 0x100, TPM_WORKAREA = 0x10000;
    private HwndSource? _owner;

    public event Action? RefreshNow, OpenSettings, MicrophoneTest, OpenLogs, Restart, Exit, ToggleMicrophone;

    /// <summary>Whether the microphone is switched on; null (demo mode) leaves its line out of the menu.</summary>
    public Func<bool?>? MicrophoneOn { get; init; }

    /// <summary>True while the menu is up (<see cref="Show"/> runs a nested message loop until it closes).</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Shows the menu with its bottom-left corner at <paramref name="screenPx"/> (physical px), kept inside the work area; returns when it closes.</summary>
    public void Show(Point screenPx)
    {
        if (IsOpen)
            return; // a second right click while the nested loop runs
        IsOpen = true;
        if (_owner is null)
        {
            AllowDarkMenus();
            _owner = new HwndSource(new HwndSourceParameters("Petryk menu owner")
            {
                WindowStyle = WS_POPUP, ExtendedWindowStyle = WS_EX_TOOLWINDOW, Width = 0, Height = 0,
            });
        }
        var owner = _owner.Handle;
        var menu = CreatePopupMenu();
        try
        {
            Action?[] actions = [null, RefreshNow, OpenSettings, MicrophoneTest, OpenLogs, Restart, Exit, ToggleMicrophone];
            Add(menu, 1, "Refresh now");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            if (MicrophoneOn?.Invoke() is { } on)
                AppendMenuW(menu, on ? MF_CHECKED : 0, 7, "Microphone on");
            Add(menu, 2, "Settings");
            Add(menu, 3, "Microphone test");
            Add(menu, 4, "Open logs folder");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            Add(menu, 5, "Restart");
            Add(menu, 6, "Exit");

            // From a click on the taskbar (below the work area) the menu's bottom edge sits on the taskbar's top edge.
            var (work, _) = MonitorOf(new System.Drawing.Rectangle(screenPx, new System.Drawing.Size(1, 1)));
            var y = Math.Min(screenPx.Y, work.Bottom);

            var previous = GetForegroundWindow();
            SetForegroundWindow(owner);
            var id = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_BOTTOMALIGN | TPM_RETURNCMD | TPM_WORKAREA, screenPx.X, y, owner, 0);
            PostMessageW(owner, WM_NULL, 0, 0); // see TrackPopupMenu docs: makes the next menu close properly
            IsOpen = false;
            try
            {
                actions.ElementAtOrDefault(id)?.Invoke(); // Settings and Microphone test activate their own window
            }
            finally
            {
                // Esc, a click on nothing, or a command without a window leaves our invisible owner in front: hand it back
                // (not to a window that has gone away meanwhile, such as the details popup closed by this menu).
                if (GetForegroundWindow() == owner && previous != 0 && IsWindowVisible(previous))
                    SetForegroundWindow(previous);
            }
        }
        finally
        {
            IsOpen = false;
            DestroyMenu(menu);
        }
    }

    private static void Add(nint menu, uint id, string text) => AppendMenuW(menu, 0, id, text);
}
