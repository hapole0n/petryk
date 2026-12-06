using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ClaudePetryk.Infrastructure;
using static ClaudePetryk.Taskbar.Native;

namespace ClaudePetryk.Taskbar;

/// <summary>DisplayState: wParam = GUID_CONSOLE_DISPLAY_STATE data (0 off, 1 on, 2 dimmed).</summary>
internal enum ControllerSignal { SurfaceNote, TaskbarCreated, SettingChanged, ThemeChanged, DisplayChanged, Resumed, TimeChanged, DisplayState }

/// <summary>
/// Hidden normal top-level window on the UI thread. Broadcasts (TaskbarCreated, WM_SETTINGCHANGE, WM_DISPLAYCHANGE, power,
/// time) reach only top-level windows, and never message-only ones, so a taskbar child could not get them. It also receives
/// the surface thread's notes and the console display state (on, off, dimmed). One per thread.
/// </summary>
internal sealed unsafe class ControllerWindow : IDisposable
{
    public const string ClassName = "ClaudePetryk.TaskbarController";

    [ThreadStatic] private static ControllerWindow? t_self;

    private readonly Action<ControllerSignal, nint, nint> _handler;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private nint _displayNotify;
    private int _errors;

    public ControllerWindow(Action<ControllerSignal, nint, nint> handler)
    {
        _handler = handler;
        RegisterClass(ClassName, &WndProcEntry);
        t_self = this;
        Hwnd = CreateWindowEx(WS_EX_TOOLWINDOW, ClassName, "ClaudePetryk taskbar controller", WS_POPUP, 0, 0, 0, 0, 0, 0,
            GetModuleHandle(null), 0);
        if (Hwnd == 0)
            throw new InvalidOperationException($"Could not create the taskbar controller window (error {Marshal.GetLastPInvokeError()})");
        _displayNotify = RegisterPowerSettingNotification(Hwnd, in GUID_CONSOLE_DISPLAY_STATE, DEVICE_NOTIFY_WINDOW_HANDLE);
        if (_displayNotify == 0)
            Log.Warn($"Display state notifications unavailable (error {Marshal.GetLastPInvokeError()})");
    }

    public nint Hwnd { get; private set; }

    public void Dispose()
    {
        if (_displayNotify != 0)
            UnregisterPowerSettingNotification(_displayNotify);
        _displayNotify = 0;
        if (Hwnd != 0)
            DestroyWindow(Hwnd);
        Hwnd = 0;
        if (t_self == this)
            t_self = null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProcEntry(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (t_self is { } self)
        {
            try
            {
                if (self.Handle(msg, wParam, lParam) is { } result)
                    return result;
            }
            catch (Exception e)
            {
                if (Log.Sample(ref self._errors))
                    Log.Error($"Taskbar controller failed on message 0x{msg:X} (error {self._errors})", e);
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private nint? Handle(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case SurfaceWindow.WM_SURFACE_NOTE:
                _handler(ControllerSignal.SurfaceNote, wParam, lParam);
                return 0;
            case WM_SETTINGCHANGE:
                _handler(ControllerSignal.SettingChanged, wParam, 0);
                if (lParam != 0 && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
                    _handler(ControllerSignal.ThemeChanged, 0, 0);
                return null;
            case WM_DISPLAYCHANGE or WM_DPICHANGED:
                _handler(ControllerSignal.DisplayChanged, 0, 0);
                return null;
            case WM_POWERBROADCAST:
                if (wParam == PBT_APMRESUMEAUTOMATIC || wParam == PBT_APMRESUMESUSPEND)
                    _handler(ControllerSignal.Resumed, wParam, 0);
                else if (wParam == PBT_POWERSETTINGCHANGE && lParam != 0
                         && ((POWERBROADCAST_SETTING*)lParam)->PowerSetting == GUID_CONSOLE_DISPLAY_STATE
                         && ((POWERBROADCAST_SETTING*)lParam)->DataLength >= sizeof(uint))
                    _handler(ControllerSignal.DisplayState, (nint)((POWERBROADCAST_SETTING*)lParam)->Data, 0);
                return 1;
            case WM_TIMECHANGE:
                _handler(ControllerSignal.TimeChanged, 0, 0);
                return 0;
        }
        if (msg == _taskbarCreated && msg != 0)
        {
            _handler(ControllerSignal.TaskbarCreated, 0, 0);
            return 0;
        }
        return null;
    }
}
