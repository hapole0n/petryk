using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Threading;
using ClaudePetryk.Infrastructure;
using Microsoft.Win32;
using static ClaudePetryk.Taskbar.Native;
using WpfRect = System.Windows.Rect;

namespace ClaudePetryk.Taskbar;

/// <summary>Win32 facts about the primary taskbar. Kernel reads only: safe even when Explorer hangs.</summary>
internal readonly record struct TrayInfo(nint Hwnd, Rectangle Rect, int Dpi, Rectangle Monitor, bool MonitorIsPrimary, Rectangle? Win32Start)
{
    public static unsafe TrayInfo? Read()
    {
        var tray = FindWindow("Shell_TrayWnd", null); // always the taskbar of the primary monitor
        if (WindowRect(tray) is not { } rect)
            return null;
        var info = new MONITORINFO { CbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfo(MonitorFromWindow(tray, MONITOR_DEFAULTTOPRIMARY), ref info);
        // The hidden legacy Start window follows the XAML Start button within 1 px; ignore it until it has a place.
        var start = WindowRect(FindWindowEx(tray, 0, "Start", null));
        if (start is { } s && (s.Width <= 0 || s.Height <= 0 || !rect.Contains(s)))
            start = null;
        return new TrayInfo(tray, rect, (int)GetDpiForWindow(tray), info.Monitor.ToRectangle(), (info.Flags & MONITORINFOF_PRIMARY) != 0, start);
    }

    /// <summary>HKCU ...\Explorer\Advanced\TaskbarDa = 0: the Widgets button is switched off. Missing or unreadable: it may be on.</summary>
    public static bool WidgetsSwitchedOff()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("TaskbarDa") is 0;
        }
        catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The left bound to assume while UIA has not answered on this taskbar yet (see <see cref="TaskbarGeometry.AssumedLeftBound"/>).</summary>
    public int? AssumedLeftBound() => TaskbarGeometry.AssumedLeftBound(Rect, Dpi, WidgetsSwitchedOff());
}

/// <summary>One locator pass: the candidate layout plus what it was built from (for logs and --diagnostics).</summary>
internal sealed record TaskbarScan(TaskbarLayout? Layout, TrayInfo? Tray, Rectangle? UiaStart, int? UiaRepeaterLeft, string? LeftObstacle,
    Rectangle? LeftRect, bool FullScan, int ElementCount, string? UiaError, TimeSpan Elapsed);

/// <summary>
/// UI Automation on its own MTA thread, one request at a time. UIA calls go into Explorer and can block (up to UIA's own
/// timeouts) when it hangs, so nothing waits for this thread: the locator treats a request older than 2 s as timed out and
/// bounds the widget with Win32 data meanwhile. Elements are cached between requests: a full tree scan only at start, after
/// a failure or a topology signal, and every <see cref="FullScanEvery"/> requests (the Widgets button can appear without
/// moving anything); otherwise two live BoundingRectangle reads (~0.5 ms each).
/// </summary>
internal sealed class UiaWorker : IDisposable
{
    private const int FullScanEvery = 20;
    private sealed record Job(bool Full, Action<TaskbarScan> Done);

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly int _ownProcessId = Environment.ProcessId;
    private volatile bool _stop;
    private Job? _job;

    // UIA-thread state.
    private CacheRequest? _cache;
    private nint _tray;
    private AutomationElement? _start, _repeater, _left;
    private string? _leftName;
    private int? _lastLeft;
    private bool _answered; // a pass succeeded on this taskbar window, so _lastLeft is known
    private int _sinceFull, _fullFailures;
    private long _nextFullAt;

    public UiaWorker()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "ClaudePetryk.TaskbarUia" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public bool IsBusy => Volatile.Read(ref _job) is not null;

    /// <summary>Queues a pass unless one is running; <paramref name="done"/> runs on the UIA thread.</summary>
    public bool TryPost(bool full, Action<TaskbarScan> done)
    {
        if (Interlocked.CompareExchange(ref _job, new Job(full, done), null) is not null)
            return false;
        _wake.Set();
        return true;
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(500); // a call stuck in a hung Explorer must not hold up exit (background thread)
    }

