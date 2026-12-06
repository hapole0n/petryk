using System.Drawing;
using ClaudePetryk.Taskbar;

namespace ClaudePetryk.Tests;

public class PlacementTests
{
    [Theory]
    [InlineData(684, 300, 120, PlacementFit.Full)]
    [InlineData(316, 300, 120, PlacementFit.Full)]      // exactly 8 px left on each side
    [InlineData(315, 300, 120, PlacementFit.Compact)]   // 1 px short for the full mode
    [InlineData(136, 300, 120, PlacementFit.Compact)]
    [InlineData(135, 300, 120, PlacementFit.Hidden)]
    [InlineData(0, 300, 120, PlacementFit.Hidden)]
    [InlineData(-50, 300, 120, PlacementFit.Hidden)]
    [InlineData(684, 0, 120, PlacementFit.Compact)]     // no full mode offered
    [InlineData(684, 0, 0, PlacementFit.Hidden)]
    public void Decide_picks_the_widest_mode_that_keeps_the_margins(int gap, int full, int compact, PlacementFit expected) =>
        Assert.Equal(expected, Placement.Decide(gap, full, compact));

    [Fact]
    public void Decide_honours_a_custom_margin() => Assert.Equal(PlacementFit.Compact, Placement.Decide(320, 300, 120, margin: 12));

    [Fact]
    public void Place_centres_horizontally_in_the_gap_and_vertically_in_the_band()
    {
        var gap = Rectangle.FromLTRB(0, 1020, 684, 1080);
        Assert.Equal(new Rectangle(192, 1026, 300, 48), Placement.Place(gap, 1020, 1080, 300, 48));
        // Odd leftovers round towards the left/top, never past the bounds.
        Assert.Equal(new Rectangle(191, 1025, 301, 49), Placement.Place(gap, 1020, 1080, 301, 49));
    }

    [Fact]
    public void Place_keeps_the_margin_on_both_sides_of_an_offset_gap()
    {
        var gap = Rectangle.FromLTRB(120, 1020, 436, 1080); // 316 wide: room for 300 px exactly
        var r = Placement.Place(gap, 1020, 1080, 300, 48)!.Value;
        Assert.Equal(gap.Left + Placement.Margin, r.Left);
        Assert.Equal(gap.Right - Placement.Margin, r.Right);
    }

    [Fact]
    public void Place_aligns_left_with_the_margin_when_there_is_no_widgets_button()
    {
        var gap = Rectangle.FromLTRB(0, 1020, 657, 1080);
        Assert.Equal(new Rectangle(Placement.Margin, 1026, 369, 48), Placement.Place(gap, 1020, 1080, 369, 48, alignLeft: true));
        // Same fit rule as centring: the margin to Start is kept, and a frame too wide for both margins hides.
        Assert.Null(Placement.Place(gap, 1020, 1080, 657 - 2 * Placement.Margin + 1, 48, alignLeft: true));
    }

    [Theory]
    [InlineData(301, 48)] // too wide for the margins
    [InlineData(100, 61)] // taller than the band
    [InlineData(0, 48)]
    [InlineData(100, 0)]
    public void Place_returns_null_when_the_frame_does_not_fit(int width, int height) =>
        Assert.Null(Placement.Place(Rectangle.FromLTRB(0, 1020, 316, 1080), 1020, 1080, width, height));
}

public class TaskbarGeometryTests
{
    private static readonly Rectangle Tray = Rectangle.FromLTRB(0, 1020, 1920, 1080);
    private const int Own = 4242;

    private static UiaElementInfo E(string id, int left, int right, int top = 1020, int bottom = 1080, bool offscreen = false,
        int pid = 1000, string cls = "") => new(id, cls, Rectangle.FromLTRB(left, top, right, bottom), offscreen, pid);

    [Fact]
    public void Before_UIA_answers_room_is_kept_for_the_Widgets_button_unless_it_is_off()
    {
        Assert.Equal(200, TaskbarGeometry.AssumedLeftBound(Tray, 120, widgetsOff: false)); // 160 DIP at 125 %
        Assert.Null(TaskbarGeometry.AssumedLeftBound(Tray, 120, widgetsOff: true));
        var layout = TaskbarGeometry.Compose(1, Tray, 120, 684, null, TaskbarGeometry.AssumedLeftBound(Tray, 120, false), "win32:Start")!;
        Assert.Equal(Rectangle.FromLTRB(200, 1020, 684, 1080), layout.GapRect);
    }

    [Fact]
    public void Left_obstacle_is_the_right_most_element_left_of_the_bound()
    {
        var elements = new[] { E("WidgetsButton", 4, 160), E("Weather", 20, 150), E("StartButton", 684, 740), E("Clock", 1800, 1900) };
        Assert.Equal(0, TaskbarGeometry.FindLeftObstacle(elements, Tray, 684, Own));
    }

    [Fact]
    public void Left_obstacle_ignores_what_cannot_be_one()
    {
        var elements = new[]
        {
            E("", 0, 1920),                                         // the whole taskbar frame
            E("", 0, 1536, 1020, 1068),                             // the input site reporting DIPs: wider than half the taskbar
            E("", 0, 684),                                          // a container spanning the whole free space
            E("ours", 200, 460, pid: Own),                          // our own surface (by process)
            E("", 200, 460, cls: "ClaudePetryk.TaskbarSurface"),    // ... or by class from another instance
            E("hidden", 300, 360, offscreen: true),
            E("empty", 400, 400),
            E("flyout", 100, 300, 700, 1000),                       // above the taskbar band
            E("straddles", 600, 700),                               // crosses the right bound
        };
        Assert.Equal(-1, TaskbarGeometry.FindLeftObstacle(elements, Tray, 684, Own));
    }

