using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ClaudePetryk.Rendering;
using static ClaudePetryk.Taskbar.Native;

namespace ClaudePetryk.Taskbar;

/// <summary>(b) Child = child window of Shell_TrayWnd (default); (a) TopMost = top-level tool window over the taskbar (fallback).</summary>
internal enum SurfaceMode { Child, TopMost }

/// <summary>What to show where, published by the host (UI thread) and read by the surface thread. Rectangles are screen px.</summary>
internal sealed record SurfaceTarget(SurfaceMode Mode, nint Tray, Rectangle TrayRect, Rectangle Gap, int BandTop, int BandBottom,
    bool Suppressed, bool AlignLeft);

/// <summary>The latest placement the surface thread reported.</summary>
internal sealed record SurfacePlacement(bool Shown, Rectangle ScreenRect);

/// <summary>
/// The widget's raw Win32 layered window, on a dedicated thread. That thread only runs GetMessage/DispatchMessage, the window
/// procedure and UpdateLayeredWindow from a frame handed over with Interlocked.Exchange: no WPF, UIA, IO, logging or locks.
/// In child mode its input queue is attached to Explorer's taskbar thread, so it must always pump. Everything it has to say
/// goes to the controller window by PostMessage (wParam = <see cref="Note"/>, lParam = <see cref="Generation"/>).
/// </summary>
internal sealed unsafe class SurfaceWindow : IDisposable
{
    public const string ClassName = "ClaudePetryk.TaskbarSurface";
    public const uint WM_SURFACE_NOTE = WM_APP + 0x51;

    public enum Note { Clicked = 1, RightClicked, HoverOn, HoverOff, Placed, Created, CreateFailed, Raised, Error }

    private const uint MsgUpdate = WM_APP + 1, MsgReconcile = WM_APP + 2, MsgRaise = WM_APP + 3, MsgStop = WM_APP + 4;

    [ThreadStatic] private static SurfaceWindow? t_self;

    private readonly nint _controller;
    private readonly Thread _thread;
    private uint _threadId;
    private SurfaceTarget? _target;
    private WidgetFrame? _pending;
    private SurfacePlacement _placement = new(false, Rectangle.Empty);
    private Exception? _error;
    private int _updatePosted, _reconciles, _lastErrorCode;
    private nint _foregroundBeforePress, _lastAbove;
    private volatile bool _abandoned;

    // Surface-thread state.
    private nint _hwnd, _parent, _memDc, _dib, _oldBitmap, _bits, _arrow;
    private SurfaceMode _hwndMode;
    private int _dibWidth, _dibHeight;
    private Point _pos;
    private Size _size;
    private WidgetFrame? _frame;
    private bool _frameDirty, _visible, _contentValid, _tracking, _leftDown, _rightDown, _createAllowed = true;

    public SurfaceWindow(nint controller, int generation)
    {
        (_controller, Generation) = (controller, generation);
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "ClaudePetryk.TaskbarSurface", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        ready.Wait();
    }

    public int Generation { get; }

    /// <summary>Reconcile passes done; the host's watchdog expects it to grow by one per tick.</summary>
    public int Reconciles => Volatile.Read(ref _reconciles);

    public SurfacePlacement LastPlacement => Volatile.Read(ref _placement);

    /// <summary>Win32 error of the last failed window creation or UpdateLayeredWindow.</summary>
    public int LastErrorCode => Volatile.Read(ref _lastErrorCode);

    /// <summary>The foreground window seen while the cursor moved over the widget, before the last button press.</summary>
    public nint ForegroundBeforePress => Volatile.Read(ref _foregroundBeforePress);

    /// <summary>The sibling that covered the surface at the last <see cref="Note.Raised"/>.</summary>
    public nint LastAbove => Volatile.Read(ref _lastAbove);

    public Exception? TakeError() => Interlocked.Exchange(ref _error, null);

    // ---- any thread ----
    public void SetTarget(SurfaceTarget? target)
    {
        Volatile.Write(ref _target, target);
        Wake();
    }

    /// <summary>Hands the frame over; the surface keeps a reference to its pixels until the next frame.</summary>
    public void SetFrame(WidgetFrame frame)
    {
        Interlocked.Exchange(ref _pending, frame);
        Wake();
    }

    /// <summary>Checks the window still exists, has the right parent and is the top child; also lets a failed creation retry.</summary>
    public void Reconcile() => PostThreadMessage(_threadId, MsgReconcile, 0, 0);

