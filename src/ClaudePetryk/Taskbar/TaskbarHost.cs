using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Rendering;
using static ClaudePetryk.Taskbar.Native;

namespace ClaudePetryk.Taskbar;

/// <summary>
/// Puts widget frames on the primary taskbar, in the free space left of the centred icons (centred between the Widgets
/// button and Start, or at the taskbar's left edge when there is no Widgets button). Default surface (b): a
/// child window of Shell_TrayWnd on its own thread; fallback (a): a top-most tool window, used when
/// <see cref="TaskbarHostOptions.ForceTopLevel"/> is set or after 3 failed embeddings (until Explorer restarts). If the child
/// surface's thread stops pumping, <see cref="SurfaceHung"/> asks the app to restart with the fallback.
/// The host only places and hides; the app picks the widget mode (<see cref="Placement.Decide"/>).
/// Create, start and dispose on the UI thread; <see cref="Present"/> may be called from any thread. Every event is raised
/// on the UI dispatcher. One host per thread.
/// </summary>
public sealed unsafe class TaskbarHost : IDisposable
{
    private const int TickMs = 1500, StuckTicks = 4, MaxCreateFailures = 3, ProbeMs = 500;

    [ThreadStatic] private static TaskbarHost? t_self;

    private readonly Dispatcher _ui;
    private readonly bool _forceTopLevel;
    private SurfaceMode _mode;
    private ControllerWindow? _controller;
    private TaskbarLocator? _locator;
    private SurfaceWindow? _surface;
    private DispatcherTimer? _tick, _confirm;
    private WidgetFrame? _lastFrame;
    private readonly StabilityFilter<bool> _suppressed = new(false);
    private nint _foregroundHook;
    private int _generation, _createFailures, _raises, _foregroundFailures, _lastReconciles = -1, _stuckTicks, _surfaceErrors, _hookErrors;
    private long _lastTickAt, _lastResumeAt;
    private bool _disposed, _hangReported, _explorerSlowLogged, _swapped;
    private bool? _displayOn;

    public TaskbarHost(Dispatcher ui, TaskbarHostOptions options)
    {
        _ui = ui;
        _forceTopLevel = options.ForceTopLevel;
        _mode = _forceTopLevel ? SurfaceMode.TopMost : SurfaceMode.Child;
    }

    /// <summary>The applied layout; null while there is no usable taskbar (the widget is hidden then).</summary>
    public TaskbarLayout? Layout { get; private set; }

    /// <summary>Screen rectangle (physical px) of the visible widget; null while hidden.</summary>
    public Rectangle? WidgetScreenRect { get; private set; }

    /// <summary>
    /// The widget can be seen: its window is shown, and the taskbar is neither auto-hidden nor under a fullscreen window (a
    /// child surface stays shown there). Animation follows this.
    /// </summary>
    public bool IsShown { get; private set; }

    /// <summary>The window that had the foreground before the press of the latest click (set before Clicked / RightClicked).</summary>
    public nint ForegroundBeforeClick { get; private set; }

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

    /// <summary>The console display went off (false) or on (true; dimmed counts as on). Raised on change; the first report follows Start.</summary>
    public event Action<bool>? DisplayStateChanged;