    private void Run()
    {
        while (true)
        {
            _wake.WaitOne();
            if (_stop)
                return;
            if (Volatile.Read(ref _job) is not { } job)
                continue;
            TaskbarScan scan;
            try
            {
                scan = Scan(job.Full);
            }
            catch (Exception e)
            {
                DropElements();
                scan = new TaskbarScan(null, null, null, null, null, null, job.Full, 0, $"{e.GetType().Name}: {e.Message}", TimeSpan.Zero);
            }
            Volatile.Write(ref _job, null);
            try
            {
                job.Done(scan);
            }
            catch (Exception)
            {
                // The callback only marshals to the UI thread (or sets an event for --diagnostics); nothing to do here.
            }
        }
    }

    private TaskbarScan Scan(bool full)
    {
        var watch = Stopwatch.StartNew();
        if (TrayInfo.Read() is not { } tray)
        {
            DropElements();
            (_tray, _lastLeft, _answered) = (0, null, false);
            return new TaskbarScan(null, null, null, null, null, null, full, 0, "no Shell_TrayWnd", watch.Elapsed);
        }
        if (tray.Hwnd != _tray)
        {
            DropElements();
            (_tray, _lastLeft, _answered, _fullFailures, _nextFullAt, full) = (tray.Hwnd, null, false, 0, 0, true);
        }
        full |= (_start is null && _repeater is null) || ++_sinceFull >= FullScanEvery;
        if (full && Environment.TickCount64 < _nextFullAt)
            full = false; // backing off after failed scans; Win32 bounds meanwhile

        int count = 0;
        string? error = null;
        Rectangle? start = null, left = null;
        int? repeaterLeft = null;
        try
        {
            if (full)
                count = FullScan(tray);
            if (_start is null && _repeater is null)
                throw new InvalidOperationException("neither StartButton nor TaskbarFrameRepeater found");
            if (_start is not null)
                start = Live(_start) is { Width: > 0 } s ? s : throw new ElementNotAvailableException("StartButton has no bounds");
            else
                repeaterLeft = RepeaterLeft() ?? throw new ElementNotAvailableException("TaskbarFrameRepeater has no visible children");
            if (_left is not null)
            {
                left = Live(_left) is { Width: > 0 } l ? l : null;
                if (left is null)
                    _sinceFull = FullScanEvery; // the obstacle went away: look again next time
            }
            (_lastLeft, _answered, _fullFailures) = (left?.Right, true, 0);
        }
        catch (Exception e)
        {
            error = $"{e.GetType().Name}: {e.Message}";
            DropElements();
            if (full)
                _nextFullAt = Environment.TickCount64 + Math.Min(60_000, 3_000L << Math.Min(_fullFailures++, 5));
        }

        var (right, band, source) = start is { } st ? (st.Left, (Rectangle?)st, "uia:StartButton")
            : repeaterLeft is { } rl ? (rl, null, "uia:TaskbarFrameRepeater")
            : tray.Win32Start is { } w ? (w.Left, w, "win32:Start")
            : ((int?)null, (Rectangle?)null, "none");
        // Without fresh UIA data keep the last obstacle seen on this taskbar: guessing "none" could cover the Widgets button.
        // Before the first good pass on it nothing is known, which is not "no obstacle" either.
        var leftBound = error is null ? left?.Right : _answered ? _lastLeft : tray.AssumedLeftBound();
        var layout = TaskbarGeometry.Compose(tray.Hwnd, tray.Rect, tray.Dpi, right, band, leftBound, source);
        return new TaskbarScan(layout, tray, start, repeaterLeft, _leftName, left, full, count, error, watch.Elapsed);
    }

    /// <summary>One cached FindAll over the raw view of Shell_TrayWnd: finds Start, the centred group and the left obstacle.</summary>
    private int FullScan(TrayInfo tray)
    {
        DropElements();
        _sinceFull = 0;
        _cache ??= CreateCache();
        AutomationElementCollection all;
        using (_cache.Activate())
            all = AutomationElement.FromHandle(tray.Hwnd).FindAll(TreeScope.Descendants, Condition.TrueCondition);
        var infos = new List<UiaElementInfo>(all.Count);
        foreach (AutomationElement e in all)
        {
            var c = e.Cached;
            var info = new UiaElementInfo(c.AutomationId ?? "", c.ClassName ?? "", ToRectangle(c.BoundingRectangle), c.IsOffscreen, c.ProcessId);
            infos.Add(info);
            if (_start is null && info.AutomationId == "StartButton" && !info.IsOffscreen && info.Rect.Width > 0)
                _start = e;
            else if (_repeater is null && info.AutomationId == "TaskbarFrameRepeater")
                _repeater = e;
        }
        var right = _start is not null ? ToRectangle(_start.Cached.BoundingRectangle).Left : RepeaterLeft() ?? tray.Win32Start?.Left;
        if (right is { } r && TaskbarGeometry.FindLeftObstacle(infos, tray.Rect, r, _ownProcessId) is var i and >= 0)
        {
            _left = all[i];
            _leftName = infos[i].AutomationId is { Length: > 0 } id ? id : infos[i].ClassName;
        }
        return all.Count;
    }

