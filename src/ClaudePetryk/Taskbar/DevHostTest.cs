using System.Drawing;
using System.Globalization;
using System.Windows.Threading;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Rendering;

namespace ClaudePetryk.Taskbar;

/// <summary>
/// Developer check of the taskbar host: <c>--dev-host-test [seconds] [--topmost]</c> shows a synthetic semi-transparent frame
/// through <see cref="TaskbarHost"/>, alternates a wide and a narrow frame every 4 s, logs every event (console and log
/// file) and exits after the given time (default 30 s).
/// </summary>
public static class DevHostTest
{
    public static bool TryParseArgs(string[] args, out int seconds, out bool topmost)
    {
        (seconds, topmost) = (30, false);
        if (args is not ["--dev-host-test", .. var rest] || rest.Length > 2)
            return false;
        var gotSeconds = false;
        foreach (var arg in rest)
        {
            if (arg == "--topmost" && !topmost)
                topmost = true;
            else if (!gotSeconds && int.TryParse(arg, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s is >= 1 and <= 86_400)
                (seconds, gotSeconds) = (s, true);
            else
                return false;
        }
        return true;
    }

    public static int Run(int seconds, bool topmost)
    {
        var ui = Dispatcher.CurrentDispatcher;
        var host = new TaskbarHost(ui, new TaskbarHostOptions(ForceTopLevel: topmost));
        var (wide, clicks) = (true, 0);

        void Show()
        {
            if (host.Layout is not { } l)
                return;
            var height = Math.Max(8, (int)Math.Round((l.BandBottom - l.BandTop) * 0.8));
            var (full, compact) = ((int)Math.Round(height * 5.4), (int)Math.Round(height * 2.5));
            var fit = Placement.Decide(l.GapRect.Width, full, compact);
            if (fit == PlacementFit.Hidden)
                Say($"gap of {l.GapRect.Width} px is too narrow even for {compact} px; presenting anyway, the host must hide it");
            host.Present(MakeTestFrame(fit == PlacementFit.Full && wide ? full : compact, height));
        }

        host.LayoutChanged += l =>
        {
            Say(l is null ? "LayoutChanged: none" : $"LayoutChanged: {Describe(l)}");
            Show();
        };
        host.ShownChanged += shown => Say($"ShownChanged: {shown}, widget {Format(host.WidgetScreenRect)}, mode {host.Mode}");
        host.Clicked += () => Say($"Clicked (#{++clicks})");
        host.RightClicked += () => Say("RightClicked");
        host.HoverChanged += on => Say($"HoverChanged: {on}");
        host.ThemeChanged += () => Say($"ThemeChanged: light taskbar = {ThemeReader.IsTaskbarLight()}");
        host.Resumed += () => Say("Resumed");
        host.TimeChanged += () => Say("TimeChanged");
        host.DisplayChanged += () => Say("DisplayChanged");
        host.DisplayStateChanged += on => Say($"DisplayStateChanged: {(on ? "on" : "off")}");
        host.SurfaceHung += () => Say("SurfaceHung: the app would restart with the top-level window");

        Say($"dev host test for {seconds} s, mode {(topmost ? "topmost (forced)" : "child")}, light taskbar = {ThemeReader.IsTaskbarLight()}");
        host.Start();
        var cycle = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Normal, (_, _) =>
        {
            wide = !wide;
            Show();
        }, ui);
        var status = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Normal,
            (_, _) => Say($"status: shown {host.IsShown}, widget {Format(host.WidgetScreenRect)}, mode {host.Mode}; {host.Stats}"), ui);
        _ = new DispatcherTimer(TimeSpan.FromSeconds(seconds), DispatcherPriority.Normal, (sender, _) =>
        {
            ((DispatcherTimer)sender!).Stop();
            cycle.Stop();
            status.Stop();
            host.Dispose();
            Say("done");
            ui.InvokeShutdown();
        }, ui);
        Dispatcher.Run();
        return 0;
    }

    /// <summary>
    /// A rounded panel: blue gradient at 80 % opacity, 1 px light border, a 1 px checkerboard and 1 px lines to judge
    /// crispness, two bars. Premultiplied BGRA; alpha is at least 1 everywhere, so the whole rectangle is clickable.
    /// </summary>
    public static WidgetFrame MakeTestFrame(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        const double radius = 9;
        var bars = new[] { (Top: height * 3 / 10, Fill: 0.62), (Top: height * 6 / 10, Fill: 0.3) };
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                var outer = Coverage(x, y, 0, width, height, radius);
                var inner = Coverage(x, y, 1, width, height, radius - 1);
                var t = (double)y / Math.Max(1, height - 1);
                Over(ref b, ref g, ref r, ref a, Mix(0x265587, 0x4C79A8, t), 0.8 * inner);
                var checker = x >= 10 && x < 26 && Math.Abs(y - height / 2) < 8;
                if (checker)
                    Over(ref b, ref g, ref r, ref a, ((x + y) & 1) == 0 ? 0xC2F9FFu : 0x0E172Au, inner);
                if (x is 32 or 34 or 36 && y > 4 && y < height - 5)
                    Over(ref b, ref g, ref r, ref a, 0xC2F9FF, inner);
                foreach (var (top, fill) in bars)
                {
                    if (y >= top && y < top + Math.Max(2, height / 8) && x >= 44 && x < width - 12)
                        Over(ref b, ref g, ref r, ref a, x < 44 + (width - 56) * fill ? 0x72C0E3u : 0x1B3A5Cu, inner);
                }
                Over(ref b, ref g, ref r, ref a, 0x8FE0FC, outer - inner);
                var i = (y * width + x) * 4;
                var alpha = (byte)Math.Round(a * 255);
                (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = alpha == 0
                    ? ((byte)0, (byte)0, (byte)0, (byte)1)
                    : ((byte)Math.Round(b * 255), (byte)Math.Round(g * 255), (byte)Math.Round(r * 255), alpha);
            }
        }
        return new WidgetFrame(width, height, pixels);
    }

    // Area of pixel (x, y) inside a rounded rectangle inset by `inset`, with a 1 px anti-aliased edge.
    private static double Coverage(int x, int y, int inset, int width, int height, double radius)
    {
        double px = x + 0.5, py = y + 0.5;
        double cx = Math.Clamp(px, inset + radius, width - inset - radius), cy = Math.Clamp(py, inset + radius, height - inset - radius);
        var distance = Math.Sqrt((px - cx) * (px - cx) + (py - cy) * (py - cy));
        return Math.Clamp(radius + 0.5 - distance, 0, 1);
    }

    private static uint Mix(uint from, uint to, double t)
    {
        uint Channel(int shift) => (uint)Math.Round(((from >> shift) & 255) * (1 - t) + ((to >> shift) & 255) * t) << shift;
        return Channel(16) | Channel(8) | Channel(0);
    }

    // Premultiplied "over": a straight RGB colour with coverage `alpha` onto the accumulated pixel.
    private static void Over(ref double b, ref double g, ref double r, ref double a, uint rgb, double alpha)
    {
        if (alpha <= 0)
            return;
        r = ((rgb >> 16) & 255) / 255.0 * alpha + r * (1 - alpha);
        g = ((rgb >> 8) & 255) / 255.0 * alpha + g * (1 - alpha);
        b = (rgb & 255) / 255.0 * alpha + b * (1 - alpha);
        a = alpha + a * (1 - alpha);
    }

    private static string Describe(TaskbarLayout l) =>
        $"gap {TaskbarGeometry.Format(l.GapRect)}, taskbar {TaskbarGeometry.Format(l.TrayRect)} (hwnd 0x{l.TrayHwnd:X}), DPI {l.Dpi}, "
        + $"band {l.BandTop}..{l.BandBottom}, widgets button {(l.WidgetsButtonFound ? "found" : "none")}, source {l.Source}";

    private static string Format(Rectangle? r) => r is { } v ? TaskbarGeometry.Format(v) : "none";

    private static void Say(string message)
    {
        Console.Out.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {message}");
        Console.Out.Flush();
        Log.Info($"dev-host-test: {message}");
    }
}
