using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Rendering;
using static ClaudePetryk.Taskbar.Native;

namespace ClaudePetryk.Taskbar;

/// <summary>
/// Puts widget frames on the primary taskbar, centred in the free space left of the centred icons. Default surface (b): a
/// child window of Shell_TrayWnd on its own thread; fallback (a): a top-most tool window, used when
/// <see cref="TaskbarHostOptions.ForceTopLevel"/> is set, after 3 failed embeddings, or when the surface thread stops
/// pumping. The host only places and hides; the app picks the widget mode (<see cref="Placement.Decide"/>).
/// Create, start and dispose on the UI thread; <see cref="Present"/> may be called from any thread. Every event is raised
/// on the UI dispatcher. One host per thread.
/// </summary>
public sealed unsafe class TaskbarHost : IDisposable
{
    private const int TickMs = 1500, StuckTicks = 4, MaxCreateFailures = 3;

    [ThreadStatic] private static TaskbarHost? t_self;

    private readonly Dispatcher _ui;
    private SurfaceMode _mode;
    private ControllerWindow? _controller;
    private TaskbarLocator? _locator;
    private SurfaceWindow? _surface;
    private DispatcherTimer? _tick, _confirm;
    private WidgetFrame? _lastFrame;
    private readonly StabilityFilter<bool> _suppressed = new(false);
    private nint _foregroundHook;
    private int _generation, _createFailures, _raises, _foregroundFailures, _lastReconciles = -1, _stuckTicks;
    private long _lastTickAt, _lastResumeAt;
    private bool _disposed;

    public TaskbarHost(Dispatcher ui, TaskbarHostOptions options)
    {
        _ui = ui;
        _mode = options.ForceTopLevel ? SurfaceMode.TopMost : SurfaceMode.Child;
    }

    /// <summary>The applied layout; null while there is no usable taskbar (the widget is hidden then).</summary>
    public TaskbarLayout? Layout { get; private set; }

    /// <summary>Screen rectangle (physical px) of the visible widget; null while hidden.</summary>
    public Rectangle? WidgetScreenRect { get; private set; }

    public bool IsShown { get; private set; }

    /// <summary>Counters for developer checks (UIA cost, hook traffic, z-order repairs).</summary>
    internal string Stats => _locator is not { Stats: var s } l ? "not started"
        : FormattableString.Invariant($"passes {s.Passes}, full scans {s.FullScans} (last {s.LastFullMs:0} ms), slowest pass {s.SlowestMs:0} ms, ")
          + $"location events {l.LocationEvents}, surface raises {_raises}";

    /// <summary>"child" (child of Shell_TrayWnd) or "topmost" (top-level fallback).</summary>
    public string Mode => _mode == SurfaceMode.Child ? "child" : "topmost";

    public event Action<TaskbarLayout?>? LayoutChanged;
    public event Action? Clicked;
    public event Action? RightClicked;
    public event Action<bool>? HoverChanged;
    public event Action<bool>? ShownChanged;
    /// <summary>WM_SETTINGCHANGE "ImmersiveColorSet": re-read <see cref="ThemeReader.IsTaskbarLight"/>.</summary>
    public event Action? ThemeChanged;
    public event Action? Resumed;
    public event Action? TimeChanged;
    public event Action? DisplayChanged;

