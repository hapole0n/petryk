using Petryk.Rendering;

namespace Petryk.Tests;

public class PixelBlitTests
{
    [Fact]
    public void Premultiplied_math()
    {
        Assert.Equal(0x80804000u, PixelBlit.Premultiply(0x80FF8000));
        Assert.Equal(0xFF80407Fu, PixelBlit.Over(0x80804000, 0xFF0000FF));
        Assert.Equal(0xFF123456u, PixelBlit.Over(0xFF123456, 0xFFFFFFFF)); // opaque source wins
        Assert.Equal(0x80402010u, PixelBlit.Over(0, 0x80402010));          // transparent source keeps the destination
    }

    [Theory]
    [InlineData(48, 1)] // 100 %
    [InlineData(60, 2)] // 125 %
    [InlineData(72, 2)] // 150 %
    [InlineData(100, 4)]
    [InlineData(6, 1)]
    public void The_hare_has_a_whole_number_scale(int height, int scale) => Assert.Equal(scale, PixelBlit.SpriteScale(height));

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 3, 5)]
    [InlineData(3, -10, 60)] // partly outside: clipped, nothing thrown
    public void Every_sprite_pixel_becomes_a_block_and_the_rest_stays(int scale, int x0, int y0)
    {
        const int W = 120, H = 90;
        const uint Ground = 0xFF102030;
        var atlas = SpriteAtlas.LoadEmbedded();
        foreach (var name in atlas.FrameNames)
        {
            var picture = new uint[W * H];
            Array.Fill(picture, Ground);
            var sprite = atlas.Pixels(name);
            PixelBlit.BlitScaled(sprite, atlas.FrameWidth, atlas.FrameHeight, scale, picture, W, H, x0, y0);
            for (var y = 0; y < H; y++)
            {
                for (var x = 0; x < W; x++)
                {
                    var (sx, sy) = ((int)Math.Floor((x - x0) / (double)scale), (int)Math.Floor((y - y0) / (double)scale));
                    var inside = sx >= 0 && sx < atlas.FrameWidth && sy >= 0 && sy < atlas.FrameHeight;
                    var expected = inside && sprite[sy * atlas.FrameWidth + sx] is var c && c != 0 ? c : Ground;
                    Assert.True(picture[y * W + x] == expected, $"{name}: pixel {x},{y}");
                }
            }
        }
    }
}
