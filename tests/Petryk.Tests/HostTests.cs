using System.Drawing;
using Petryk.Taskbar;

namespace Petryk.Tests;

public class DevHostTestTests
{
    [Theory]
    [InlineData("--dev-host-test", 30, false)]
    [InlineData("--dev-host-test 120", 120, false)]
    [InlineData("--dev-host-test --topmost", 30, true)]
    [InlineData("--dev-host-test 5 --topmost", 5, true)]
    [InlineData("--dev-host-test --topmost 5", 5, true)]
    public void Accepted_arguments(string args, int seconds, bool topmost)
    {
        Assert.True(DevHostTest.TryParseArgs(args.Split(' '), out var s, out var t));
        Assert.Equal((seconds, topmost), (s, t));
        Assert.Equal(AppMode.DevHostTest, Program.ParseArgs(args.Split(' ')));
    }

    [Theory]
    [InlineData("--dev-host-test 0")]
    [InlineData("--dev-host-test -5")]
    [InlineData("--dev-host-test 86401")]
    [InlineData("--dev-host-test abc")]
    [InlineData("--dev-host-test 5 6")]
    [InlineData("--dev-host-test --topmost --topmost")]
    [InlineData("--dev-host-test 5 --topmost x")]
    [InlineData("--demo --dev-host-test")]
    public void Rejected_arguments(string args)
    {
        Assert.False(DevHostTest.TryParseArgs(args.Split(' '), out _, out _));
        Assert.Null(Program.ParseArgs(args.Split(' ')));
    }

    [Fact]
    public void Test_frame_is_premultiplied_and_clickable_everywhere()
    {
        var frame = DevHostTest.MakeTestFrame(259, 48);
        Assert.Equal((259, 48), (frame.Width, frame.Height));
        Assert.Equal(259 * 48 * 4, frame.Pixels.Length);
        for (var i = 0; i < frame.Pixels.Length; i += 4)
        {
            var a = frame.Pixels[i + 3];
            Assert.True(a >= 1, $"pixel {i / 4} has alpha 0");
            Assert.True(frame.Pixels[i] <= a && frame.Pixels[i + 1] <= a && frame.Pixels[i + 2] <= a, $"pixel {i / 4} is not premultiplied");
        }
        Assert.Equal(1, frame.Pixels[3]);                          // the rounded corner is (almost) fully transparent
        Assert.True(frame.Pixels[(24 * 259 + 130) * 4 + 3] > 150); // the body is semi-transparent, not clear
    }
}

public class ThemeReaderTests
{
    [Fact]
    public void Reading_the_taskbar_theme_does_not_throw() => _ = ThemeReader.IsTaskbarLight();
}