    public void Start()
    {
        _ui.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_controller is not null)
            return;
        t_self = this;
        _controller = new ControllerWindow(OnSignal);
        _surface = new SurfaceWindow(_controller.Hwnd, ++_generation);
        if (Volatile.Read(ref _lastFrame) is { } early)
            _surface.SetFrame(early); // presented before Start
        _locator = new TaskbarLocator(_ui);
        _locator.Changed += OnLayout;
        _confirm = new DispatcherTimer(DispatcherPriority.Normal, _ui) { Interval = TimeSpan.FromMilliseconds(300) };
        _confirm.Tick += (_, _) =>
        {
            _confirm.Stop();
            UpdateSuppression();
        };
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(TickMs), DispatcherPriority.Normal, (_, _) => Tick(), _ui);
        if (_mode == SurfaceMode.TopMost)
            InstallForegroundHook();
        Log.Info($"Taskbar host started ({Mode})");
        _locator.Start();
    }

    /// <summary>
    /// Shows the frame centred in <see cref="TaskbarLayout.GapRect"/>, or hides the widget when it does not fit. Thread-safe and
    /// non-blocking: the latest frame wins. The pixels are copied, so the caller may reuse its buffer at once.
    /// </summary>
    public void Present(WidgetFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width is <= 0 or > 4096 || frame.Height is <= 0 or > 1024 || frame.Pixels is null
            || frame.Pixels.Length < frame.Width * frame.Height * 4)
            throw new ArgumentException("Expected Width x Height premultiplied BGRA pixels (stride Width * 4).", nameof(frame));
        // The renderer reuses a ring of buffers, while the surface thread paints later and repaints after re-creating its window.
        frame = new WidgetFrame(frame.Width, frame.Height, frame.Pixels.AsSpan(0, frame.Width * frame.Height * 4).ToArray());
        Volatile.Write(ref _lastFrame, frame);
        Volatile.Read(ref _surface)?.SetFrame(frame);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _ui.VerifyAccess();
        _disposed = true;
        _tick?.Stop();
        _confirm?.Stop();
        if (_foregroundHook != 0)
            UnhookWinEvent(_foregroundHook);
        _foregroundHook = 0;
        _locator?.Dispose();
        _surface?.Dispose();
        _controller?.Dispose();
        if (t_self == this)
            t_self = null;
        if (_controller is not null)
            Log.Info("Taskbar host stopped");
    }

    private void Raise(Action action) => _ui.BeginInvoke(DispatcherPriority.Normal, action);

    private void OnLayout(TaskbarLayout? layout)
    {
        Layout = layout;
        Log.Info(layout is null
            ? "Taskbar layout: none, widget hidden"
            : $"Taskbar layout: gap {TaskbarGeometry.Format(layout.GapRect)}, taskbar {TaskbarGeometry.Format(layout.TrayRect)}, "
              + $"DPI {layout.Dpi}, left obstacle {(layout.WidgetsButtonFound ? "found" : "none")}, right bound {layout.Source}");
        PublishTarget();
        Raise(() => LayoutChanged?.Invoke(layout));
    }

    private void PublishTarget()
    {
        var l = Layout;
        _surface?.SetTarget(l is null
            ? null
            : new SurfaceTarget(_mode, l.TrayHwnd, l.TrayRect, l.GapRect, l.BandTop, l.BandBottom, _mode == SurfaceMode.TopMost && _suppressed.Applied));
    }

    private void Tick()
    {
        var now = Environment.TickCount64;
        if (_lastTickAt != 0 && now - _lastTickAt > 30_000)
            OnResumed($"timer gap of {(now - _lastTickAt) / 1000} s"); // Modern Standby does not always send WM_POWERBROADCAST
        _lastTickAt = now;
        _locator!.Request();
        CheckSurfaceThread();
        _surface!.Reconcile();
        if (_mode == SurfaceMode.TopMost)
            UpdateSuppression();
    }

    private void OnSignal(ControllerSignal signal, nint wParam, nint lParam)
    {
        switch (signal)
        {
            case ControllerSignal.SurfaceNote:
                OnSurfaceNote((SurfaceWindow.Note)wParam, (int)lParam);
                break;
            case ControllerSignal.TaskbarCreated:
                Log.Info("TaskbarCreated: Explorer restarted, embedding again");
                _locator?.Request(full: true);
                _surface?.Reconcile();
                break;
            case ControllerSignal.SettingChanged:
                _locator?.Request(full: true);
                break;
            case ControllerSignal.ThemeChanged:
                Raise(() => ThemeChanged?.Invoke());
                break;
            case ControllerSignal.DisplayChanged:
                _locator?.Request(full: true);
                Raise(() => DisplayChanged?.Invoke());
                break;
            case ControllerSignal.Resumed:
                OnResumed($"power broadcast 0x{wParam:X}");
                break;
            case ControllerSignal.TimeChanged:
                Raise(() => TimeChanged?.Invoke());
                break;
        }
    }

    private void OnResumed(string reason)
    {
        var now = Environment.TickCount64;
        if (_lastResumeAt != 0 && now - _lastResumeAt < 10_000)
            return; // both power broadcasts and the timer gap usually report the same wake-up
        _lastResumeAt = now;
        Log.Info($"Resumed ({reason})");
        _locator?.Request(full: true);
        _surface?.Reconcile();
        Raise(() => Resumed?.Invoke());
    }

    private void OnSurfaceNote(SurfaceWindow.Note note, int generation)
    {
        if (_surface is not { } surface || generation != surface.Generation)
            return; // from an abandoned surface
        switch (note)
        {
            case SurfaceWindow.Note.Clicked or SurfaceWindow.Note.RightClicked:
                var (right, before) = (note == SurfaceWindow.Note.RightClicked, surface.ForegroundBeforePress);
                Raise(() =>
                {
                    (right ? RightClicked : Clicked)?.Invoke();
                    KeepForeground(before); // after the handler: a popup or menu it opened keeps the foreground
                });
                break;
            case SurfaceWindow.Note.HoverOn or SurfaceWindow.Note.HoverOff:
                var hover = note == SurfaceWindow.Note.HoverOn;
                Raise(() => HoverChanged?.Invoke(hover));
                break;
            case SurfaceWindow.Note.Placed:
                var placement = surface.LastPlacement;
                WidgetScreenRect = placement.Shown ? placement.ScreenRect : null;
                if (placement.Shown != IsShown)
                {
                    var shown = IsShown = placement.Shown;
                    Raise(() => ShownChanged?.Invoke(shown));
                }
                break;
            case SurfaceWindow.Note.Created:
                _createFailures = 0;
                Log.Info($"Taskbar surface window created ({Mode})");
                break;
            case SurfaceWindow.Note.CreateFailed:
                _createFailures++;
                if (_createFailures <= MaxCreateFailures || _createFailures % 100 == 0)
                    Log.Warn($"Taskbar surface window could not be created or painted ({Mode}, Win32 error {surface.LastErrorCode}, attempt {_createFailures})");
                if (_createFailures >= MaxCreateFailures && _mode == SurfaceMode.Child)
                    SwitchToTopMost($"embedding into Shell_TrayWnd failed {MaxCreateFailures} times");
                break;
            case SurfaceWindow.Note.Raised:
                if (++_raises <= 5 || _raises % 100 == 0)
                    Log.Info($"Taskbar surface was covered by 0x{surface.LastAbove:X} ({ClassNameOf(surface.LastAbove)}); raised it (time {_raises})");
                break;
            case SurfaceWindow.Note.Error:
                Log.Error("Taskbar surface thread error", surface.TakeError());
                break;
        }
    }

    /// <summary>
    /// A press on a child of Shell_TrayWnd makes the taskbar's input queue the foreground queue (only a top-level
    /// WS_EX_NOACTIVATE window avoids that; MA_NOACTIVATE just leaves it without an active window), so the app the user was
    /// typing in loses the keyboard. Runs after the click handlers: when none of our visible windows (popup, settings) took
    /// the foreground, give it back; allowed because this process received the last input. Not at the press: that
    /// cross-process switch completes later and could deactivate (and so close) the popup the click opens.
    /// </summary>
    private void KeepForeground(nint previous)
    {
        var now = GetForegroundWindow();
        if (previous == 0 || now == previous || !IsWindow(previous))
            return;
        if (now != 0 && now != Layout?.TrayHwnd && !IsHiddenOwnWindow(now))
            return; // a window of ours took it on purpose (or the user moved on); a hidden one is the menu's owner after Esc
        if ((GetWindowLongPtr(previous, GWL_EXSTYLE) & (WS_EX_TOPMOST | WS_EX_TOOLWINDOW)) != 0)
            return; // shell flyouts and our popups are top-most tool windows that close on a taskbar click, as they should
        if (!SetForegroundWindow(previous) && _foregroundFailures++ < 3)
            Log.Warn($"Could not give the foreground back to 0x{previous:X} after a click on the widget");
    }

    private static bool IsHiddenOwnWindow(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var process);
        return process == (uint)Environment.ProcessId && !IsWindowVisible(hwnd);
    }

    private void SwitchToTopMost(string reason)
    {
        Log.Warn($"Taskbar widget switches to the top-level fallback: {reason}");
        (_mode, _createFailures) = (SurfaceMode.TopMost, 0);
        InstallForegroundHook();
        PublishTarget(); // the surface sees the new mode, drops the child and creates the top-level window
        _surface?.Reconcile();
    }

    /// <summary>
    /// Watchdog: the surface thread answers one reconcile per tick. If it stops pumping (it never should: no locks, IO or
    /// cross-process calls there), a child surface would also freeze taskbar input, so replace it with a top-level one.
    /// </summary>
    private void CheckSurfaceThread()
    {
        var reconciles = _surface!.Reconciles;
        if (_lastReconciles < 0 || reconciles != _lastReconciles)
        {
            (_lastReconciles, _stuckTicks) = (reconciles, 0);
            return;
        }
        if (++_stuckTicks < StuckTicks)
            return;
        Log.Error($"Taskbar surface thread has not pumped messages for {StuckTicks * TickMs / 1000.0:0.#} s; replacing it with a top-level surface");
        _surface.Abandon();
        _mode = SurfaceMode.TopMost;
        Volatile.Write(ref _surface, new SurfaceWindow(_controller!.Hwnd, ++_generation));
        (_lastReconciles, _stuckTicks) = (-1, 0);
        InstallForegroundHook();
        PublishTarget();
        if (Volatile.Read(ref _lastFrame) is { } frame)
            _surface.SetFrame(frame);
    }

    // ---- top-level fallback: lift over the taskbar when it is activated, hide with it (auto-hide, fullscreen) ----
    private void InstallForegroundHook()
    {
        if (_foregroundHook == 0)
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, &OnForeground, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnForeground(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (t_self is not { _mode: SurfaceMode.TopMost } self)
            return;
        try
        {
            // Only re-raise when the taskbar itself was activated (it then covers us), so we never go above menus or popups.
            if (hwnd != 0 && hwnd == self.Layout?.TrayHwnd)
                self._surface?.Raise();
            self.UpdateSuppression();
        }
        catch (Exception e)
        {
            Log.Error("Foreground hook failed", e);
        }
    }

    private void UpdateSuppression()
    {
        var hide = Layout is not null && TrayInfo.Read() is { } tray
            && (TaskbarGeometry.IsTrayHidden(tray.Rect, tray.Monitor) || IsFullscreenOnTaskbarMonitor(tray));
        if (_suppressed.Offer(hide))
        {
            Log.Info(hide ? "Taskbar hidden (auto-hide or fullscreen app): top-level widget hidden" : "Taskbar visible again");
            PublishTarget();
        }
        else if (_suppressed.HasPending)
            _confirm?.Start(); // confirm with a second read before hiding or showing
    }

    private static bool IsFullscreenOnTaskbarMonitor(TrayInfo tray)
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0 || IsIconic(foreground))
            return false;
        GetWindowThreadProcessId(foreground, out var process);
        GetWindowThreadProcessId(tray.Hwnd, out var shell);
        if (process == (uint)Environment.ProcessId || process == shell)
            return false; // our own popups, the desktop, Start and thumbnails
        int cloaked;
        if (DwmGetWindowAttribute(foreground, DWMWA_CLOAKED, &cloaked, sizeof(int)) == 0 && cloaked != 0)
            return false;
        if (MonitorFromWindow(foreground, MONITOR_DEFAULTTONULL) != MonitorFromWindow(tray.Hwnd, MONITOR_DEFAULTTOPRIMARY))
            return false;
        RECT frame;
        var rect = DwmGetWindowAttribute(foreground, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, (uint)sizeof(RECT)) == 0
            ? frame.ToRectangle()
            : WindowRect(foreground) ?? Rectangle.Empty;
        return TaskbarGeometry.CoversMonitor(rect, tray.Monitor);
    }
}
