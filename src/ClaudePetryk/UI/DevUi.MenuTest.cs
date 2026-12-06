using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

// --dev-ui <folder> menu-test: behaviour of the right-click menu and the popup's close rules, driven by synthetic input.
// Clicks only ever land on our own windows (checked with WindowFromPoint first): a fake widget (non-activating, like the
// taskbar surface) and a helper window in a second process that plays "another app". Keys are sent only while our
// process has the foreground.
internal static partial class DevUi
{
    private const string HelperTitle = "ClaudePetryk dev helper";

    private static void RunHelper()
    {
        var w = new Window { Title = HelperTitle, Topmost = true, ShowInTaskbar = false, Background = Brushes.DimGray, Width = 300, Height = 200 };
        w.SourceInitialized += (_, _) => SetWindowPos(new WindowInteropHelper(w).Handle, 0, 150, 150, 360, 240, 0x14);
        w.Closed += (_, _) => Application.Current.Shutdown();
        w.Show();
    }

    private static async Task MenuTest(string dir, StringBuilder report)
    {
        using var helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "--dev-ui", dir, "helper" } })!;
        try
        {
            nint helperHwnd = 0;
            for (var i = 0; i < 100 && helperHwnd == 0; i++)
            {
                await Task.Delay(100);
                helperHwnd = FindWindowW(null, HelperTitle);
            }
            if (helperHwnd == 0)
                throw new InvalidOperationException("helper window did not appear");
            await Task.Delay(500);
            var helperRect = UiNative.WindowRect(helperHwnd);
            var helperPoint = new Point(helperRect.Left + helperRect.Width / 2, helperRect.Top + helperRect.Height / 2);

            var picked = new List<string>();
            var menu = new WidgetMenu();
            menu.RefreshNow += () => picked.Add("Refresh now");
            Window? settings = null;
            menu.OpenSettings += () =>
            {
                settings = new Window { Title = "settings stand-in", Width = 360, Height = 200 }; // any window of ours that activates itself
                settings.Show();
            };
            var popup = new DetailsPopup();
            popup.Update(DemoDriver.States(DateTimeOffset.UtcNow, TimeZoneInfo.Local)[0].View, new Audio.MicState(null, true, Audio.MicProblem.None, null), null);

            var widget = FakeWidget(out var widgetRect);
            widget.MouseRightButtonUp += (_, _) => menu.Show(GetCursorPos());
            widget.MouseLeftButtonUp += (_, _) => popup.Toggle(widgetRect);
            widget.Show();
            await Task.Delay(400);
            var widgetPoint = new Point(widgetRect.Left + widgetRect.Width / 2, widgetRect.Top + widgetRect.Height / 2);
            var widgetHwnd = new WindowInteropHelper(widget).Handle;

            string Fg()
            {
                var fg = UiNative.GetForegroundWindow();
                GetWindowThreadProcessId(fg, out var pid);
                return fg == helperHwnd ? "helper" : pid == Environment.ProcessId ? $"ours(0x{fg:X})" : $"other(pid {pid})";
            }
            bool MenuOpen() => UiNative.IsWindowVisible(FindWindowW("#32768", null));
            async Task<bool> Click(Point p, nint expected, bool right = false, int waitMs = 500)
            {
                if (GetAncestor(WindowFromPoint(p), 2) != expected) // GA_ROOT
                {
                    report.AppendLine($"    SKIPPED click at {p}: not our window there");
                    return false;
                }
                SetCursorPos(p.X, p.Y);
                Send(Mouse(right ? 0x8u : 0x2u), Mouse(right ? 0x10u : 0x4u));
                await Task.Delay(waitMs);
                return true;
            }
            async Task Key(ushort vk)
            {
                if (!Fg().StartsWith("ours", StringComparison.Ordinal))
                {
                    report.AppendLine($"    SKIPPED key 0x{vk:X}: foreground is {Fg()}");
                    return;
                }
                Send(Keyboard(vk, false), Keyboard(vk, true));
                await Task.Delay(400);
            }

            report.AppendLine("menu:");
            await Click(helperPoint, helperHwnd);
            report.AppendLine($"  start: foreground {Fg()}");

            await Click(widgetPoint, widgetHwnd, right: true);
            report.AppendLine($"  opened at cursor {widgetPoint}: menu open {MenuOpen()} {UiNative.WindowRect(FindWindowW("#32768", null))}, foreground {Fg()}");
            await Click(helperPoint, helperHwnd);
            report.AppendLine($"  click on another app: menu open {MenuOpen()}, foreground {Fg()}");

            await Click(widgetPoint, widgetHwnd, right: true);
            report.AppendLine($"  opened: menu open {MenuOpen()}, foreground {Fg()}");
            await Key(0x1B); // Esc
            report.AppendLine($"  Esc: menu open {MenuOpen()}, foreground {Fg()}");

            await Click(widgetPoint, widgetHwnd, right: true);
            picked.Clear();
            await Key(0x28); // Down: first item
            await Key(0x0D); // Enter
            report.AppendLine($"  Down+Enter: picked [{string.Join(", ", picked)}], menu open {MenuOpen()}, foreground {Fg()}");
            if (MenuOpen())
                EndMenu();

            await Click(widgetPoint, widgetHwnd, right: true);
            await Key(0x28);
            await Key(0x28); // second item: Settings
            await Key(0x0D);
            var settingsHwnd = settings is null ? 0 : new WindowInteropHelper(settings).Handle;
            report.AppendLine($"  Settings: window opened {settingsHwnd != 0}, it has the foreground {settingsHwnd != 0 && UiNative.GetForegroundWindow() == settingsHwnd} ({Fg()})");
            settings?.Close();
            await Task.Delay(300);

            report.AppendLine("popup:");
            await Click(helperPoint, helperHwnd);
            await Click(widgetPoint, widgetHwnd);
            report.AppendLine($"  widget click: open {popup.IsOpen}, foreground {Fg()}");
            await Click(widgetPoint, widgetHwnd);
            report.AppendLine($"  widget click again (toggle): open {popup.IsOpen}, foreground {Fg()}");
            await Click(widgetPoint, widgetHwnd);
            await Click(helperPoint, helperHwnd, waitMs: 50); // deactivates the popup...
            popup.Toggle(widgetRect); // ...and a widget click arriving right after must not reopen it
            report.AppendLine($"  click outside, toggle 50 ms later: open {popup.IsOpen} (expect False), foreground {Fg()}");
            await Task.Delay(400);
            popup.Toggle(widgetRect);
            await Task.Delay(300);
            report.AppendLine($"  toggle 450 ms later: open {popup.IsOpen} (expect True), foreground {Fg()}");
            await Key(0x1B);
            report.AppendLine($"  Esc: open {popup.IsOpen} (expect False), foreground {Fg()}");
            widget.Close();
        }
        finally
        {
            try { helper.Kill(); } catch (InvalidOperationException) { }
        }
    }

    // A stand-in for the taskbar surface: topmost, never activated by clicks.
    private static Window FakeWidget(out Rectangle rect)
    {
        rect = new Rectangle(900, 600, 200, 60);
        var r = rect;
        var w = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false, ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(0x26, 0x55, 0x87)), Title = "fake widget",
        };
        w.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            UiNative.AddExStyle(hwnd, UiNative.WS_EX_NOACTIVATE | UiNative.WS_EX_TOOLWINDOW);
            SetWindowPos(hwnd, 0, r.X, r.Y, r.Width, r.Height, 0x14);
        };
        return w;
    }

    private static Input Mouse(uint flags) => new() { Type = 0, Mouse = new MouseInput { Flags = flags } };

    private static Input Keyboard(ushort vk, bool up) => new() { Type = 1, Keyboard = new KeyboardInput { Vk = vk, Flags = up ? 2u : 0 } };

    private static void Send(params Input[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    [StructLayout(LayoutKind.Explicit)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInput Mouse;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx, Dy;
        public uint Data, Flags, Time;
        public nint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public nint Extra;
    }

    [LibraryImport("user32.dll")]
    private static partial uint SendInput(uint count, [In] Input[] inputs, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Pt
    {
        public int X, Y;
    }

    private static Point GetCursorPos() => GetCursorPos(out var p) ? new Point(p.X, p.Y) : Point.Empty;

    private static nint WindowFromPoint(Point p) => WindowFromPoint(new Pt { X = p.X, Y = p.Y });

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Pt p);

    [LibraryImport("user32.dll")]
    private static partial nint WindowFromPoint(Pt p);

    [LibraryImport("user32.dll")]
    private static partial nint GetAncestor(nint hwnd, uint flags);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
