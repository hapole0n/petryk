using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClaudePetryk.Rendering;

/// <summary>One step of an animation: the atlas frame to show and for how long.</summary>
public sealed record SpriteAnimationFrame(string Frame, int Ms);

public sealed record SpriteAnimation(bool Loop, IReadOnlyList<SpriteAnimationFrame> Frames);

/// <summary>
/// The hare sprites built by tools/sprites (format: tools/sprites/FORMAT.md): every frame as premultiplied BGRA pixels
/// (uint 0xAARRGGBB, top-down, FrameWidth * FrameHeight) plus the animations. Immutable; safe to share between threads.
/// </summary>
public sealed class SpriteAtlas
{
    private const string PngResource = "ClaudePetryk.Sprites.atlas.png";
    private const string JsonResource = "ClaudePetryk.Sprites.atlas.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly Dictionary<string, uint[]> _frames;

    private SpriteAtlas(int frameWidth, int frameHeight, Dictionary<string, uint[]> frames, Dictionary<string, SpriteAnimation> animations)
    {
        FrameWidth = frameWidth;
        FrameHeight = frameHeight;
        _frames = frames;
        Animations = animations;
    }

    public int FrameWidth { get; }
    public int FrameHeight { get; }
    public IReadOnlyDictionary<string, SpriteAnimation> Animations { get; }
    public IEnumerable<string> FrameNames => _frames.Keys;

    /// <summary>The pixels of a frame. Throws <see cref="KeyNotFoundException"/> for an unknown name.</summary>
    public ReadOnlySpan<uint> Pixels(string frame) => _frames[frame];

    /// <summary>The atlas embedded in the exe (assets/sprites/atlas.png and atlas.json).</summary>
    public static SpriteAtlas LoadEmbedded()
    {
        var asm = typeof(SpriteAtlas).Assembly;
        using var png = asm.GetManifestResourceStream(PngResource) ?? throw new InvalidOperationException($"Missing resource {PngResource}");
        using var json = asm.GetManifestResourceStream(JsonResource) ?? throw new InvalidOperationException($"Missing resource {JsonResource}");
        return Load(png, json);
    }

    public static SpriteAtlas Load(Stream png, Stream json)
    {
        var meta = JsonSerializer.Deserialize<AtlasJson>(json, JsonOptions);
        if (meta is not { FrameWidth: > 0, FrameHeight: > 0, Frames: not null, Animations: not null })
            throw new InvalidDataException("atlas.json: missing frameWidth, frameHeight, frames or animations");

        var decoder = BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var image = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Pbgra32, null, 0);
        int w = image.PixelWidth, h = image.PixelHeight;
        var all = new uint[w * h];
        image.CopyPixels(all, w * 4, 0);

        var frames = new Dictionary<string, uint[]>(StringComparer.Ordinal);
        foreach (var (name, r) in meta.Frames)
        {
            if (r.W != meta.FrameWidth || r.H != meta.FrameHeight || r.X < 0 || r.Y < 0 || r.X + r.W > w || r.Y + r.H > h)
                throw new InvalidDataException($"atlas.json: frame '{name}' has the wrong size or lies outside the image");
            var px = new uint[r.W * r.H];
            for (var y = 0; y < r.H; y++)
                Array.Copy(all, (r.Y + y) * w + r.X, px, y * r.W, r.W);
            frames[name] = px;
        }
        foreach (var (name, a) in meta.Animations)
        {
            if (a.Frames is not { Count: > 0 } || a.Frames.Any(f => f.Frame is null || !frames.ContainsKey(f.Frame)))
                throw new InvalidDataException($"atlas.json: animation '{name}' is empty or uses an unknown frame");
        }
        return new SpriteAtlas(meta.FrameWidth, meta.FrameHeight, frames, new(meta.Animations, StringComparer.Ordinal));
    }

    private sealed record AtlasJson(int FrameWidth, int FrameHeight, Dictionary<string, FrameRect>? Frames,
        Dictionary<string, SpriteAnimation>? Animations);

    private sealed record FrameRect(int X, int Y, int W, int H);
}
