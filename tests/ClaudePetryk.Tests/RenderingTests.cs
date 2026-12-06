using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using ClaudePetryk.Rendering;
using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

internal static class RenderTestUtil
{
    public static readonly SpriteAtlas Atlas = SpriteAtlas.LoadEmbedded();
    public static readonly DateTimeOffset Now = T("2026-12-07T13:00:00Z");

    /// <summary>WPF text needs an STA thread; xUnit runs tests on MTA pool threads.</summary>
    public static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            ExceptionDispatchInfo.Capture(error).Throw();
    }

    public static UsageView View(int? five, int? seven, bool stale = false, bool assumed = false) => new(
        five is { } f ? new WindowView("five_hour", "5h", f, assumed ? null : Now.AddHours(4.5), assumed, Now) : null,
        seven is { } s ? new WindowView("seven_day", "7d", s, Now.AddDays(3), assumed, Now) : null,
        [], Now, UsageSource.Demo, stale, stale ? SourceStatus.NoNetwork : SourceStatus.Ok, stale ? "No network." : null, Now, Warsaw);

    public static readonly UsageView[] States =
        [View(42, 69), View(18, 52), View(4, 15), View(42, 69, stale: true), View(100, 100, assumed: true), View(null, 69), View(100, 100), View(null, null)];

    public static uint[] Pixels(WidgetFrame f) => MemoryMarshal.Cast<byte, uint>(f.Pixels).ToArray();
}

public class SpriteAtlasTests
{
    private static readonly SpriteAtlas Atlas = RenderTestUtil.Atlas;

    [Fact]
    public void Embedded_atlas_has_the_animations_the_app_plays()
    {
        Assert.Equal((32, 24), (Atlas.FrameWidth, Atlas.FrameHeight));
        foreach (var (name, loop) in new[] { ("head_idle", true), ("head_blink", false), ("head_ear", false), ("head_nose", false),
                     ("to_finger", false), ("finger_idle", true), ("to_head", false) })
            Assert.Equal(loop, Atlas.Animations[name].Loop);
        Assert.All(Atlas.Animations.Values.SelectMany(a => a.Frames), f =>
        {
            Assert.InRange(f.Ms, 84, 10_000);
            Assert.Equal(32 * 24, Atlas.Pixels(f.Frame).Length);
        });
    }

    [Fact]
    public void Frames_are_opaque_palette_pixels_or_fully_transparent()
    {
        uint[] palette = [0x0e172a, 0x265587, 0x4c79a8, 0x63a6c8, 0x72c0e3, 0x81d1f3, 0x8fe0fc, 0xc2f9ff];
        foreach (var name in Atlas.FrameNames)
        {
            var px = Atlas.Pixels(name).ToArray();
            Assert.Contains(px, p => p >> 24 == 255);
            Assert.All(px, p => Assert.True(p == 0 || (p >> 24 == 255 && palette.Contains(p & 0xFFFFFF)), $"{name}: {p:X8}"));
        }
    }

    [Fact]
    public void Bad_metadata_is_rejected()
    {
        var json = JsonNode.Parse(Resource("atlas.json"))!;
        json["animations"]!["head_blink"]!["frames"]![0]!["frame"] = "no_such_frame";
        Assert.Throws<InvalidDataException>(() => Load(json));

        json = JsonNode.Parse(Resource("atlas.json"))!;
        json["animations"]!.AsObject().Remove("head_nose");
        var atlas = Load(json);
        Assert.Throws<ArgumentException>(() => new HareAnimator(atlas, TimeProvider.System, new Random(1)));
    }

