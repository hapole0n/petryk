using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClaudePetryk.Usage;
using PxRect = System.Drawing.Rectangle;

namespace ClaudePetryk.Rendering;

/// <summary>
/// Developer tool behind --dev-render &lt;outDir&gt;: every widget state x theme (dark, light) x height (48, 60, 72 px = 100, 125,
/// 150 %) x mode as PNG, composited onto a crop of docs/recon/taskbar_now.png (dark, physical px) or a light #eef0f4 strip,
/// at 1:1 (sheet_*.png) and zoomed 4x (zoom4_*.png), plus the whole dark taskbar with the widget (taskbar_dark_60*.png).
/// </summary>
internal static class DevRender
{
    private const int StripW = 820, GapRight = 684, LabelW = 190, Gap = 8, ZoomPad = 8, Zoom = 4;
    private const uint SheetBg = 0xFF0B0D12, LightBg = 0xFFEEF0F4, FallbackDarkBg = 0xFF1E2229;

    public static int Run(string outDir, TextWriter output)
    {
        Directory.CreateDirectory(outDir);
        var renderer = new WidgetRenderer(SpriteAtlas.LoadEmbedded());
        var taskbar = LoadTaskbar();
        output.WriteLine(taskbar is null ? "docs/recon/taskbar_now.png not found: plain dark background" : "background: docs/recon/taskbar_now.png");
        var states = States();

        foreach (var theme in new[] { WidgetTheme.Dark, WidgetTheme.Light })
        {
            foreach (var height in new[] { 48, 60, 72 })
            {
                var dpi = height * 2; // the taskbar is 48 DIP: 48 px at 96 DPI, 60 at 120, 72 at 144
                var bg = Background(theme, height, taskbar);
                var strips = new List<(string Label, uint[] Px, PxRect Widget, WidgetMode Mode)>();
                foreach (var mode in new[] { WidgetMode.Full, WidgetMode.Compact })
                {
                    foreach (var (name, view, sprite) in states)
                    {
                        renderer.SetContent(view, theme, height, dpi, mode);
                        var frame = renderer.ComposeFrame(sprite);
                        var x = (GapRight - frame.Width) / 2; // centred in the gap left of Start, as the host does
                        var strip = (uint[])bg.Clone();
                        Composite(strip, StripW, height, frame, x, 0);
                        strips.Add(($"{name}, {mode}", strip, new PxRect(x, 0, frame.Width, height), mode));
                    }
                }
                var tag = $"{theme.ToString().ToLowerInvariant()}_{height}";
                SaveSheet(Path.Combine(outDir, $"sheet_{tag}.png"), strips.Select(s => (s.Label, s.Px)).ToList(), height);
                foreach (var mode in new[] { WidgetMode.Full, WidgetMode.Compact })
                    SaveZoom(Path.Combine(outDir, $"zoom4_{tag}_{mode.ToString().ToLowerInvariant()}.png"),
                        strips.Where(s => s.Mode == mode).Select(s => (s.Label, s.Px, s.Widget)).ToList(), height);
            }
        }

        if (taskbar is { } tb)
        {
            renderer.SetContent(states[0].View, WidgetTheme.Dark, tb.H, 120, WidgetMode.Full);
            var frame = renderer.ComposeFrame("head_0");
            var whole = (uint[])tb.Px.Clone();
            Composite(whole, tb.W, tb.H, frame, (GapRight - frame.Width) / 2, 0);
            Save(Path.Combine(outDir, "taskbar_dark_60.png"), whole, tb.W, tb.H);
            // Same framing as reference/taskbar_target_area_zoom_left.png: x 0..760, zoomed 2x.
            var left = Crop(whole, tb.W, new PxRect(0, 0, 760, tb.H));
            Save(Path.Combine(outDir, "taskbar_dark_60_left_x2.png"), Scale(left, 760, tb.H, 2), 760 * 2, tb.H * 2);
        }
        // Cost at 60 px / 125 %: SetContent runs when the data changes, ComposeFrame once per animation frame.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 40; i++)
            renderer.SetContent(states[i % 3].View, WidgetTheme.Dark, 60, 120, WidgetMode.Full);
        var setContentMs = watch.Elapsed.TotalMilliseconds / 40;
        watch.Restart();
        for (var i = 0; i < 2000; i++)
            renderer.ComposeFrame(i % 2 == 0 ? "head_0" : "finger_0");
        output.WriteLine($"SetContent {setContentMs:F2} ms, ComposeFrame {watch.Elapsed.TotalMilliseconds * 1000 / 2000:F0} us");
        output.WriteLine($"written to {Path.GetFullPath(outDir)}");
        return 0;
    }

