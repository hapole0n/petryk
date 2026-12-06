using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Usage;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace ClaudePetryk.UI;

/// <summary>
/// Developer flag <c>--dev-ui [folder]</c>: shows the details popup (every demo state), the tooltip, the menu, the settings
/// and the microphone test windows one after another on the real desktop, saves a PNG of each (physical pixels, from the
/// screen) and a report dev-ui.txt into the folder (default %LOCALAPPDATA%\ClaudePetryk\dev-ui), then exits.
/// It reads settings.json but never saves it.
/// </summary>
internal static partial class DevUi
{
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

        MicStatus[] mics =
        [
            new("Microphone Array (Realtek(R) Audio)", true, null, now.AddMinutes(-7)),
            new("Microphone Array (Realtek(R) Audio)", false, "access is blocked in Windows privacy settings", null),
            new(null, false, null, null),
        ];
        var popup = new DetailsPopup { RefreshStatusText = () => $"Next refresh possible at {DateTime.Now.AddSeconds(42):HH:mm:ss}" };
        for (var i = 0; i < states.Count; i++)
        {
            var (name, view) = states[i];
            popup.Update(view, mics[i % mics.Length]);
            popup.Toggle(anchor);
            await Task.Delay(900);
            report.AppendLine($"popup {name}: open {popup.IsOpen}, foreground is popup {UiNative.GetForegroundWindow() == popup.Handle}");
            Capture(popup.Handle, Path.Combine(dir, $"popup_{name}.png"), report, margin: 16);
            popup.Close();
            await Task.Delay(200);
        }

        var tooltip = new WidgetTooltip();
        var before = UiNative.GetForegroundWindow();
        foreach (var (name, view) in new[] { states[0], states[3] })
        {
            tooltip.ShowAt(anchor, UsageFormatter.Tooltip(view));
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

        foreach (var (name, window) in new (string, Window)[] { ("settings", new SettingsWindow()), ("mictest", new MicTestWindow()) })
        {
            window.Topmost = true; // the foreground went back to the previous app with the menu, so this cannot activate
            window.Show();
            await Task.Delay(1500);
            Capture(new System.Windows.Interop.WindowInteropHelper(window).Handle, Path.Combine(dir, $"{name}.png"), report, margin: 0);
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
        using var bmp = new System.Drawing.Bitmap(r.Width, r.Height);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
            g.CopyFromScreen(r.Location, Point.Empty, r.Size);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        report.AppendLine($"  {Path.GetFileName(path)}: window {UiNative.VisibleRect(hwnd)}, captured {r}");
    }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string? className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EndMenu();
}