    /// <summary>Top-level mode: lift the window back to the top of the top-most band.</summary>
    public void Raise() => PostThreadMessage(_threadId, MsgRaise, 0, 0);

    /// <summary>For a thread that stopped pumping: if it ever runs again it destroys its window and exits.</summary>
    public void Abandon()
    {
        _abandoned = true;
        PostThreadMessage(_threadId, MsgStop, 0, 0);
    }

    public void Dispose()
    {
        PostThreadMessage(_threadId, MsgStop, 0, 0);
        _thread.Join(2000);
    }

    private void Wake()
    {
        if (Interlocked.Exchange(ref _updatePosted, 1) == 0)
            PostThreadMessage(_threadId, MsgUpdate, 0, 0);
    }

    // ---- surface thread ----
    private void Run(ManualResetEventSlim ready)
    {
        t_self = this;
        PeekMessage(out _, 0, 0, 0, PM_NOREMOVE); // creates the message queue before anyone posts to this thread
        _threadId = GetCurrentThreadId();
        try
        {
            RegisterClass(ClassName, &WndProcEntry);
            _arrow = LoadCursor(0, IDC_ARROW);
            _memDc = CreateCompatibleDC(0);
        }
        catch (Exception e)
        {
            Fail(e);
        }
        ready.Set();

        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            if (msg.Hwnd == 0)
                OnThreadMessage(msg.Message);
            else
                DispatchMessage(in msg);
        }
        DestroySurface();
        FreeDib();
        if (_memDc != 0)
            DeleteDC(_memDc);
    }

    private void OnThreadMessage(uint msg)
    {
        try
        {
            switch (msg)
            {
                case MsgUpdate:
                    Volatile.Write(ref _updatePosted, 0);
                    Update();
                    break;
                case MsgReconcile:
                    Interlocked.Increment(ref _reconciles);
                    Reconcile(Volatile.Read(ref _target));
                    break;
                case MsgRaise when _visible && _hwndMode == SurfaceMode.TopMost:
                    SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    break;
                case MsgStop:
                    DestroySurface();
                    PostQuitMessage(0);
                    break;
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    private void Update()
    {
        if (_abandoned)
        {
            DestroySurface();
            PostQuitMessage(0);
            return;
        }
        if (Interlocked.Exchange(ref _pending, null) is { } frame)
            (_frame, _frameDirty) = (frame, true);
        var t = Volatile.Read(ref _target);
        var rect = t is null || t.Suppressed || _frame is null
            ? null
            : Placement.Place(t.Gap, t.BandTop, t.BandBottom, _frame.Width, _frame.Height, t.AlignLeft);
        if (rect is not { } r || !EnsureWindow(t!))
        {
            Hide();
            return;
        }

        // A child is positioned in its parent's client coordinates (Shell_TrayWnd's client origin is its top-left corner).
        var pos = t!.Mode == SurfaceMode.Child ? new Point(r.X - t.TrayRect.X, r.Y - t.TrayRect.Y) : r.Location;
        if (_frameDirty || !_contentValid || r.Size != _size)
        {
            // Content, size and position in one call, so a resized frame never shows at the old place for a moment.
            if (!Paint(pos))
            {
                Volatile.Write(ref _lastErrorCode, Marshal.GetLastPInvokeError());
                DestroySurface();
                _createAllowed = false;
                Post(Note.CreateFailed);
                return;
            }
            (_frameDirty, _contentValid, _size, _pos) = (false, true, r.Size, pos);
        }
        else if (pos != _pos) // moved only: no repaint
        {
            SetWindowPos(_hwnd, 0, pos.X, pos.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            _pos = pos;
        }
        if (!_visible)
        {
            ShowWindow(_hwnd, SW_SHOWNA);
            if (_hwndMode == SurfaceMode.TopMost)
                SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            _visible = true;
        }
        Report(true, r);
    }

    private void Reconcile(SurfaceTarget? t)
    {
        _createAllowed = true;
        if (_hwnd != 0 && !(IsWindow(_hwnd) && GetWindowThreadProcessId(_hwnd, out _) == _threadId))
            LostWindow(); // destroyed together with its parent (Explorer restarted)
        if (_hwnd != 0 && _hwndMode == SurfaceMode.Child && t is not null)
        {
            if (GetAncestor(_hwnd, GA_PARENT) != _parent)
                DestroySurface(); // re-parented behind our back: Update builds a new one
            else if (_visible && CoveredBy() is var above and not 0)
            {
                SetWindowPos(_hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                Volatile.Write(ref _lastAbove, above);
                Post(Note.Raised);
            }
        }
        Update();
    }

    /// <summary>The first visible sibling above the surface that overlaps it, else 0. Hidden legacy children do not count.</summary>
    private nint CoveredBy()
    {
        var mine = _placement.ScreenRect;
        // Bounded: Explorer reorders its children meanwhile, and an unbounded GetWindow walk can loop (Shell_TrayWnd has ~10).
        var h = GetWindow(_parent, GW_CHILD);
        for (var i = 0; i < 64 && h != 0 && h != _hwnd; i++, h = GetWindow(h, GW_HWNDNEXT))
        {
            if (IsWindowVisible(h) && WindowRect(h) is { } r && r.IntersectsWith(mine))
                return h;
        }
        return 0;
    }

    private bool EnsureWindow(SurfaceTarget t)
    {
        if (_hwnd != 0 && (_hwndMode != t.Mode || (t.Mode == SurfaceMode.Child && _parent != t.Tray)))
            DestroySurface(); // new mode or a new taskbar window
        if (_hwnd != 0)
            return true;
        if (!_createAllowed)
            return false; // after a failure, retry on the next reconcile rather than on every frame

        var child = t.Mode == SurfaceMode.Child;
        if (child && !IsWindow(t.Tray))
            return false; // Explorer restarted and the layout still names the old taskbar: no embedding failure, wait for the new one
        var ex = child
            ? WS_EX_LAYERED | WS_EX_NOPARENTNOTIFY | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            : WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
        var hwnd = CreateWindowEx(ex, ClassName, "ClaudePetryk", child ? WS_CHILD | WS_CLIPSIBLINGS : WS_POPUP,
            0, 0, 1, 1, child ? t.Tray : 0, 0, GetModuleHandle(null), 0);
        if (hwnd == 0 || (child && GetAncestor(hwnd, GA_PARENT) != t.Tray))
        {
            Volatile.Write(ref _lastErrorCode, hwnd == 0 ? Marshal.GetLastPInvokeError() : 0);
            if (hwnd != 0)
                DestroyWindow(hwnd);
            _createAllowed = false;
            Post(Note.CreateFailed);
            return false;
        }
        if (child)
        {
            // Windows 11 can leave a layered child beneath the taskbar's composition visual; re-applying WS_EX_LAYERED once
            // (before the first UpdateLayeredWindow) and HWND_TOP put it above the XAML content.
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)(ex & ~WS_EX_LAYERED));
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)ex);
            SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        (_hwnd, _parent, _hwndMode, _visible, _contentValid) = (hwnd, child ? t.Tray : 0, t.Mode, false, false);
        _pos = new Point(int.MinValue, int.MinValue);
        Post(Note.Created);
        return true;
    }

    /// <summary>Copies the frame into the DIB section and pushes it with per-pixel alpha.</summary>
    private bool Paint(Point pos)
    {
        var f = _frame!;
        if (f.Width != _dibWidth || f.Height != _dibHeight)
        {
            FreeDib();
            var header = new BITMAPINFOHEADER
            {
                Size = (uint)sizeof(BITMAPINFOHEADER), Width = f.Width, Height = -f.Height, Planes = 1, BitCount = 32, // top-down
            };
            _dib = CreateDIBSection(_memDc, in header, 0, out _bits, 0, 0);
            if (_dib == 0)
                return false;
            _oldBitmap = SelectObject(_memDc, _dib);
            (_dibWidth, _dibHeight) = (f.Width, f.Height);
        }
        // Pixels with alpha 0 let clicks fall through to the taskbar: lift them to alpha 1 (invisible) so the whole
        // rectangle stays clickable and hoverable.
        var count = f.Width * f.Height;
        fixed (byte* source = f.Pixels)
        {
            uint* s = (uint*)source, d = (uint*)_bits;
            for (var i = 0; i < count; i++)
                d[i] = (s[i] & 0xFF000000) == 0 ? 0x01000000u : s[i];
        }
        var size = new SIZE { Cx = f.Width, Cy = f.Height };
        var (origin, dst) = (new POINT(), new POINT { X = pos.X, Y = pos.Y });
        var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
        return UpdateLayeredWindow(_hwnd, 0, &dst, &size, _memDc, &origin, 0, &blend, ULW_ALPHA);
    }

    private void Hide()
    {
        if (_visible)
        {
            ShowWindow(_hwnd, SW_HIDE);
            _visible = false;
        }
        EndHover();
        Report(false, Rectangle.Empty);
    }

    private void DestroySurface()
    {
        var hwnd = _hwnd;
        _hwnd = 0;
        if (hwnd != 0)
            DestroyWindow(hwnd); // WS_EX_NOPARENTNOTIFY: Explorer gets no WM_PARENTNOTIFY
        LostWindow();
    }

    private void LostWindow()
    {
        (_hwnd, _visible, _contentValid, _leftDown, _rightDown) = (0, false, false, false, false);
        EndHover();
        Report(false, Rectangle.Empty);
    }

    private void FreeDib()
    {
        if (_dib == 0)
            return;
        SelectObject(_memDc, _oldBitmap);
        DeleteObject(_dib);
        (_dib, _bits, _dibWidth, _dibHeight) = (0, 0, 0, 0);
    }

    private void EndHover()
    {
        if (!_tracking)
            return;
        _tracking = false;
        Post(Note.HoverOff);
    }

    private void Report(bool shown, Rectangle rect)
    {
        if (_placement.Shown == shown && _placement.ScreenRect == rect)
            return;
        Volatile.Write(ref _placement, new SurfacePlacement(shown, rect));
        Post(Note.Placed);
    }

    private void Post(Note note) => PostMessage(_controller, WM_SURFACE_NOTE, (nint)note, Generation);

    private void Fail(Exception e)
    {
        Volatile.Write(ref _error, e);
        Post(Note.Error);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProcEntry(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (t_self is not { } self)
            return DefWindowProc(hwnd, msg, wParam, lParam);
        try
        {
            return self.WndProc(hwnd, msg, wParam, lParam);
        }
        catch (Exception e)
        {
            self.Fail(e);
            return 0;
        }
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            // DefWindowProc would pass these to the parent, i.e. synchronously into Explorer's taskbar thread: answer here.
            case WM_MOUSEACTIVATE:
                return MA_NOACTIVATE;
            case WM_POINTERACTIVATE:
                return PA_NOACTIVATE;
            case WM_SETCURSOR:
                SetCursor(_arrow);
                return 1;
            case WM_MOUSEWHEEL or WM_MOUSEHWHEEL or WM_APPCOMMAND or WM_CONTEXTMENU or WM_GESTURENOTIFY:
                return 0;
            case WM_GESTURE: // touch and pen; taps should still arrive as mouse clicks promoted from pointer input
                // shortcut: gestures get no default handling (DefWindowProc would send them into Explorer), untested on a touch
                // device; handle WM_POINTER* there if taps or press-and-hold do not reach the widget
                CloseGestureInfoHandle(lParam);
                return 0;
            case WM_NCHITTEST:
                return HTCLIENT;
            case WM_ERASEBKGND:
                return 1;
            case WM_MOUSEMOVE:
                // A press released outside the widget sends no button-up here: forget it once the button is seen up.
                _leftDown &= (wParam & MK_LBUTTON) != 0;
                _rightDown &= (wParam & MK_RBUTTON) != 0;
                // A press hands the foreground to the taskbar's queue before we see it: remember who had it (TaskbarHost.KeepForeground).
                if (!_leftDown && !_rightDown && GetForegroundWindow() is var foreground and not 0)
                    Volatile.Write(ref _foregroundBeforePress, foreground);
                if (!_tracking)
                {
                    var tme = new TRACKMOUSEEVENT { CbSize = (uint)sizeof(TRACKMOUSEEVENT), Flags = TME_LEAVE, HwndTrack = hwnd };
                    if (_tracking = TrackMouseEvent(ref tme))
                        Post(Note.HoverOn);
                }
                return 0;
            case WM_MOUSELEAVE: // can also come between press and release when the foreground changes: keep the press
                EndHover();
                return 0;
            case WM_LBUTTONDOWN:
                _leftDown = true;
                return 0;
            case WM_LBUTTONUP:
                if (_leftDown)
                    Post(Note.Clicked);
                _leftDown = false;
                return 0;
            case WM_RBUTTONDOWN:
                _rightDown = true;
                return 0;
            case WM_RBUTTONUP: // returning without DefWindowProc also means no WM_CONTEXTMENU
                if (_rightDown)
                    Post(Note.RightClicked);
                _rightDown = false;
                return 0;
            case WM_NCDESTROY when hwnd == _hwnd:
                LostWindow();
                break;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
