using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClaudePetryk.Usage;
using PxRect = System.Drawing.Rectangle;

namespace ClaudePetryk.Rendering;

/// <summary>
/// Draws the taskbar widget in physical pixels: the hare on the left at an integer scale with nearest-neighbour
/// sampling, then two rows "5h" and "7d": label, bar, percent left and reset time (Full) or label and percent left (Compact).
/// SetContent renders text and bars once into a cached layer (UI thread: it uses WPF text); ComposeFrame copies that layer and
/// draws one sprite frame on it (any thread, no allocations).
/// </summary>
public sealed class WidgetRenderer
{
    // Sizes in DIP (x dpi/96 for physical px). 12 DIP is the size of the Windows 11 taskbar clock.
    private const double FontDip = 12, MinFontPx = 7, PadLeftDip = 3, PadRightDip = 6, GapSpriteDip = 6, GapLabelDip = 6,
        GapBarDip = 4, GapPctDip = 10, GapIconDip = 3, BarWidthDip = 56, BarHeightDip = 6, IconScale = 1.15;
    private const double StaleDim = 0.45;
    private const uint MinAlpha = 0x01000000; // alpha 1: invisible, but the pixel still takes mouse input
    private const string LeftWord = " left", Dash = "—", ResetIcon = "↻";
    private static readonly string[] TimeRefs = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];
    private static readonly FontFamily TextFont = new("Segoe UI Variable Small, Segoe UI");
    private static readonly FontFamily IconFont = new("Segoe UI Symbol");
    private static readonly double CapHeight =
        new Typeface(TextFont, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var g) ? g.CapsHeight : 0.7;

    private readonly SpriteAtlas _atlas;
    private Layer? _layer;     // written by SetContent, read by ComposeFrame on any thread
    private string? _layerKey; // UI thread only

    public WidgetRenderer(SpriteAtlas atlas) => _atlas = atlas;

    /// <summary>Integer sprite scale for a widget height: x1 at 48 px (100 %), x2 at 60 px (125 %) and 72 px (150 %).</summary>
    public static int SpriteScale(int heightPx) => Math.Max(1, (heightPx - 4) / 24);

    /// <summary>Widget widths in physical px for both modes. Stable while only the numbers change. UI thread only.</summary>
    public (int Full, int Compact) MeasureWidths(UsageView view, int heightPx, int dpi)
    {
        var rows = Rows(view);
        return (Build(rows, heightPx, dpi, WidgetMode.Full, Palette.Dark).Width, Build(rows, heightPx, dpi, WidgetMode.Compact, Palette.Dark).Width);
    }

    /// <summary>Renders the text and bar layer for later frames; does nothing when the visible content is unchanged. UI thread only.</summary>
    public void SetContent(UsageView view, WidgetTheme theme, int heightPx, int dpi, WidgetMode mode)
    {
        var rows = Rows(view);
        var key = $"{string.Join("|", rows)}|{view.IsStale}|{theme}|{heightPx}|{dpi}|{mode}";
        if (key == _layerKey)
            return;
        var plan = Build(rows, heightPx, dpi, mode, Palette.For(theme));
        var pixels = Render(plan, Palette.For(theme), view.IsStale);
        Volatile.Write(ref _layer, new Layer(plan, pixels));
        _layerKey = key;
    }

    /// <summary>The cached layer with one sprite frame drawn on it. Cheap, allocation-free, any thread; call SetContent first.</summary>
    public WidgetFrame ComposeFrame(string spriteFrame)
    {
        var layer = Volatile.Read(ref _layer) ?? throw new InvalidOperationException("Call SetContent before ComposeFrame.");
        var sprite = _atlas.Pixels(spriteFrame);
        var frame = layer.Ring[(uint)Interlocked.Increment(ref layer.Next) % (uint)layer.Ring.Length];
        var dst = MemoryMarshal.Cast<byte, uint>(frame.Pixels.AsSpan());
        layer.Pixels.CopyTo(dst);
        BlitScaled(sprite, _atlas.FrameWidth, _atlas.FrameHeight, layer.Scale, dst, frame.Width, frame.Height, layer.Sprite.X, layer.Sprite.Y);
        return frame;
    }

    // For tests: where the last SetContent put things.
    internal PxRect? SpriteRect => _layer?.Sprite;
    internal IReadOnlyList<PxRect> TextBoxes => _layer?.Texts ?? [];
    internal IReadOnlyList<PxRect> BarBoxes => _layer?.Bars ?? [];

    /// <summary>Nearest-neighbour blit: each source pixel becomes a scale x scale block; premultiplied "over", clipped to dst.</summary>
    internal static void BlitScaled(ReadOnlySpan<uint> src, int srcW, int srcH, int scale, Span<uint> dst, int dstW, int dstH, int x0, int y0)
    {
        for (var sy = 0; sy < srcH; sy++)
        {
            for (var sx = 0; sx < srcW; sx++)
            {
                var c = src[sy * srcW + sx];
                if (c >> 24 == 0)
                    continue;
                for (var by = 0; by < scale; by++)
                {
                    var y = y0 + sy * scale + by;
                    if ((uint)y >= (uint)dstH)
                        continue;
                    for (var bx = 0; bx < scale; bx++)
                    {
                        var x = x0 + sx * scale + bx;
                        if ((uint)x < (uint)dstW)
                            dst[y * dstW + x] = c >> 24 == 255 ? c : Over(c, dst[y * dstW + x]);
                    }
                }
            }
        }
    }

    /// <summary>Premultiplied BGRA "source over destination".</summary>
    internal static uint Over(uint src, uint dst)
    {
        var inv = 255 - (src >> 24);
        uint Channel(int shift) => ((src >> shift) & 0xFF) + (((dst >> shift) & 0xFF) * inv + 127) / 255;
        return Channel(24) << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }

    /// <summary>Straight 0xAARRGGBB to premultiplied.</summary>
    internal static uint Premultiply(uint argb) => Scale(argb | 0xFF000000, (argb >> 24) / 255.0);

    private static uint Scale(uint c, double k)
    {
        uint Channel(int shift) => (uint)Math.Round(((c >> shift) & 0xFF) * k, MidpointRounding.AwayFromZero);
        return Channel(24) << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }

    private readonly record struct Row(string Label, string Pct, string Reset, double? Fill, Severity Severity);

    private static Row[] Rows(UsageView v)
    {
        Row Of(WindowView? w, string label) => w is null
            ? new(label, Dash, "", null, Severity.Normal)
            : new(w.Label, UsageFormatter.Percent(w), UsageFormatter.ResetShort(w, v.TimeZone), w.LeftPct / 100.0, w.Severity);
        return [Of(v.FiveHour, "5h"), Of(v.SevenDay, "7d")];
    }

    private sealed class Plan
    {
        public int Width, Height, Scale;
        public double F;
        public PxRect Sprite;
        public Canvas Root = null!;
        public readonly List<PxRect> Texts = [];
        public readonly List<(PxRect Box, double? Fill, Severity Severity)> Bars = [];
    }

    private Plan Build(Row[] rows, int heightPx, int dpi, WidgetMode mode, Palette pal)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dpi);
        var f = dpi / 96.0;
        int Px(double dip) => (int)Math.Round(dip * f, MidpointRounding.AwayFromZero);
        var p = new Plan { Height = heightPx, F = f, Scale = SpriteScale(heightPx) };
        p.Sprite = new PxRect(Px(PadLeftDip), (heightPx - _atlas.FrameHeight * p.Scale) / 2, _atlas.FrameWidth * p.Scale, _atlas.FrameHeight * p.Scale);

        // Two lines like the taskbar clock: one line height apart, the pair centred; smaller text only when it would not fit.
        double em = Math.Round(FontDip * f), cap;
        int line, baseline0;
        static int Ascent(FontFamily font, double sizePx) => (int)Math.Round(font.Baseline * sizePx);
        static int LineBox(FontFamily font, double sizePx) => (int)Math.Round(font.LineSpacing * sizePx);
        while (true)
        {
            line = LineBox(TextFont, em);
            cap = CapHeight * em;
            baseline0 = (int)Math.Round((heightPx - line - cap) / 2 + cap, MidpointRounding.AwayFromZero);
            var (b0, l) = (baseline0, line); // the text and the (larger) reset icon both have to fit
            bool Fits(FontFamily font, double sizePx) => b0 >= Ascent(font, sizePx) && b0 + l - Ascent(font, sizePx) + LineBox(font, sizePx) <= heightPx;
            if ((Fits(TextFont, em) && Fits(IconFont, em * IconScale)) || em <= MinFontPx)
                break;
            em -= 0.5;
        }
        int Baseline(int row) => baseline0 + row * line;

        var root = p.Root = new Canvas { UseLayoutRounding = true };
        VisualTreeHelper.SetRootDpi(root, new DpiScale(f, f)); // text is hinted and laid out at the target DPI
        TextOptions.SetTextFormattingMode(root, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale); // per-pixel alpha rules out ClearType

        TextBlock Add(string text, Brush brush, string? tail = null, FontFamily? font = null)
        {
            var tb = new TextBlock { FontFamily = font ?? TextFont, FontSize = (font == IconFont ? IconScale : 1) * em / f };
            Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
            tb.Inlines.Add(new Run(text) { Foreground = brush });
            if (tail is not null)
                tb.Inlines.Add(new Run(tail) { Foreground = pal.Secondary });
            root.Children.Add(tb);
            tb.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return tb;
        }
        int Width(TextBlock tb) => (int)Math.Round(tb.DesiredSize.Width * f);
        int Measure(string text, FontFamily? font = null)
        {
            var tb = Add(text, pal.Primary, font: font);
            root.Children.Remove(tb);
            return Width(tb);
        }
        void Place(TextBlock tb, int x, int row)
        {
            var top = Baseline(row) - Ascent(tb.FontFamily, tb.FontSize * f);
            Canvas.SetLeft(tb, x / f);
            Canvas.SetTop(tb, top / f);
            p.Texts.Add(new PxRect(x, top, Width(tb), LineBox(tb.FontFamily, tb.FontSize * f)));
        }

        var x = p.Sprite.Right + Px(GapSpriteDip);
        var labels = rows.Select(r => Add(r.Label, pal.Secondary)).ToArray();
        for (var i = 0; i < rows.Length; i++)
            Place(labels[i], x, i);
        x += labels.Max(Width) + Px(GapLabelDip);

        var full = mode == WidgetMode.Full;
        if (full)
        {
            // Bars are pixel art: sized in sprite pixels and centred on the digits.
            var art = p.Scale;
            var barH = art * Math.Max(2, (int)Math.Round(BarHeightDip * f / art, MidpointRounding.AwayFromZero));
            var barW = art * (int)Math.Round(BarWidthDip * f / art, MidpointRounding.AwayFromZero);
            for (var i = 0; i < rows.Length && barH <= heightPx; i++) // a band lower than the bar (transient) gets none
            {
                var top = (int)Math.Round(Baseline(i) - cap / 2 - barH / 2.0, MidpointRounding.AwayFromZero);
                p.Bars.Add((new PxRect(x, Math.Clamp(top, 0, Math.Max(0, heightPx - barH)), barW, barH), rows[i].Fill, rows[i].Severity));
            }
            x += barW + Px(GapBarDip);
        }

        // Percent column, right-aligned; at least as wide as "≈100% left" so the widget does not jump when numbers change.
        // "left" in both modes: a bare number would not say whether it is used or left.
        // A missing window's dash lines up with the other row's "%", not with its "left".
        var pcts = rows.Select(r => r.Fill is null ? Add(Dash, pal.Secondary) : Add(r.Pct, pal.Percent(r.Severity), LeftWord)).ToArray();
        var pctW = Math.Max(Measure("≈100%" + LeftWord), pcts.Max(Width));
        var leftW = Measure(LeftWord);
        for (var i = 0; i < rows.Length; i++)
            Place(pcts[i], x + pctW - Width(pcts[i]) - (rows[i].Fill is null ? leftW : 0), i);
        x += pctW;

        if (full)
        {
            x += Px(GapPctDip);
            var iconW = Measure(ResetIcon, IconFont);
            var timeX = x + iconW + Px(GapIconDip);
            var timeW = TimeRefs.Max(d => Measure("≈" + d + " 00:00"));
            for (var i = 0; i < rows.Length; i++)
            {
                if (rows[i].Reset.Length == 0)
                    continue;
                Place(Add(ResetIcon, pal.Secondary, font: IconFont), x, i);
                var time = Add(rows[i].Reset, pal.Secondary);
                Place(time, timeX, i);
                timeW = Math.Max(timeW, Width(time));
            }
            x = timeX + timeW;
        }
        p.Width = x + Px(PadRightDip);
        return p;
    }

    private static uint[] Render(Plan p, Palette pal, bool stale)
    {
        var (w, h) = (p.Width, p.Height);
        var size = new Size(w / p.F, h / p.F);
        p.Root.Measure(size);
        p.Root.Arrange(new Rect(size));
        var rtb = new RenderTargetBitmap(w, h, 96 * p.F, 96 * p.F, PixelFormats.Pbgra32);
        rtb.Render(p.Root);
        var px = new uint[w * h];
        rtb.CopyPixels(px, w * 4, 0);

        AddHalo(px, w, h, pal.Halo);
        foreach (var (box, fill, severity) in p.Bars)
        {
            if (fill is not null) // a missing window gets no bar: an empty track would read as "0 % left"
                DrawBar(px, w, box, p.Scale, fill, pal.Bar(severity), pal.Track);
        }
        for (var i = 0; i < px.Length; i++)
        {
            if (stale)
                px[i] = Scale(px[i], StaleDim);
            if (px[i] >> 24 == 0)
                px[i] = MinAlpha;
        }
        return px;
    }

    // A soft 1 px outline under the text (strongest next to it, half at the diagonals): keeps it readable on a see-through taskbar.
    private static void AddHalo(uint[] px, int w, int h, uint halo)
    {
        var alpha = new byte[px.Length];
        for (var i = 0; i < px.Length; i++)
            alpha[i] = (byte)(px[i] >> 24);
        int A(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h ? alpha[y * w + x] : 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var near = Math.Max(Math.Max(A(x - 1, y), A(x + 1, y)), Math.Max(A(x, y - 1), A(x, y + 1)));
                var diagonal = Math.Max(Math.Max(A(x - 1, y - 1), A(x + 1, y - 1)), Math.Max(A(x - 1, y + 1), A(x + 1, y + 1))) / 2;
                var k = Math.Max(near, diagonal);
                if (k > 0)
                    px[y * w + x] = Over(px[y * w + x], Scale(halo, k / 255.0));
            }
        }
    }

    // Pixel-art bar in art x art blocks: chamfered corners, highlight row on top, shadow row at the bottom.
    private static void DrawBar(uint[] px, int stride, PxRect box, int art, double? fill, uint[] shades, uint track)
    {
        int cols = box.Width / art, rows = box.Height / art;
        var filled = fill is { } v ? (int)Math.Round(v * cols, MidpointRounding.AwayFromZero) : 0;
        if (fill > 0 && filled == 0)
            filled = 1; // 1 % still shows
        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                if ((r == 0 || r == rows - 1) && (c == 0 || c == cols - 1))
                    continue;
                var color = c >= filled ? track : shades[r == 0 ? 0 : r == rows - 1 ? 2 : 1];
                for (var y = box.Y + r * art; y < box.Y + (r + 1) * art; y++)
                    px.AsSpan(y * stride + box.X + c * art, art).Fill(color);
            }
        }
    }

    private sealed class Layer
    {
        public readonly int Scale;
        public readonly PxRect Sprite;
        public readonly uint[] Pixels;
        public readonly WidgetFrame[] Ring;
        public readonly PxRect[] Texts, Bars;
        public int Next;

        public Layer(Plan p, uint[] pixels)
        {
            (Scale, Sprite, Pixels) = (p.Scale, p.Sprite, pixels);
            Ring = [.. Enumerable.Range(0, 3).Select(_ => new WidgetFrame(p.Width, p.Height, new byte[pixels.Length * 4]))];
            Texts = [.. p.Texts];
            Bars = [.. p.Bars.Select(b => b.Box)];
        }
    }

    /// <summary>Colours per taskbar theme. Text follows the Windows 11 text fill colours; bars use the hare palette.</summary>
    private sealed record Palette(Brush Primary, Brush Secondary, Brush AmberText, Brush RedText, uint Halo, uint Track,
        uint[] Blue, uint[] Amber, uint[] Red)
    {
        public static readonly Palette Dark = new(
            Solid(0xFFFFFFFF), Solid(0xC8FFFFFF), Solid(0xFFFFC83D), Solid(0xFFFF8A8A),
            Halo: Premultiply(0x73000000), Track: Premultiply(0x8C265587),
            Blue: Bar(0xFF8FE0FC, 0xFF72C0E3, 0xFF4C79A8), Amber: Bar(0xFFFFE08A, 0xFFFFBF3C, 0xFFC27C00),
            Red: Bar(0xFFFFB0B0, 0xFFFF5C5C, 0xFFB02A2A));

        public static readonly Palette Light = new(
            Solid(0xE4000000), Solid(0x9E000000), Solid(0xFF9D5D00), Solid(0xFFC42B1C),
            Halo: Premultiply(0x99FFFFFF), Track: Premultiply(0x40265587),
            Blue: Bar(0xFF72C0E3, 0xFF4C79A8, 0xFF265587), Amber: Bar(0xFFFFBF3C, 0xFFE09400, 0xFF9D5D00),
            Red: Bar(0xFFFF7A7A, 0xFFE03C3C, 0xFF9C1F1F));

        public static Palette For(WidgetTheme theme) => theme == WidgetTheme.Light ? Light : Dark;
        public Brush Percent(Severity s) => s switch { Severity.Red => RedText, Severity.Amber => AmberText, _ => Primary };
        public uint[] Bar(Severity s) => s switch { Severity.Red => Red, Severity.Amber => Amber, _ => Blue };

        private static uint[] Bar(uint highlight, uint mid, uint shadow) => [highlight, mid, shadow];

        private static Brush Solid(uint argb)
        {
            var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
            brush.Freeze(); // frozen: usable from any thread
            return brush;
        }
    }
}