    [Fact]
    public void Compose_starts_the_gap_at_the_taskbar_edge_without_an_obstacle()
    {
        var l = TaskbarGeometry.Compose(1, Tray, 120, 684, Rectangle.FromLTRB(684, 1020, 740, 1080), null, "uia:StartButton")!;
        Assert.Equal(Rectangle.FromLTRB(0, 1020, 684, 1080), l.GapRect);
        Assert.False(l.WidgetsButtonFound);
        Assert.Equal((1020, 1080), (l.BandTop, l.BandBottom));
        Assert.Equal("uia:StartButton", l.Source);
    }

    [Fact]
    public void Compose_uses_the_obstacle_and_clamps_the_band_to_the_taskbar()
    {
        var l = TaskbarGeometry.Compose(1, Tray, 120, 684, Rectangle.FromLTRB(684, 1010, 740, 1076), 160, "uia:StartButton")!;
        Assert.Equal(Rectangle.FromLTRB(160, 1020, 684, 1076), l.GapRect);
        Assert.True(l.WidgetsButtonFound);
        Assert.Equal((1020, 1076), (l.BandTop, l.BandBottom));
    }

    [Fact]
    public void Compose_never_lets_the_left_bound_pass_the_right_one()
    {
        var l = TaskbarGeometry.Compose(1, Tray, 120, 684, null, 900, "uia:StartButton")!;
        Assert.Equal(0, l.GapRect.Width);
    }

    [Fact]
    public void Compose_refuses_to_guess()
    {
        Assert.Null(TaskbarGeometry.Compose(1, Tray, 120, null, null, null, "none"));                              // no right bound
        Assert.Null(TaskbarGeometry.Compose(1, Tray, 120, 0, null, null, "uia:StartButton"));                      // at the left edge
        Assert.Null(TaskbarGeometry.Compose(1, Tray, 120, 1921, null, null, "uia:StartButton"));                   // off the taskbar
        Assert.Null(TaskbarGeometry.Compose(1, Rectangle.FromLTRB(0, 0, 60, 1080), 120, 30, null, null, "x"));    // vertical taskbar
    }

    [Fact]
    public void Layouts_compare_by_value()
    {
        var a = TaskbarGeometry.Compose(1, Tray, 120, 684, null, null, "uia:StartButton");
        var b = TaskbarGeometry.Compose(1, Tray, 120, 684, null, null, "uia:StartButton");
        Assert.Equal(a, b);
        Assert.NotEqual(a, TaskbarGeometry.Compose(1, Tray, 120, 657, null, null, "uia:StartButton"));
    }

    [Fact]
    public void Fullscreen_and_auto_hide_checks()
    {
        var monitor = new Rectangle(0, 0, 1920, 1080);
        Assert.True(TaskbarGeometry.CoversMonitor(Rectangle.FromLTRB(-1, -1, 1921, 1081), monitor));
        Assert.True(TaskbarGeometry.CoversMonitor(Rectangle.FromLTRB(2, 0, 1920, 1080), monitor));
        Assert.False(TaskbarGeometry.CoversMonitor(Rectangle.FromLTRB(0, 0, 1920, 1020), monitor)); // a maximised window
        Assert.False(TaskbarGeometry.IsTrayHidden(Tray, monitor));
        Assert.True(TaskbarGeometry.IsTrayHidden(Rectangle.FromLTRB(0, 1078, 1920, 1138), monitor));
    }

    [Fact]
    public void Format_is_culture_independent() => Assert.Equal("(0,1020,684,1080) 684x60", TaskbarGeometry.Format(Rectangle.FromLTRB(0, 1020, 684, 1080)));
}

public class StabilityFilterTests
{
    [Fact]
    public void A_value_is_applied_on_its_second_offer_in_a_row()
    {
        var f = new StabilityFilter<int?>();
        Assert.False(f.Offer(5));
        Assert.True(f.HasPending);
        Assert.Null(f.Applied);
        Assert.True(f.Offer(5));
        Assert.Equal(5, f.Applied);
        Assert.False(f.HasPending);
        Assert.False(f.Offer(5)); // no change, no event
    }

    [Fact]
    public void Alternating_values_never_apply()
    {
        var f = new StabilityFilter<string>("a");
        Assert.False(f.Offer("b"));
        Assert.False(f.Offer("c"));
        Assert.False(f.Offer("b"));
        Assert.Equal("a", f.Applied);
    }

    [Fact]
    public void Returning_to_the_applied_value_cancels_the_pending_one()
    {
        var f = new StabilityFilter<string>("a");
        f.Offer("b");
        Assert.False(f.Offer("a"));
        Assert.False(f.HasPending);
        Assert.False(f.Offer("b")); // must be confirmed again from scratch
        Assert.Equal("a", f.Applied);
    }

    [Fact]
    public void Null_is_a_value_too()
    {
        var f = new StabilityFilter<string>("layout");
        Assert.False(f.Offer(null));
        Assert.True(f.Offer(null));
        Assert.Null(f.Applied);
    }
}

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