    /// <summary>
    /// The child surface's thread stopped pumping while Explorer still answers. Its window keeps taskbar input frozen until
    /// this process exits (only the owning thread can destroy it), so restart with <see cref="TaskbarHostOptions.ForceTopLevel"/>.
    /// Raised once.
    /// </summary>
    public event Action? SurfaceHung;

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
    /// Shows the frame in <see cref="TaskbarLayout.GapRect"/> (see <see cref="Placement.Place"/>), or hides the widget when it does not fit. Thread-safe and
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
            : new SurfaceTarget(_mode, l.TrayHwnd, l.TrayRect, l.GapRect, l.BandTop, l.BandBottom, _mode == SurfaceMode.TopMost && _suppressed.Applied,
                !l.WidgetsButtonFound));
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
        UpdateSuppression(); // both modes: a covered child stays shown, but IsShown (and so the animation) must not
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
                _createFailures = 0;
                if (_mode == SurfaceMode.TopMost && !_forceTopLevel)
                    SwitchMode(SurfaceMode.Child, "Explorer restarted, the new taskbar may take the child window");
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
            case ControllerSignal.DisplayState:
                OnDisplayState(wParam != 0); // 0 off, 1 on, 2 dimmed
                break;
        }
    }

    // Own method: a lambda capturing a switch local would allocate its closure on every signal.
    private void OnDisplayState(bool on)
    {
        if (_displayOn == on)
            return;
        _displayOn = on;
        Log.Info($"Display {(on ? "on" : "off")}");
        Raise(() => DisplayStateChanged?.Invoke(on));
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
                    ForegroundBeforeClick = before;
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
                UpdateShown();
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
                    SwitchMode(SurfaceMode.TopMost, $"embedding into Shell_TrayWnd failed {MaxCreateFailures} times");
                break;
            case SurfaceWindow.Note.Raised:
                if (++_raises <= 5 || _raises % 100 == 0)
                    Log.Info($"Taskbar surface was covered by 0x{surface.LastAbove:X} ({ClassNameOf(surface.LastAbove)}); raised it (time {_raises})");
                break;
            case SurfaceWindow.Note.Error:
                var error = surface.TakeError();
                if (Log.Sample(ref _surfaceErrors))
                    Log.Error($"Taskbar surface thread error (error {_surfaceErrors})", error);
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

    private void SwitchMode(SurfaceMode mode, string reason)
    {
        Log.Warn($"Taskbar widget switches to {(mode == SurfaceMode.Child ? "the child window" : "the top-level fallback")}: {reason}");
        (_mode, _createFailures) = (mode, 0);
        if (mode == SurfaceMode.TopMost)
        {
            InstallForegroundHook();
            UpdateSuppression(); // the tick keeps it current in both modes; this read just shortens the confirmation
        }
        else if (_foregroundHook != 0)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = 0;
        }
        PublishTarget(); // the surface sees the new mode, drops its window and creates the other kind
        _surface?.Reconcile();
    }

    /// <summary>
    /// Watchdog: the surface thread answers one reconcile per tick, and it never should stop (no locks, IO or cross-process
    /// calls there). A stuck child keeps taskbar input frozen through the attached queue, and only its own thread can destroy
    /// it, so raise <see cref="SurfaceHung"/> for a restart; unless Explorer does not answer either: then our thread most
    /// likely waits for it, and both recover together. A stuck top-level surface freezes nothing: replace it, once.
    /// </summary>
    private void CheckSurfaceThread()
    {
        var reconciles = _surface!.Reconciles;
        if (_lastReconciles < 0 || reconciles != _lastReconciles)
        {
            (_lastReconciles, _stuckTicks, _explorerSlowLogged) = (reconciles, 0, false);
            return;
        }
        if (++_stuckTicks < StuckTicks)
            return;
        _stuckTicks = 0; // check again after another StuckTicks ticks
        var stuck = $"Taskbar surface thread has not pumped messages for {StuckTicks * TickMs / 1000.0:0.#} s";
        if (_mode == SurfaceMode.Child)
        {
            if (SendMessageTimeout(FindWindow("Shell_TrayWnd", null), WM_NULL, 0, 0, SMTO_BLOCK | SMTO_ABORTIFHUNG, ProbeMs, out _) == 0)
            {
                if (!_explorerSlowLogged)
                    Log.Warn($"{stuck}, and Explorer's taskbar does not answer within {ProbeMs} ms either: waiting for Explorer");
                _explorerSlowLogged = true;
            }
            else if (!_hangReported)
            {
                _hangReported = true;
                Log.Error($"{stuck} while Explorer answers: taskbar input stays frozen until this process exits; restarting with the top-level window");
                Raise(() => SurfaceHung?.Invoke());
            }
            return;
        }
        if (_swapped)
            return;
        _swapped = true;
        Log.Error($"{stuck}; replacing the top-level surface (once)");
        _surface.Abandon();
        Volatile.Write(ref _surface, new SurfaceWindow(_controller!.Hwnd, ++_generation));
        _lastReconciles = -1;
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
            if (Log.Sample(ref self._hookErrors))
                Log.Error($"Foreground hook failed (error {self._hookErrors})", e);
        }
    }

    /// <summary>
    /// Auto-hidden taskbar or fullscreen window on its monitor: the top-level fallback hides itself (a child goes with the
    /// taskbar anyway), and in both modes <see cref="IsShown"/> turns false so the animation pauses. Kernel reads only.
    /// </summary>
    private void UpdateSuppression()
    {
        var hide = Layout is not null && TrayInfo.Read() is { } tray
            && (TaskbarGeometry.IsTrayHidden(tray.Rect, tray.Monitor) || IsFullscreenOnTaskbarMonitor(tray));
        if (_suppressed.Offer(hide))
        {
            Log.Info(hide
                ? $"Taskbar hidden (auto-hide or fullscreen app): {(_mode == SurfaceMode.TopMost ? "top-level widget hidden" : "animation paused")}"
                : "Taskbar visible again");
            PublishTarget();
            UpdateShown();
        }
        else if (_suppressed.HasPending)
            _confirm?.Start(); // confirm with a second read before hiding or showing
    }

    private void UpdateShown()
    {
        var shown = _surface?.LastPlacement.Shown == true && !_suppressed.Applied;
        if (shown == IsShown)
            return;
        IsShown = shown;
        Raise(() => ShownChanged?.Invoke(shown));
    }

    private static bool IsFullscreenOnTaskbarMonitor(TrayInfo tray)
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0 || IsIconic(foreground))
            return false;
        if (IsZoomed(foreground) && (GetWindowLongPtr(foreground, GWL_STYLE) & WS_CAPTION) == WS_CAPTION)
            return false; // a maximised app window also covers the monitor when the taskbar auto-hides, but is no fullscreen app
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