    private static SpriteAtlas Load(JsonNode json) =>
        SpriteAtlas.Load(new MemoryStream(Resource("atlas.png")), new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString())));

    private static byte[] Resource(string name)
    {
        using var s = typeof(SpriteAtlas).Assembly.GetManifestResourceStream("ClaudePetryk.Sprites." + name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}

public class WidgetRendererTests
{
    private static readonly SpriteAtlas Atlas = RenderTestUtil.Atlas;
    private static readonly WidgetMode[] Modes = [WidgetMode.Full, WidgetMode.Compact];

    [Theory]
    [InlineData(48, 96, 1)]
    [InlineData(60, 120, 2)]
    [InlineData(72, 144, 2)]
    [InlineData(100, 192, 4)]
    public void Every_sprite_pixel_becomes_an_exact_scale_block(int height, int dpi, int scale) => RenderTestUtil.OnSta(() =>
    {
        Assert.Equal(scale, WidgetRenderer.SpriteScale(height));
        var r = new WidgetRenderer(Atlas);
        r.SetContent(RenderTestUtil.View(42, 69), WidgetTheme.Dark, height, dpi, WidgetMode.Full);
        var sprite = r.SpriteRect!.Value;
        Assert.Equal((32 * scale, 24 * scale), (sprite.Width, sprite.Height));
        Assert.Equal(height - sprite.Bottom, sprite.Top, tolerance: 1); // vertically centred
        foreach (var name in Atlas.FrameNames)
        {
            var frame = r.ComposeFrame(name);
            var px = RenderTestUtil.Pixels(frame);
            var src = Atlas.Pixels(name);
            var wrong = 0;
            for (var y = 0; y < sprite.Height; y++)
            {
                for (var x = 0; x < sprite.Width; x++)
                {
                    var expected = src[y / scale * 32 + x / scale];
                    if (px[(sprite.Y + y) * frame.Width + sprite.X + x] != (expected == 0 ? 0x01000000u : expected))
                        wrong++;
                }
            }
            Assert.True(wrong == 0, $"{name}: {wrong} pixels differ");
        }
    });

    [Fact]
    public void Premultiplied_math()
    {
        Assert.Equal(0x80804000u, WidgetRenderer.Premultiply(0x80FF8000));
        Assert.Equal(0xFF80407Fu, WidgetRenderer.Over(0x80804000, 0xFF0000FF));
        Assert.Equal(0xFF123456u, WidgetRenderer.Over(0xFF123456, 0xFFFFFFFF)); // opaque source wins
        Assert.Equal(0x80402010u, WidgetRenderer.Over(0, 0x80402010));          // transparent source keeps the destination
    }

    [Theory]
    [InlineData(WidgetTheme.Dark)]
    [InlineData(WidgetTheme.Light)]
    public void Every_pixel_is_valid_premultiplied_and_clickable(WidgetTheme theme) => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        foreach (var view in RenderTestUtil.States)
        {
            foreach (var mode in Modes)
            {
                r.SetContent(view, theme, 60, 120, mode);
                var f = r.ComposeFrame("finger_0");
                Assert.Equal(f.Width * f.Height * 4, f.Pixels.Length);
                var bad = 0;
                for (var i = 0; i < f.Pixels.Length; i += 4)
                {
                    var a = f.Pixels[i + 3];
                    if (a == 0 || f.Pixels[i] > a || f.Pixels[i + 1] > a || f.Pixels[i + 2] > a)
                        bad++;
                }
                Assert.True(bad == 0, $"{mode}, {view.FiveHour?.LeftPct}/{view.SevenDay?.LeftPct}: {bad} bad pixels");
            }
        }
    });

    [Fact]
    public void Text_is_grayscale_antialiased_without_colour_fringes() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        r.SetContent(RenderTestUtil.View(42, 69), WidgetTheme.Dark, 60, 120, WidgetMode.Full);
        var f = r.ComposeFrame("head_0");
        var px = RenderTestUtil.Pixels(f);
        var exclude = r.BarBoxes.Append(r.SpriteRect!.Value).ToList();
        var inked = 0;
        for (var y = 0; y < f.Height; y++)
        {
            for (var x = 0; x < f.Width; x++)
            {
                var p = px[y * f.Width + x];
                if (p >> 24 <= 1 || exclude.Any(b => b.Contains(x, y)))
                    continue;
                inked++;
                Assert.True((p & 0xFF) == ((p >> 8) & 0xFF) && (p & 0xFF) == ((p >> 16) & 0xFF), $"colour fringe at {x},{y}: {p:X8}");
            }
        }
        Assert.True(inked > 500, $"only {inked} text pixels");
    });

    [Fact]
    public void Stale_dims_the_data_but_not_the_hare() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        r.SetContent(RenderTestUtil.View(42, 69), WidgetTheme.Dark, 60, 120, WidgetMode.Full);
        var fresh = RenderTestUtil.Pixels(r.ComposeFrame("head_0"));
        r.SetContent(RenderTestUtil.View(42, 69, stale: true), WidgetTheme.Dark, 60, 120, WidgetMode.Full);
        var f = r.ComposeFrame("head_0");
        var stale = RenderTestUtil.Pixels(f);
        var sprite = r.SpriteRect!.Value;
        long freshAlpha = 0, staleAlpha = 0;
        for (var i = 0; i < fresh.Length; i++)
        {
            if (sprite.Contains(i % f.Width, i / f.Width))
                Assert.Equal(fresh[i], stale[i]);
            else
                (freshAlpha, staleAlpha) = (freshAlpha + (fresh[i] >> 24), staleAlpha + (stale[i] >> 24));
        }
        Assert.InRange(staleAlpha, freshAlpha * 0.3, freshAlpha * 0.6);
    });

    [Fact]
    public void Widths_grow_with_the_taskbar_and_compact_is_narrower() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        foreach (var view in RenderTestUtil.States)
        {
            var previous = (Full: 0, Compact: 0);
            foreach (var (height, dpi) in new[] { (32, 96), (40, 96), (48, 96), (60, 120), (72, 144), (84, 168), (96, 192) })
            {
                var w = r.MeasureWidths(view, height, dpi);
                Assert.True(w.Compact < w.Full, $"{height}/{dpi}: {w}");
                Assert.True(w.Full >= previous.Full && w.Compact >= previous.Compact, $"{height}/{dpi}: {w} after {previous}");
                previous = w;
            }
        }
    });

    [Fact]
    public void Widths_do_not_change_when_only_the_numbers_change() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        var expected = r.MeasureWidths(RenderTestUtil.View(42, 69), 60, 120);
        foreach (var view in new[] { RenderTestUtil.View(9, 100), RenderTestUtil.View(100, 1), RenderTestUtil.View(0, 0), RenderTestUtil.View(null, 69),
                     RenderTestUtil.View(100, 100, assumed: true) }) // "≈" is reserved too
            Assert.Equal(expected, r.MeasureWidths(view, 60, 120));
        Assert.InRange(expected.Full, 250, 400);    // about 340 px at 125 %: fits the 684 px gap with room to spare
        Assert.InRange(expected.Compact, 120, 200);
    });

    [Fact]
    public void A_missing_window_gets_no_bar_unlike_zero_left() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        int InkInFirstBar(UsageView view)
        {
            r.SetContent(view, WidgetTheme.Dark, 60, 120, WidgetMode.Full);
            var f = r.ComposeFrame("head_0");
            var px = RenderTestUtil.Pixels(f);
            var box = r.BarBoxes[0];
            var ink = 0;
            for (var y = box.Top; y < box.Bottom; y++)
                for (var x = box.Left; x < box.Right; x++)
                    ink += px[y * f.Width + x] >> 24 > 1 ? 1 : 0;
            return ink;
        }
        Assert.Equal(0, InkInFirstBar(RenderTestUtil.View(null, 69)));
        Assert.True(InkInFirstBar(RenderTestUtil.View(0, 69)) > 0); // 0 % left still shows its empty track
    });

    [Fact]
    public void A_band_lower_than_the_bar_renders_without_bars() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        r.SetContent(RenderTestUtil.View(42, 69), WidgetTheme.Dark, 6, 120, WidgetMode.Full); // used to throw
        Assert.Empty(r.BarBoxes);
        Assert.Equal(6, r.ComposeFrame("head_0").Height);
    });

    [Fact]
    public void Layout_stays_inside_the_height_for_any_taskbar() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        foreach (var dpi in new[] { 96, 120, 144, 168, 192 })
        {
            foreach (var height in new[] { 28, 32, 40, 48, 56, 60, 64, 72, 80, 96, 120 })
            {
                foreach (var mode in Modes)
                {
                    var view = RenderTestUtil.View(100, 69);
                    r.SetContent(view, WidgetTheme.Dark, height, dpi, mode);
                    var f = r.ComposeFrame("finger_0");
                    var at = $"{height} px, {dpi} dpi, {mode}";
                    Assert.Equal(height, f.Height);
                    Assert.Equal(mode == WidgetMode.Full ? r.MeasureWidths(view, height, dpi).Full : r.MeasureWidths(view, height, dpi).Compact, f.Width);
                    var frame = new System.Drawing.Rectangle(0, 0, f.Width, f.Height);
                    Assert.All(r.TextBoxes.Concat(r.BarBoxes).Append(r.SpriteRect!.Value), b => Assert.True(frame.Contains(b), $"{at}: {b}"));
                    Assert.True(r.TextBoxes[0].Bottom <= r.TextBoxes[1].Top, $"{at}: rows overlap"); // the two labels
                    // Nothing is clipped: the first and last pixel rows carry no ink.
                    var px = RenderTestUtil.Pixels(f);
                    for (var x = 0; x < f.Width; x++)
                        Assert.True(px[x] >> 24 <= 1 && px[(f.Height - 1) * f.Width + x] >> 24 <= 1, $"{at}: ink on an edge row at x={x}");
                }
            }
        }
    });

    [Fact]
    public void Dev_render_writes_every_sheet() => RenderTestUtil.OnSta(() =>
    {
        using var dir = new TempDir();
        Assert.Equal(0, DevRender.Run(dir.Path, TextWriter.Null));
        var files = Directory.GetFiles(dir.Path, "*.png").Select(Path.GetFileName).ToList();
        Assert.Equal(6, files.Count(n => n!.StartsWith("sheet_")));  // 2 themes x 3 heights
        Assert.Equal(12, files.Count(n => n!.StartsWith("zoom4_"))); // ... x 2 modes
    });

    [Fact]
    public void ComposeFrame_reuses_three_buffers_and_does_not_allocate() => RenderTestUtil.OnSta(() =>
    {
        var r = new WidgetRenderer(Atlas);
        Assert.Throws<InvalidOperationException>(() => r.ComposeFrame("head_0"));
        r.SetContent(RenderTestUtil.View(42, 69), WidgetTheme.Dark, 60, 120, WidgetMode.Full);
        var names = Atlas.FrameNames.ToArray();
        var first = new[] { r.ComposeFrame(names[0]), r.ComposeFrame(names[1]), r.ComposeFrame(names[2]) };
        Assert.Equal(3, first.Distinct().Count());
        Assert.Same(first[0], r.ComposeFrame(names[3]));
        foreach (var name in names)
            r.ComposeFrame(name);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
            r.ComposeFrame(names[i % names.Length]);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    });
}
