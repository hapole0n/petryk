using System.Text.Json.Nodes;
using Petryk.Rendering;

namespace Petryk.Tests;

public class SpriteAtlasTests
{
    private static readonly SpriteAtlas Atlas = SpriteAtlas.LoadEmbedded();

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
        using var s = typeof(SpriteAtlas).Assembly.GetManifestResourceStream("Petryk.Sprites." + name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
