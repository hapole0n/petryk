using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Usage;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>
/// Developer flag <c>--dev-ui [folder]</c>: shows the details popup (every demo state and every microphone state), the
/// tooltip, the menu, the settings window (also with the microphone list open) and the microphone test window (fake source:
/// listening, access denied) one after another on the real desktop, saves a PNG of each (physical pixels, from the screen)
/// and a report dev-ui.txt into the folder (default %LOCALAPPDATA%\ClaudePetryk\dev-ui), then exits.
/// It reads settings.json but never saves it, and never opens a microphone: the device list and the audio are fake.
/// </summary>
internal static partial class DevUi
{
    private const string DemoDevice = "Microphone Array (Realtek(R) Audio)";

    private static readonly CaptureDevice[] FakeDevices =
    [
        new("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000001}", "{0.0.1.00000000}.{001.{00000000-0000-0000-0000-00000000000A}}", DemoDevice, 115, false),
        new("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000002}", "{0.0.1.00000000}.{001.{00000000-0000-0000-0000-00000000000B}}", "Microphone (Iriun Webcam)", -30, true),
        new("{0.0.1.00000000}.{00000000-0000-0000-0000-000000000003}", null, "Headset (AirPods Max)", -75, false),
    ];

    private static readonly (string Name, MicState State)[] MicStates =
    [
        ("listening", new(DemoDevice, true, MicProblem.None, null)),
        ("starting", new(DemoDevice, false, MicProblem.None, null)),
        ("paused", new(DemoDevice, false, MicProblem.PausedDisplayOff, null)),
        ("access-denied", new(DemoDevice, false, MicProblem.AccessDenied, null)),
        ("not-found", new(null, false, MicProblem.NotFound, null)),
        ("device-lost", new(DemoDevice, false, MicProblem.DeviceLost, null)),
        ("models-missing", new(DemoDevice, false, MicProblem.ModelsMissing, null)),
        ("error", new(DemoDevice, false, MicProblem.Error, "audio engine error 0x88890004")),
    ];

