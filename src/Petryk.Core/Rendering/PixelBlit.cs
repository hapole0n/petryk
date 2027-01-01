namespace Petryk.Rendering;

/// <summary>
/// The pixel work of the widget, without WPF: how large the hare is on a taskbar of a given height, and how one of its frames
/// gets onto the picture. Pixels are premultiplied 0xAARRGGBB, top-down.
/// </summary>
public static class PixelBlit
{
    /// <summary>Integer sprite scale for a widget height: x1 at 48 px (100 %), x2 at 60 px (125 %) and 72 px (150 %).</summary>
    public static int SpriteScale(int heightPx) => Math.Max(1, (heightPx - 4) / 24);

    /// <summary>Nearest-neighbour blit: each source pixel becomes a scale x scale block; premultiplied "over", clipped to dst.</summary>
    public static void BlitScaled(ReadOnlySpan<uint> src, int srcW, int srcH, int scale, Span<uint> dst, int dstW, int dstH, int x0, int y0)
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
    public static uint Over(uint src, uint dst)
    {
        var inv = 255 - (src >> 24);
        uint Channel(int shift) => ((src >> shift) & 0xFF) + (((dst >> shift) & 0xFF) * inv + 127) / 255;
        return Channel(24) << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }

    /// <summary>Straight 0xAARRGGBB to premultiplied.</summary>
    public static uint Premultiply(uint argb) => Dim(argb | 0xFF000000, (argb >> 24) / 255.0);

    /// <summary>Every channel of a premultiplied pixel times <paramref name="k"/>.</summary>
    public static uint Dim(uint c, double k)
    {
        uint Channel(int shift) => (uint)Math.Round(((c >> shift) & 0xFF) * k, MidpointRounding.AwayFromZero);
        return Channel(24) << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }
}
