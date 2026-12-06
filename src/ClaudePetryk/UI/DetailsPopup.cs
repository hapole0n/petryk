using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Usage;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>
/// The flyout above the widget. UI thread only. Closes on deactivation (a click outside), Esc, the
/// "Open claude.ai usage" link, or <see cref="Toggle"/> while open. A 1 s timer keeps the countdowns live, only while open.
/// Esc and a second click on the widget give the foreground back to the app that had it before the popup opened.
/// </summary>
public sealed class DetailsPopup
{
    public const string UsageUrl = "https://claude.ai/settings/usage";
    // A click on the widget first deactivates (and so closes) the popup at the press, then arrives as a click at the release:
    // that one must not reopen it. A press seen on the widget swallows it for up to 5 s (a slow click; expires in case the
    // button went up elsewhere); otherwise 300 ms covers presses already released when the deactivation is handled.
    private const long ReopenGuardMs = 300, PressGuardMs = 5000;

    private readonly DetailsPopupWindow _window = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private UsageView? _view;
    private MicState _mic = new(null, false, MicProblem.None, null);
    private DateTimeOffset? _lastTriggerUtc;
    private Rectangle _anchor;
    private long _swallowUntilMs;
    private nint _restoreTo;

    public DetailsPopup()
    {
        _tick.Tick += (_, _) =>
        {
            Render();
            AlignTick();
        };
        _window.Deactivated += (_, _) =>
        {
            if (!IsOpen)
                return;
            var pressOnWidget = UiNative.PrimaryButtonDown() && UiNative.CursorPos() is { } p && _anchor.Contains(p);
            _swallowUntilMs = Environment.TickCount64 + (pressOnWidget ? PressGuardMs : ReopenGuardMs);
            Close(restore: false); // the user went somewhere else
        };
        _window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close(restore: true);
        };
        _window.SizeChanged += (_, _) => Place(); // keeps the bottom edge above the widget when the content grows
        _window.RefreshButton.Click += (_, _) =>
        {
            RefreshRequested?.Invoke();
            Render();
        };
        _window.UsageLink.Click += (_, _) =>
        {
            Close();
            Shell.Open(UsageUrl);
        };
    }

    /// <summary>"Refresh now" was clicked.</summary>
    public event Action? RefreshRequested;

    /// <summary>Shown under the button and re-read every second while open, e.g. "next refresh possible at 01:23:45".</summary>
    public Func<string>? RefreshStatusText { get; set; }

    public bool IsOpen { get; private set; }

    internal nint Handle => new WindowInteropHelper(_window).Handle;

    /// <summary>Latest data, microphone state and last “Petryk” (null = never); re-renders at once when open.</summary>
    public void Update(UsageView view, MicState mic, DateTimeOffset? lastTriggerUtc)
    {
        (_view, _mic, _lastTriggerUtc) = (view, mic, lastTriggerUtc);
        if (IsOpen)
            Render();
    }

    /// <summary>
    /// Opens above <paramref name="anchorPx"/> (the widget, physical px), or closes when open. <paramref name="previousForeground"/>
    /// is the window that had the foreground before the click: Esc and the closing click give it back.
    /// </summary>
    public void Toggle(Rectangle anchorPx, nint previousForeground = 0)
    {
        if (IsOpen)
        {
            Close(restore: true);
            return;
        }
        if (Environment.TickCount64 < _swallowUntilMs)
        {
            _swallowUntilMs = 0;
            RestoreForeground(); // the click whose press closed the popup
            return;
        }
        _anchor = anchorPx;
        _restoreTo = previousForeground;
        IsOpen = true;
        Render();
        new WindowInteropHelper(_window).EnsureHandle();
        var (work, dpi) = UiNative.MonitorOf(anchorPx);
        _window.MaxHeight = (work.Height - 2 * UiNative.Scale(Placement.GapDips, dpi)) * 96.0 / dpi; // many windows scroll
        _window.UpdateLayout();
        Place();
        _window.Show();
        if (!_window.Activate())
            Log.Warn("Details popup could not take the foreground: Esc and click-outside work only after a click into it.");
        AlignTick();
        _tick.Start();
    }

    public void Close() => Close(restore: false);

    private void Close(bool restore)
    {
        if (!IsOpen)
            return;
        IsOpen = false;
        _tick.Stop();
        if (restore)
            RestoreForeground(); // before hiding, while this process may still set it: else the taskbar ends up with it
        _window.Hide();
    }

    /// <summary>
    /// Back to the app the user came from, unless they have moved on: only while the foreground is nobody, the taskbar (a
    /// press on the widget activates it) or one of our windows. Allowed: this process received the last input.
    /// </summary>
    private void RestoreForeground()
    {
        var (target, now) = (_restoreTo, UiNative.GetForegroundWindow());
        _restoreTo = 0;
        if (target == 0 || now == target || !UiNative.IsWindowVisible(target))
            return;
        Taskbar.Native.GetWindowThreadProcessId(now, out var process);
        if (now == 0 || process == (uint)Environment.ProcessId || now == Taskbar.Native.FindWindow("Shell_TrayWnd", null))
            UiNative.SetForegroundWindow(target);
    }

    private void Render() => _window.DataContext = PopupText.Build(
        _view ?? UsageAggregator.Compose(null, null, SourceStatus.NoData, SourceStatus.NoData, DateTimeOffset.UtcNow, TimeZoneInfo.Local),
        _mic, _lastTriggerUtc, DateTimeOffset.UtcNow, RefreshStatusText?.Invoke());

    // Ticks 20 ms after each wall-clock second, so the seconds of a countdown never skip or repeat.
    private void AlignTick() => _tick.Interval = TimeSpan.FromMilliseconds(1020 - DateTime.UtcNow.Millisecond);

    private void Place()
    {
        if (IsOpen)
            Placement.MoveAbove(_window, _anchor);
    }
}