    /// <summary>Fallback right bound: the left-most visible child of the centred group.</summary>
    private int? RepeaterLeft()
    {
        if (_repeater is null)
            return null;
        AutomationElementCollection children;
        using (_cache!.Activate())
            children = _repeater.FindAll(TreeScope.Children, Condition.TrueCondition);
        int? min = null;
        foreach (AutomationElement child in children)
        {
            var r = ToRectangle(child.Cached.BoundingRectangle);
            if (!child.Cached.IsOffscreen && r.Width > 0)
                min = Math.Min(min ?? int.MaxValue, r.Left);
        }
        return min;
    }

    private void DropElements() => (_start, _repeater, _left, _leftName) = (null, null, null, null);

    private static Rectangle Live(AutomationElement e) => ToRectangle(e.Current.BoundingRectangle);

    // Outward rounding: an obstacle's right edge and Start's left edge never move into the widget.
    private static Rectangle ToRectangle(WpfRect r) =>
        r.IsEmpty || !double.IsFinite(r.Width) || !double.IsFinite(r.Height)
            ? Rectangle.Empty
            : Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top), (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));

    private static CacheRequest CreateCache()
    {
        var cache = new CacheRequest { TreeFilter = Automation.RawViewCondition, AutomationElementMode = AutomationElementMode.Full };
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ClassNameProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        return cache;
    }
}

/// <summary>
/// UI-thread side of the taskbar search. Recomputes on demand (the host's 1.5 s reconcile, TaskbarCreated, settings, display,
/// resume) and on EVENT_OBJECT_LOCATIONCHANGE from the taskbar's thread (debounced 100 ms; the hook only arms a timer). A new
/// layout is applied only when two passes in a row agree. One per thread.
/// </summary>
internal sealed unsafe class TaskbarLocator : IDisposable
{
    private const int DebounceMs = 100, ConfirmMs = 120, TimeoutMs = 2000, FullGapMs = 2000;

    [ThreadStatic] private static TaskbarLocator? t_self;

    private readonly Dispatcher _ui;
    private readonly UiaWorker _worker = new();
    private readonly StabilityFilter<TaskbarLayout> _stable = new();
    private readonly DispatcherTimer _soon;
    private bool _fullWanted, _again, _timeoutLogged, _uiaFailing;
    private long _postedAt, _lastEventAt, _lastFullAt = -FullGapMs;
    private nint _hook, _hookTray;
    private int _hookErrors;

    public TaskbarLocator(Dispatcher ui)
    {
        _ui = ui;
        _soon = new DispatcherTimer(DispatcherPriority.Normal, ui);
        _soon.Tick += (_, _) =>
        {
            _soon.Stop();
            var wait = DebounceMs - (Environment.TickCount64 - _lastEventAt);
            if (wait > 5)
                Schedule((int)wait); // events still coming: wait for the last one
            else
                Request();
        };
    }

    /// <summary>Raised on the UI thread with the newly applied layout (null = no usable taskbar: hide).</summary>
    public event Action<TaskbarLayout?>? Changed;

    public TaskbarLayout? Layout => _stable.Applied;
    public TaskbarScan? LastScan { get; private set; }
    public long LocationEvents { get; private set; }

    /// <summary>Pass counters for diagnostics: passes, full scans, last full scan and slowest pass in ms.</summary>
    public (long Passes, long FullScans, double LastFullMs, double SlowestMs) Stats { get; private set; }

    public void Start()
    {
        t_self = this;
        Request(full: true);
    }