    public static int Run(string[] args)
    {
        var dir = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine(AppPaths.LocalDir, "dev-ui"));
        var mode = args.ElementAtOrDefault(1); // null = screenshots, "menu-test", or "helper" (started by menu-test)
        Directory.CreateDirectory(dir);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            if (mode == "helper")
            {
                RunHelper();
                return;
            }
            var report = new StringBuilder();
            var code = 0;
            try
            {
                await (mode == "menu-test" ? MenuTest(dir, report) : Screenshots(dir, report));
            }
            catch (Exception e)
            {
                report.AppendLine("FAILED: " + e);
                Log.Error("--dev-ui failed", e);
                code = 1;
            }
            File.WriteAllText(Path.Combine(dir, "dev-ui.txt"), report.ToString());
            app.Shutdown(code);
        };
        return app.Run();
    }

    private static async Task Screenshots(string dir, StringBuilder report)
    {
        var now = DateTimeOffset.UtcNow;
        var states = DemoDriver.States(now, TimeZoneInfo.Local);
        var anchor = WidgetAnchor();
        var foreground = UiNative.GetForegroundWindow();
        report.AppendLine($"emulated widget rect {anchor}; foreground at start 0x{foreground:X}");

        var popup = new DetailsPopup { RefreshStatusText = () => $"Next refresh possible at {DateTime.Now.AddSeconds(42):HH:mm:ss}" };
        async Task ShowPopup(string name)
        {
            popup.Toggle(anchor);
            await Task.Delay(900);
            report.AppendLine($"popup {name}: open {popup.IsOpen}, foreground is popup {UiNative.GetForegroundWindow() == popup.Handle}");
            Capture(popup.Handle, Path.Combine(dir, $"popup_{name}.png"), report, margin: 16);
            popup.Close();
            await Task.Delay(200);
        }
        for (var i = 0; i < states.Count; i++)
        {
            var (name, view) = states[i];
            popup.Update(view, MicStates[0].State, i % 2 == 0 ? now.AddMinutes(-7) : null);
            await ShowPopup(name);
        }
        foreach (var (name, mic) in MicStates)
        {
            popup.Update(states[0].View, mic, now.AddHours(-26));
            await ShowPopup("mic_" + name);
        }

        var tooltip = new WidgetTooltip();
        var before = UiNative.GetForegroundWindow();
        var hint = MicStatusText.TooltipHint(MicStates[3].State);
        foreach (var (name, text) in new[]
        {
            (states[0].Name, UsageFormatter.Tooltip(states[0].View)), (states[3].Name, UsageFormatter.Tooltip(states[3].View)),
            ("mic_hint", UsageFormatter.Tooltip(states[0].View) + "\n" + hint),
        })
        {
            tooltip.ShowAt(anchor, text);
            await Task.Delay(500);
            report.AppendLine($"tooltip {name}: ex-style 0x{UiNative.ExStyle(tooltip.Handle):X8}, foreground unchanged {UiNative.GetForegroundWindow() == before}");
            Capture(tooltip.Handle, Path.Combine(dir, $"tooltip_{name}.png"), report, margin: 12);
        }
        tooltip.Hide();

        var menu = new WidgetMenu();
        before = UiNative.GetForegroundWindow();
        var shot = CaptureMenuSoon(Path.Combine(dir, "menu.png"), report);
        menu.Show(new Point(anchor.Left + 60, anchor.Top + anchor.Height / 2));
        await shot;
        report.AppendLine($"menu closed; foreground back to 0x{before:X}: {UiNative.GetForegroundWindow() == before}");

        // The foreground went back to the previous app with the menu, so these windows cannot activate: topmost instead.
        var settings = new SettingsWindow(listDevices: () => FakeDevices) { Topmost = true };
        settings.Show();
        await Task.Delay(1500);
        var settingsHwnd = new WindowInteropHelper(settings).Handle;
        Capture(settingsHwnd, Path.Combine(dir, "settings.png"), report, margin: 0);
        settings.MicrophoneBox.IsDropDownOpen = true;
        await Task.Delay(700);
        var list = (settings.MicrophoneBox.Template.FindName("PART_Popup", settings.MicrophoneBox) as Popup)?.Child;
        var listHwnd = list is null ? 0 : (PresentationSource.FromVisual(list) as HwndSource)?.Handle ?? 0;
        report.AppendLine($"settings microphone list open {settings.MicrophoneBox.IsDropDownOpen}, popup window found {listHwnd != 0}");
        Capture(listHwnd == 0 ? UiNative.VisibleRect(settingsHwnd) : Rectangle.Union(UiNative.VisibleRect(settingsHwnd), UiNative.WindowRect(listHwnd)),
            Path.Combine(dir, "settings_microphones.png"), report);
        settings.Close();

        foreach (var (name, mic, wait) in new[] { ("mictest", MicStates[0].State, 5400), ("mictest_access_denied", MicStates[3].State, 1500) })
        {
            using var source = new DemoCalibrationSource(mic);
            var window = new MicTestWindow(source) { Topmost = true };
            window.Show();
            await Task.Delay(wait); // listening: the fake's second utterance, with speech, live text and a fresh event
            Capture(new WindowInteropHelper(window).Handle, Path.Combine(dir, $"{name}.png"), report, margin: 0);
            window.Close();
        }
    }

    // Runs inside the menu's modal loop (the dispatcher keeps pumping there), then closes the menu.
    private static async Task CaptureMenuSoon(string path, StringBuilder report)
    {
        await Task.Delay(800);
        var menu = FindWindowW("#32768", null);
        report.AppendLine($"menu window found {menu != 0}");
        if (menu != 0)
            Capture(menu, path, report, margin: 12);
        EndMenu();
    }

    /// <summary>Where the widget sits on this machine's taskbar (docs/recon/taskbar.md): the gap left of Start, about x 270..560.</summary>
    private static Rectangle WidgetAnchor()
    {
        var tray = UiNative.WindowRect(FindWindowW("Shell_TrayWnd", null));
        return tray.IsEmpty ? new Rectangle(270, 1026, 290, 48) : new Rectangle(tray.Left + 270, tray.Top + 6, 290, tray.Height - 12);
    }

    private static void Capture(nint hwnd, string path, StringBuilder report, int margin)
    {
        var r = UiNative.VisibleRect(hwnd);
        r.Inflate(margin, margin);
        report.Append($"  window {UiNative.VisibleRect(hwnd)}");
        Capture(r, path, report);
    }

    private static void Capture(Rectangle r, string path, StringBuilder report)
    {
        using var bmp = new System.Drawing.Bitmap(r.Width, r.Height);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        report.AppendLine($"  {Path.GetFileName(path)}: captured {r}");
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string? className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndMenu();
}
