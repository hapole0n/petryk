using System.Buffers.Binary;
using System.IO.Compression;

namespace Petryk.Rendering;

/// <summary>
/// Reads the one kind of PNG the sprite atlas uses: 8 bits per channel, RGBA, not interlaced. The library has no picture
/// decoder of its own on every platform, and a dependency for 2 KB of pixels is not worth it.
/// </summary>
internal static class PngReader
{
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The picture as premultiplied 0xAARRGGBB pixels, top-down.</summary>
    /// <exception cref="InvalidDataException">Not a PNG, damaged, or of another kind.</exception>
    public static (int Width, int Height, uint[] Pixels) Read(Stream png)
    {
        using var copy = new MemoryStream();
        png.CopyTo(copy);
        ReadOnlySpan<byte> file = copy.ToArray();
        if (!file.StartsWith(Signature))
            throw new InvalidDataException("not a PNG");
        int width = 0, height = 0;
        using var idat = new MemoryStream();
        for (var at = Signature.Length; at + 12 <= file.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(file[at..]);
            if (length < 0 || at + 12 + length > file.Length)
                throw new InvalidDataException("PNG chunk longer than the file");
            var type = file.Slice(at + 4, 4);
            var data = file.Slice(at + 8, length);
            if (type.SequenceEqual("IHDR"u8))
            {
                (width, height) = (BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]));
                if (!data[8..].SequenceEqual((ReadOnlySpan<byte>)[8, 6, 0, 0, 0]) || width is <= 0 or > 8192 || height is <= 0 or > 8192)
                    throw new InvalidDataException("only 8-bit RGBA PNG files without interlacing are supported");
            }
            else if (type.SequenceEqual("IDAT"u8))
                idat.Write(data);
            else if (type.SequenceEqual("IEND"u8))
                break;
            at += 12 + length;
        }
        if (width == 0)
            throw new InvalidDataException("PNG without a header");
        idat.Position = 0;
        var stride = 4 * width;
        var (line, above) = (new byte[stride], new byte[stride]);
        var pixels = new uint[width * height];
        try
        {
            using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
            for (var y = 0; y < height; y++)
            {
                var filter = zlib.ReadByte();
                zlib.ReadExactly(line);
                Unfilter(filter, line, above);
                for (var x = 0; x < width; x++)
                    pixels[y * width + x] = Premultiply(line.AsSpan(4 * x, 4));
                (line, above) = (above, line);
            }
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("PNG data ends too early", e);
        }
        return (width, height, pixels);
    }

    // PNG specification, 9.2: every byte is stored as the difference to a prediction from its neighbours.
    private static void Unfilter(int filter, Span<byte> line, ReadOnlySpan<byte> above)
    {
        for (var i = 0; i < line.Length; i++)
        {
            int left = i >= 4 ? line[i - 4] : 0, up = above[i], upLeft = i >= 4 ? above[i - 4] : 0;
            line[i] += (byte)(filter switch
            {
                0 => 0,
                1 => left,
                2 => up,
                3 => (left + up) / 2,
                4 => Paeth(left, up, upLeft),
                _ => throw new InvalidDataException($"PNG filter {filter}"),
            });
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var p = left + up - upLeft;
        int a = Math.Abs(p - left), b = Math.Abs(p - up), c = Math.Abs(p - upLeft);
        return a <= b && a <= c ? left : b <= c ? up : upLeft;
    }

    private static uint Premultiply(ReadOnlySpan<byte> rgba)
    {
        uint a = rgba[3];
        uint Mul(uint v) => (v * a + 127) / 255;
        return a << 24 | Mul(rgba[0]) << 16 | Mul(rgba[1]) << 8 | Mul(rgba[2]);
    }
}