    /// <summary>
    /// Recompute soon; <paramref name="full"/> also rediscovers the UIA elements, at most once per 2 s (settings and display
    /// broadcasts come in bursts, and a full scan walks Explorer's whole tree): a later one runs when the gap has passed.
    /// </summary>
    public void Request(bool full = false)
    {
        _fullWanted |= full;
        if (_worker.IsBusy)
        {
            _again = true;
            if (Environment.TickCount64 - _postedAt > TimeoutMs)
                WithoutUia();
            return;
        }
        var now = Environment.TickCount64;
        var fullNow = _fullWanted && now - _lastFullAt >= FullGapMs;
        if (_fullWanted && !fullNow)
            Schedule((int)(FullGapMs - (now - _lastFullAt)));
        _postedAt = now;
        if (_worker.TryPost(fullNow, scan => _ui.BeginInvoke(DispatcherPriority.Normal, () => OnScan(scan))) && fullNow)
            (_fullWanted, _lastFullAt) = (false, now);
    }

    public void Dispose()
    {
        _soon.Stop();
        if (_hook != 0)
            UnhookWinEvent(_hook);
        _hook = 0;
        _worker.Dispose();
        if (t_self == this)
            t_self = null;
    }

    private void OnScan(TaskbarScan scan)
    {
        LastScan = scan;
        _timeoutLogged = false;
        var ms = scan.Elapsed.TotalMilliseconds;
        Stats = (Stats.Passes + 1, Stats.FullScans + (scan.FullScan ? 1 : 0), scan.FullScan ? ms : Stats.LastFullMs, Math.Max(Stats.SlowestMs, ms));
        if ((scan.UiaError is not null) != _uiaFailing) // transitions only: the message text varies from pass to pass
        {
            _uiaFailing = scan.UiaError is not null;
            if (_uiaFailing)
                Log.Warn($"Taskbar UIA pass failed ({scan.UiaError}); right bound from {scan.Layout?.Source ?? "nothing"}");
            else
                Log.Info("Taskbar UIA pass works again");
        }
        EnsureHook(scan.Tray?.Hwnd ?? 0);
        Consider(scan.Layout);
        if (_again)
        {
            _again = false;
            Request();
        }
    }

    /// <summary>The UIA pass is overdue (Explorer hung or UIA slow): bound by the hidden Start window and the last obstacle.</summary>
    private void WithoutUia()
    {
        if (!_timeoutLogged)
            Log.Warn($"Taskbar UIA pass is taking more than {TimeoutMs} ms; using the Win32 Start window meanwhile");
        _timeoutLogged = true;
        var tray = TrayInfo.Read();
        var keepLeft = _stable.Applied is { } a && a.TrayHwnd == tray?.Hwnd
            ? a.WidgetsButtonFound ? a.GapRect.Left : null
            : tray?.AssumedLeftBound(); // nothing known about this taskbar yet
        Consider(tray is { } t ? TaskbarGeometry.Compose(t.Hwnd, t.Rect, t.Dpi, t.Win32Start?.Left, t.Win32Start, keepLeft, "win32:Start") : null);
    }

    private void Consider(TaskbarLayout? candidate)
    {
        if (_stable.Offer(candidate))
            Changed?.Invoke(candidate);
        else if (_stable.HasPending)
            Schedule(ConfirmMs); // confirm with a second pass shortly
    }

    private void Schedule(int ms)
    {
        if (_soon.IsEnabled)
            return;
        _soon.Interval = TimeSpan.FromMilliseconds(ms);
        _soon.Start();
    }

    private void EnsureHook(nint tray)
    {
        if (tray == _hookTray)
            return;
        if (_hook != 0)
            UnhookWinEvent(_hook);
        (_hook, _hookTray) = (0, tray);
        if (tray == 0)
            return;
        var thread = GetWindowThreadProcessId(tray, out var process);
        _hook = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, 0, &OnLocationChange, process, thread,
            WINEVENT_OUTOFCONTEXT);
        if (_hook == 0)
            Log.Warn("SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE) failed; the 1.5 s reconcile still tracks the taskbar");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnLocationChange(nint hook, uint ev, nint hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // Out-of-context: runs on the UI thread for every window move in the taskbar's thread. Only arm the debounce timer.
        if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || t_self is not { } self)
            return;
        try
        {
            self.LocationEvents++;
            self._lastEventAt = Environment.TickCount64;
            self.Schedule(DebounceMs);
        }
        catch (Exception e)
        {
            if (Log.Sample(ref self._hookErrors))
                Log.Error($"Taskbar location hook failed (error {self._hookErrors})", e);
        }
    }
}