    private static List<(string Name, UsageView View, string Sprite)> States()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw");
        var now = new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero);   // Mon 14:00 in Warsaw
        var reset5 = new DateTimeOffset(2026, 12, 7, 17, 40, 0, TimeSpan.Zero); // 18:40
        var reset7 = new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);  // Thu 09:00
        WindowView Five(int left) => new("five_hour", "5h", left, reset5, false, now);
        WindowView Seven(int left) => new("seven_day", "7d", left, reset7, false, now);
        UsageView View(WindowView? five, WindowView? seven, bool stale = false) => new(five, seven, [], now, UsageSource.Demo, stale,
            stale ? SourceStatus.NoNetwork : SourceStatus.Ok, stale ? "No network connection to api.anthropic.com." : null, now, tz);
        return
        [
            ("normal 42/69", View(Five(42), Seven(69)), "head_0"),
            ("amber 18", View(Five(18), Seven(52)), "head_0"),
            ("red 4", View(Five(4), Seven(15)), "head_0"),
            ("stale", View(Five(42), Seven(69), stale: true), "head_0"),
            ("assumed reset", View(new("five_hour", "5h", 100, null, true, now), new("seven_day", "7d", 100, reset7.AddDays(7), true, now)), "head_0"),
            ("missing 5h", View(null, Seven(69)), "head_0"),
            ("long 100%", View(Five(100), Seven(100)), "head_0"),
            ("normal, finger", View(Five(42), Seven(69)), "finger_0"),
        ];
    }

    private static uint[] Background(WidgetTheme theme, int height, (uint[] Px, int W, int H)? taskbar)
    {
        var bg = new uint[StripW * height];
        if (theme == WidgetTheme.Light || taskbar is null)
        {
            Array.Fill(bg, theme == WidgetTheme.Light ? LightBg : FallbackDarkBg);
            return bg;
        }
        var (px, w, h) = taskbar.Value;
        for (var y = 0; y < height; y++) // rows resampled to the strip height
            Array.Copy(px, y * h / height * w, bg, y * StripW, Math.Min(w, StripW));
        return bg;
    }

    // Premultiplied frame over an opaque background.
    private static void Composite(uint[] dst, int dstW, int dstH, WidgetFrame frame, int x0, int y0)
    {
        var src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
        for (var y = 0; y < frame.Height; y++)
        {
            for (var x = 0; x < frame.Width; x++)
            {
                int dx = x0 + x, dy = y0 + y;
                if ((uint)dx < (uint)dstW && (uint)dy < (uint)dstH)
                    dst[dy * dstW + dx] = WidgetRenderer.Over(src[y * frame.Width + x], dst[dy * dstW + dx]);
            }
        }
    }

    private static void SaveSheet(string path, List<(string Label, uint[] Px)> strips, int height)
    {
        int w = LabelW + StripW, h = Gap + strips.Count * (height + Gap);
        var sheet = new uint[w * h];
        Array.Fill(sheet, SheetBg);
        for (var i = 0; i < strips.Count; i++)
        {
            var y = Gap + i * (height + Gap);
            Paste(sheet, w, strips[i].Px, StripW, height, LabelW, y);
            DrawLabel(sheet, w, h, 6, y + height / 2 - 8, strips[i].Label);
        }
        Save(path, sheet, w, h);
    }

    private static void SaveZoom(string path, List<(string Label, uint[] Px, PxRect Widget)> strips, int height)
    {
        const int labelH = 20;
        var crops = strips.Select(s =>
        {
            var r = PxRect.Intersect(new PxRect(s.Widget.X - ZoomPad, 0, s.Widget.Width + 2 * ZoomPad, height), new PxRect(0, 0, StripW, height));
            return (s.Label, Px: Scale(Crop(s.Px, StripW, r), r.Width, height, Zoom), W: r.Width * Zoom);
        }).ToList();
        int w = crops.Max(c => c.W) + 2 * Gap, rowH = labelH + height * Zoom + Gap, h = Gap + crops.Count * rowH;
        var sheet = new uint[w * h];
        Array.Fill(sheet, SheetBg);
        for (var i = 0; i < crops.Count; i++)
        {
            var y = Gap + i * rowH;
            DrawLabel(sheet, w, h, Gap, y, crops[i].Label);
            Paste(sheet, w, crops[i].Px, crops[i].W, height * Zoom, Gap, y + labelH);
        }
        Save(path, sheet, w, h);
    }

    private static uint[] Crop(uint[] src, int srcW, PxRect r)
    {
        var dst = new uint[r.Width * r.Height];
        for (var y = 0; y < r.Height; y++)
            Array.Copy(src, (r.Y + y) * srcW + r.X, dst, y * r.Width, r.Width);
        return dst;
    }

    private static uint[] Scale(uint[] src, int w, int h, int k)
    {
        var dst = new uint[w * k * h * k];
        for (var y = 0; y < h * k; y++)
            for (var x = 0; x < w * k; x++)
                dst[y * w * k + x] = src[y / k * w + x / k];
        return dst;
    }

    private static void Paste(uint[] dst, int dstW, uint[] src, int srcW, int srcH, int x0, int y0)
    {
        for (var y = 0; y < srcH; y++)
            Array.Copy(src, y * srcW, dst, (y0 + y) * dstW + x0, srcW);
    }

    private static void DrawLabel(uint[] dst, int dstW, int dstH, int x0, int y0, string text)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 12,
            Brushes.Gainsboro, 1.0);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawText(ft, new Point(0, 0));
        int w = (int)Math.Ceiling(ft.WidthIncludingTrailingWhitespace) + 2, h = (int)Math.Ceiling(ft.Height) + 1;
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var px = new uint[w * h];
        rtb.CopyPixels(px, w * 4, 0);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                int dx = x0 + x, dy = y0 + y;
                if ((uint)dx < (uint)dstW && (uint)dy < (uint)dstH)
                    dst[dy * dstW + dx] = WidgetRenderer.Over(px[y * w + x], dst[dy * dstW + dx]);
            }
        }
    }

    private static (uint[] Px, int W, int H)? LoadTaskbar()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, "docs", "recon", "taskbar_now.png");
                if (!File.Exists(path))
                    continue;
                using var file = File.OpenRead(path);
                var image = new FormatConvertedBitmap(
                    BitmapDecoder.Create(file, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0], PixelFormats.Bgra32, null, 0);
                var px = new uint[image.PixelWidth * image.PixelHeight];
                image.CopyPixels(px, image.PixelWidth * 4, 0);
                return (px, image.PixelWidth, image.PixelHeight);
            }
        }
        return null;
    }

    private static void Save(string path, uint[] px, int w, int h)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4)));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
