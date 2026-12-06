using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Usage;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>
/// The flyout above the widget. UI thread only. Closes on deactivation (a click outside), Esc, the
/// "Open claude.ai usage" link, or <see cref="Toggle"/> while open. A 1 s timer keeps the countdowns live, only while open.
/// </summary>
public sealed class DetailsPopup
{
    public const string UsageUrl = "https://claude.ai/settings/usage";
    // A click on the widget first deactivates (and so closes) the popup, then arrives as a click: that one must not reopen it.
    private const long ReopenGuardMs = 300;

    private readonly DetailsPopupWindow _window = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private UsageView? _view;
    private MicStatus _mic = new(null, false, null, null);
    private Rectangle _anchor;
    private long _deactivatedAtMs = long.MinValue / 2;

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
            _deactivatedAtMs = Environment.TickCount64;
            Close();
        };
        _window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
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

    /// <summary>Latest data; re-renders at once when open.</summary>
    public void Update(UsageView view, MicStatus mic)
    {
        (_view, _mic) = (view, mic);
        if (IsOpen)
            Render();
    }

    /// <summary>Opens above <paramref name="anchorPx"/> (the widget, physical px), or closes when open.</summary>
    public void Toggle(Rectangle anchorPx)
    {
        if (IsOpen)
        {
            Close();
            return;
        }
        if (Environment.TickCount64 - _deactivatedAtMs < ReopenGuardMs)
            return;
        _anchor = anchorPx;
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

    public void Close()
    {
        if (!IsOpen)
            return;
        IsOpen = false;
        _tick.Stop();
        _window.Hide();
    }

    private void Render() => _window.DataContext = PopupText.Build(
        _view ?? UsageAggregator.Compose(null, null, SourceStatus.NoData, SourceStatus.NoData, DateTimeOffset.UtcNow, TimeZoneInfo.Local),
        _mic, DateTimeOffset.UtcNow, RefreshStatusText?.Invoke());

    // Ticks 20 ms after each wall-clock second, so the seconds of a countdown never skip or repeat.
    private void AlignTick() => _tick.Interval = TimeSpan.FromMilliseconds(1020 - DateTime.UtcNow.Millisecond);

    private void Place()
    {
        if (IsOpen)
            Placement.MoveAbove(_window, _anchor);
    }
}
