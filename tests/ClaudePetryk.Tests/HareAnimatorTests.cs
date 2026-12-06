using ClaudePetryk.Rendering;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

public class HareAnimatorTests
{
    private static readonly SpriteAtlas Atlas = RenderTestUtil.Atlas;
    private static readonly DateTimeOffset Start = T("2026-12-07T12:00:00Z");
    private static readonly TimeSpan Ms = TimeSpan.FromMilliseconds(1), MinFrame = TimeSpan.FromMilliseconds(84);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (HareAnimator, Clock) New(int seed)
    {
        var clock = new Clock(Start);
        return (new HareAnimator(Atlas, clock, new Random(seed)), clock);
    }

    private static string[] Frames(string animation) => [.. Atlas.Animations[animation].Frames.Select(f => f.Frame)];

    [Fact]
    public void Starts_on_the_idle_head_with_the_first_blink_3_to_8_s_away()
    {
        var (a, _) = New(1);
        Assert.Equal(("head_idle", Frames("head_idle")[0], false), (a.CurrentAnimation, a.CurrentFrame, a.IsFinger));
        Assert.InRange(a.Tick()!.Value, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public void Idle_gaps_are_3_to_8_s_and_ear_and_nose_now_and_then_replace_a_blink()
    {
        var counts = new Dictionary<string, int>();
        TimeSpan minGap = TimeSpan.MaxValue, maxGap = TimeSpan.Zero;
        for (var seed = 0; seed < 200; seed++)
        {
            var (a, clock) = New(seed);
            var idleSince = clock.Now;
            var lastAt = new Dictionary<string, DateTimeOffset>();
            var animation = a.CurrentAnimation;
            var delay = a.Tick();
            while (clock.Now - Start < TimeSpan.FromMinutes(5))
            {
                clock.Now += delay!.Value;
                delay = a.Tick();
                if (a.CurrentAnimation == animation)
                    continue;
                if (animation == "head_idle")
                {
                    var gap = clock.Now - idleSince;
                    Assert.InRange(gap, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8));
                    (minGap, maxGap) = (gap < minGap ? gap : minGap, gap > maxGap ? gap : maxGap);
                    var action = a.CurrentAnimation;
                    Assert.Contains(action, new[] { "head_blink", "head_ear", "head_nose" });
                    counts[action] = counts.GetValueOrDefault(action) + 1;
                    // Ear ~every 20-40 s, nose ~every 15-30 s: once due, the next idle gap (<= 8 s) or one more action may delay it.
                    if (action != "head_blink" && lastAt.TryGetValue(action, out var previous))
                        Assert.InRange(clock.Now - previous, TimeSpan.FromSeconds(action == "head_ear" ? 20 : 15), TimeSpan.FromSeconds(action == "head_ear" ? 49 : 48));
                    lastAt[action] = clock.Now;
                }
                if (a.CurrentAnimation == "head_idle")
                    idleSince = clock.Now;
                animation = a.CurrentAnimation;
            }
        }
        Assert.True(minGap < TimeSpan.FromSeconds(3.1) && maxGap > TimeSpan.FromSeconds(7.9), $"gaps {minGap}..{maxGap}");
        Assert.True(counts["head_ear"] > 1000 && counts["head_nose"] > 1000, string.Join(", ", counts));
        Assert.True(counts["head_blink"] > counts["head_ear"] + counts["head_nose"], string.Join(", ", counts));
    }

    [Fact]
    public void Finger_plays_to_finger_loops_finger_idle_and_returns_through_to_head()
    {
        var (a, clock) = New(7);
        clock.Now += TimeSpan.FromSeconds(1); // still idle: the first blink is >= 3 s away
        a.SetFinger(true);
        Assert.True(a.IsFinger);

        var seen = new List<(string Animation, string Frame, TimeSpan Delay)>();
        var delay = a.Tick()!.Value;
        seen.Add((a.CurrentAnimation, a.CurrentFrame, delay));
        for (var i = 0; i < 9; i++)
        {
            clock.Now += delay;
            delay = a.Tick()!.Value;
            seen.Add((a.CurrentAnimation, a.CurrentFrame, delay));
        }
        var expected = Atlas.Animations["to_finger"].Frames.Select(f => ("to_finger", f))
            .Concat(Enumerable.Repeat(Atlas.Animations["finger_idle"].Frames, 3).SelectMany(x => x).Select(f => ("finger_idle", f)))
            .Take(seen.Count)
            .Select(x => (x.Item1, x.f.Frame, TimeSpan.FromMilliseconds(Math.Max(84, x.f.Ms))));
        Assert.Equal(expected, seen);

        clock.Now += TimeSpan.FromMilliseconds(100); // mid-frame, shown long enough: the release starts to_head now
        a.SetFinger(false);
        Assert.False(a.IsFinger);
        delay = a.Tick()!.Value;
        Assert.Equal(("to_head", Frames("to_head")[0]), (a.CurrentAnimation, a.CurrentFrame));
        for (var i = 1; i < Frames("to_head").Length; i++)
        {
            clock.Now += delay;
            delay = a.Tick()!.Value;
            Assert.Equal(("to_head", Frames("to_head")[i]), (a.CurrentAnimation, a.CurrentFrame));
        }
        clock.Now += delay;
        delay = a.Tick()!.Value;
        Assert.Equal(("head_idle", Frames("head_idle")[0]), (a.CurrentAnimation, a.CurrentFrame));
        Assert.InRange(delay, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public void Repeating_SetFinger_true_changes_nothing()
    {
        var (a, clockA) = New(3);
        var (b, clockB) = New(3);
        for (var t = 0; t < 12_000; t += 10)
        {
            clockA.Now = clockB.Now = Start + t * Ms;
            if (t == 1000)
            {
                a.SetFinger(true);
                b.SetFinger(true);
            }
            if (t is > 1000 and < 9000 && t % 70 == 0)
                b.SetFinger(true); // the word heard again and again while the finger is up
            if (t == 9000)
            {
                a.SetFinger(false);
                b.SetFinger(false);
            }
            Assert.Equal(a.Tick(), b.Tick());
            Assert.Equal((a.CurrentAnimation, a.CurrentFrame), (b.CurrentAnimation, b.CurrentFrame));
        }
        Assert.Equal("head_idle", a.CurrentAnimation);
    }

    [Fact]
    public void A_finger_request_during_a_blink_waits_for_the_minimum_frame_time()
    {
        var (a, clock) = New(11);
        var delay = a.Tick()!.Value;
        clock.Now += delay; // the first action starts
        a.Tick();
        Assert.Equal("head_blink", a.CurrentAnimation);
        var blinkFrame = a.CurrentFrame;
        clock.Now += 10 * Ms;
        a.SetFinger(true);
        Assert.Equal(MinFrame - 10 * Ms, a.Tick());
        Assert.Equal(blinkFrame, a.CurrentFrame);
        clock.Now += MinFrame - 10 * Ms;
        a.Tick();
        Assert.Equal(("to_finger", Frames("to_finger")[0]), (a.CurrentAnimation, a.CurrentFrame));
    }

    [Fact]
    public void A_release_during_to_finger_finishes_it_then_plays_to_head()
    {
        var (a, clock) = New(5);
        clock.Now += TimeSpan.FromSeconds(1);
        a.SetFinger(true);
        var delay = a.Tick()!.Value;
        a.SetFinger(false);
        Assert.Equal(delay, a.Tick()); // to_finger keeps its timing
        var toFinger = Frames("to_finger");
        for (var i = 1; i < toFinger.Length; i++)
        {
            clock.Now += delay;
            delay = a.Tick()!.Value;
            Assert.Equal(("to_finger", toFinger[i]), (a.CurrentAnimation, a.CurrentFrame));
        }
        clock.Now += delay;
        a.Tick();
        Assert.Equal(("to_head", Frames("to_head")[0]), (a.CurrentAnimation, a.CurrentFrame));
    }

    [Fact]
    public void Never_faster_than_12_fps_whatever_the_calls()
    {
        for (var seed = 0; seed < 40; seed++)
        {
            var rnd = new Random(seed);
            var (a, clock) = New(seed + 100);
            var (frame, changedAt) = (a.CurrentFrame, clock.Now);
            var due = clock.Now + a.Tick()!.Value;
            for (var i = 0; i < 4000; i++)
            {
                var roll = rnd.NextDouble();
                if (roll < 0.3) // something happens before the next change: the word is heard or the hold ends
                {
                    var at = clock.Now + rnd.Next(0, 120) * Ms;
                    clock.Now = at < due ? at : due;
                    a.SetFinger(rnd.NextDouble() < 0.6);
                }
                else
                    clock.Now = due + (roll < 0.5 ? rnd.Next(0, 40) * Ms : TimeSpan.Zero); // timers fire late at times
                var delay = a.Tick();
                Assert.NotNull(delay);
                Assert.True(delay > TimeSpan.Zero);
                if (a.CurrentFrame != frame)
                {
                    Assert.True(clock.Now - changedAt >= MinFrame, $"seed {seed}: {frame} -> {a.CurrentFrame} after {(clock.Now - changedAt).TotalMilliseconds} ms");
                    (frame, changedAt) = (a.CurrentFrame, clock.Now);
                }
                due = clock.Now + delay!.Value;
            }
        }
    }

    [Fact]
    public void Clock_jumps_neither_freeze_nor_rush_the_animation()
    {
        var (a, clock) = New(2);
        var delay = a.Tick();
        clock.Now -= TimeSpan.FromHours(1); // wall clock set back
        Assert.Equal(delay, a.Tick());

        clock.Now += TimeSpan.FromHours(3); // forward, e.g. after sleep: one action now, not a burst
        a.Tick();
        Assert.Contains(a.CurrentAnimation, new[] { "head_blink", "head_ear", "head_nose" });
        Assert.InRange(a.Tick()!.Value, MinFrame, TimeSpan.FromSeconds(1));
    }
}
