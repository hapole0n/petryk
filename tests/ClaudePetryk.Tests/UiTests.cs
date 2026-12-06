using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.UI;
using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace ClaudePetryk.Tests;

public class PopupTextTests
{
    // Thu 10 Dec 2026, 15:00 in Warsaw.
    private static readonly DateTimeOffset Now = T("2026-12-10T14:00:00Z");
    private static readonly MicState NoMic = new(null, false, MicProblem.None, null);

    private static UsageView Compose(UsageSnapshot? s, SourceStatus statusB = SourceStatus.Ok) =>
        UsageAggregator.Compose(s, null, SourceStatus.Ok, statusB, Now, Warsaw);

    private static UsageSnapshot Snap(DateTimeOffset at, UsageWindow? five, UsageWindow? seven, params NamedUsageWindow[] extra) =>
        new(five, seven, extra, at, UsageSource.StatusLine);

    [Theory]
    [InlineData(-5.0, "now")]
    [InlineData(0.0, "now")]
    [InlineData(0.4, "in 1 s")]
    [InlineData(9.0, "in 9 s")]
    [InlineData(59.2, "in 1 min 00 s")]
    [InlineData(249.0, "in 4 min 09 s")]
    [InlineData(7509.0, "in 2 h 5 min 09 s")]
    [InlineData(86399.5, "in 1 d 0 h 0 min")]
    [InlineData(274350.0, "in 3 d 4 h 12 min")]
    public void Countdown_counts_whole_seconds_up_and_drops_seconds_past_a_day(double seconds, string expected) =>
        Assert.Equal(expected, PopupText.Countdown(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Normal_view_has_a_row_per_window_with_exact_reset_and_live_countdown()
    {
        var view = Compose(Snap(Now.AddMinutes(-2), new(58, T("2026-12-10T16:13:00Z")), new(31, T("2026-12-13T08:00:00Z"))));
        var m = PopupText.Build(view, NoMic, null, Now.AddSeconds(30), "Next refresh possible at 15:02:30");

        Assert.Equal(
            new[]
            {
                new PopupRow("5-hour window", "42%", 42, Severity.Normal, "Resets Thu 10 Dec 17:13", "in 2 h 12 min 30 s"),
                new PopupRow("7-day window", "69%", 69, Severity.Normal, "Resets Sun 13 Dec 09:00", "in 2 d 17 h 59 min"),
            },
            m.Rows);
        Assert.Null(m.NoWindowsText);
        Assert.Equal("Claude Code status line · updated 2 min ago (14:58)", m.SourceText); // live clock: 2.5 min after the fetch
        Assert.Null(m.StaleText);
        Assert.Equal("Next refresh possible at 15:02:30", m.RefreshStatus);
        Assert.Equal(new System.Windows.GridLength(42, System.Windows.GridUnitType.Star), m.Rows[0].Fill);
        Assert.Equal(new System.Windows.GridLength(58, System.Windows.GridUnitType.Star), m.Rows[0].Rest);
    }

    [Fact]
    public void Stale_view_says_why_and_severity_follows_the_percent()
    {
        var view = Compose(Snap(Now.AddMinutes(-42), new(96, Now.AddHours(1)), new(82, Now.AddDays(2))), SourceStatus.NoNetwork);
        var m = PopupText.Build(view, NoMic, null, Now, refreshStatus: "  ");

        Assert.Equal("Stale: No network connection to api.anthropic.com.", m.StaleText);
        Assert.Equal("Claude Code status line · updated 42 min ago (14:18)", m.SourceText);
        Assert.Equal([Severity.Red, Severity.Amber], m.Rows.Select(r => r.Severity));
        Assert.Null(m.RefreshStatus); // blank status is hidden
    }

    [Fact]
    public void Assumed_resets_are_marked_with_approx()
    {
        var view = Compose(Snap(Now.AddMinutes(-4), new(97, Now.AddMinutes(-3)), new(88, T("2026-12-10T13:58:00Z"))));
        var m = PopupText.Build(view, NoMic, null, Now, null);

        Assert.Equal(new PopupRow("5-hour window", "≈100%", 100, Severity.Normal, "Assumed reset · next reset time unknown", ""), m.Rows[0]);
        Assert.Equal(new PopupRow("7-day window", "≈100%", 100, Severity.Normal, "Assumed reset · next ≈Thu 17 Dec 14:58", "≈ in 6 d 23 h 58 min"),
            m.Rows[1]);
    }

    [Fact]
    public void Extras_follow_the_main_windows_and_old_rows_say_how_old()
    {
        var older = Snap(Now.AddHours(-9), null, null, new NamedUsageWindow("extra_usage", "Extra usage", new(10, null)));
        var newer = Snap(Now.AddMinutes(-1), new(50, Now.AddHours(2)), null, new NamedUsageWindow("model:Fable", "Fable", new(12, Now.AddDays(3))));
        var view = UsageAggregator.Compose(newer, older with { Source = UsageSource.OAuth }, SourceStatus.Ok, SourceStatus.Ok, Now, Warsaw);
        var m = PopupText.Build(view, NoMic, null, Now, null);

        Assert.Equal(["5-hour window", "7-day · Fable", "Extra usage"], m.Rows.Select(r => r.Heading));
        Assert.Equal("Reset time unknown · as of 9 h 0 min ago", m.Rows[2].Reset);
        Assert.Equal("", m.Rows[2].Countdown);
    }

    [Fact]
    public void No_data_yet()
    {
        var view = UsageAggregator.Compose(null, null, SourceStatus.ClaudeCodeNotSeen, SourceStatus.NoData, Now, Warsaw);
        var m = PopupText.Build(view, NoMic, null, Now, null);

        Assert.Empty(m.Rows);
        Assert.Null(m.NoWindowsText);
        Assert.Equal("No usage data yet", m.SourceText);
        Assert.Equal("Stale: Claude Code has not run recently (no status line data).", m.StaleText);

        var empty = PopupText.Build(Compose(Snap(Now, null, null)), NoMic, null, Now, null);
        Assert.Equal("No usage windows reported.", empty.NoWindowsText);
    }

    [Fact]
    public void Microphone_line_comes_from_MicStatusText_and_problems_are_flagged()
    {
        var listening = new MicState("Microphone Array", true, MicProblem.None, null);
        var m = PopupText.Build(Compose(null), listening, null, Now, null);
        Assert.Equal(MicStatusText.Mic(listening), m.MicText);
        Assert.False(m.MicWarning);
        Assert.False(PopupText.Build(Compose(null), listening with { Problem = MicProblem.PausedDisplayOff }, null, Now, null).MicWarning);
        Assert.True(PopupText.Build(Compose(null), listening with { Problem = MicProblem.AccessDenied }, null, Now, null).MicWarning);
    }

    [Fact]
    public void Last_trigger_time_is_local_and_english_in_any_culture() => WithCulture("pl-PL", () =>
    {
        Assert.Equal("Last “Petryk”: never", PopupText.LastTrigger(null, Now, Warsaw));
        Assert.Equal("Last “Petryk”: 14:03:22", PopupText.LastTrigger(T("2026-12-10T13:03:22Z"), Now, Warsaw));
        Assert.Equal("Last “Petryk”: Wed 23:59:59", PopupText.LastTrigger(T("2026-12-09T22:59:59Z"), Now, Warsaw));
        Assert.Equal("Last “Petryk”: 14:03:22", PopupText.Build(Compose(null), NoMic, T("2026-12-10T13:03:22Z"), Now, null).LastTriggerText);
    });

    [Fact]
    public void Refresh_result_says_done_failed_scheduled_or_why_not()
    {
        string Text(bool requested, SourceStatus status, string note, DateTimeOffset? scheduled = null) =>
            PopupText.RefreshResult(new PollResult(requested, status, null, note), scheduled, Now, Warsaw);
        Assert.Equal("Refreshed at 15:00:00", Text(true, SourceStatus.Ok, "HTTP 200, usage received"));
        Assert.Equal("Refresh failed: HTTP 503", Text(true, SourceStatus.Error, "HTTP 503"));
        Assert.Equal("Refresh scheduled for 15:00:42", Text(false, SourceStatus.Ok, "the 60 s floor", Now.AddSeconds(42)));
        Assert.Equal("Not refreshed: the access token has expired", Text(false, SourceStatus.TokenExpired, "the access token has expired"));
        Assert.Equal("Not refreshed: x", Text(false, SourceStatus.Ok, "x", Now.AddSeconds(-1))); // a past schedule is not news
    }
}

public class PopupPlacementTests
{
    private static readonly Rectangle Work = new(0, 0, 1920, 1020); // 1920x1080 with a 60 px taskbar at the bottom

    [Fact]
    public void Centred_above_the_anchor_with_the_gap()
    {
        var p = Placement.Above(new Rectangle(270, 1026, 290, 48), new Size(425, 555), 10, Work);
        Assert.Equal(new Point(203, 1020 - 10 - 555), p);
    }

    [Fact]
    public void Kept_inside_the_work_area_sideways()
    {
        Assert.Equal(10, Placement.Above(new Rectangle(0, 1026, 100, 48), new Size(425, 555), 10, Work).X);
        Assert.Equal(1920 - 10 - 425, Placement.Above(new Rectangle(1850, 1026, 60, 48), new Size(425, 555), 10, Work).X);
    }

    [Fact]
    public void Below_a_taskbar_at_the_top()
    {
        var work = new Rectangle(0, 60, 1920, 1020);
        Assert.Equal(new Point(203, 60 + 10), Placement.Above(new Rectangle(270, 6, 290, 48), new Size(425, 555), 10, work));
    }

    [Fact]
    public void Taller_than_the_screen_stays_on_it()
    {
        var p = Placement.Above(new Rectangle(270, 1026, 290, 48), new Size(425, 1200), 10, Work);
        Assert.Equal(10, p.Y);
    }
}

public class DemoDriverTests
{
    private static readonly DateTimeOffset Now = T("2026-12-10T14:00:00Z");

    [Fact]
    public void States_cover_every_display_case()
    {
        var states = DemoDriver.States(Now, Warsaw).ToDictionary(s => s.Name, s => s.View);

        Assert.Equal(["normal", "amber", "red", "stale", "assumed", "no-5h", "extras"], states.Keys);
        Assert.All(states.Values, v => Assert.Equal(UsageSource.Demo, v.Source));
        Assert.Equal((42, 69), (states["normal"].FiveHour!.LeftPct, states["normal"].SevenDay!.LeftPct));
        Assert.False(states["normal"].IsStale);
        Assert.Equal(Severity.Amber, states["amber"].FiveHour!.Severity);
        Assert.Equal(Severity.Red, states["red"].FiveHour!.Severity);
        Assert.True(states["stale"].IsStale);
        Assert.Equal(SourceStatus.NoNetwork, states["stale"].StaleReason);
        Assert.NotNull(states["stale"].StaleDetail);
        Assert.True(states["assumed"].FiveHour!.IsAssumedReset);
        Assert.Equal(100, states["assumed"].FiveHour!.LeftPct);
        Assert.True(states["assumed"].SevenDay!.IsAssumedReset);
        Assert.False(states["assumed"].IsStale);
        Assert.Null(states["no-5h"].FiveHour);
        Assert.NotNull(states["no-5h"].SevenDay);
        Assert.Equal(["model:Fable", "model:Opus"], states["extras"].Extra.Select(e => e.Key));
    }

    [Fact]
    public void Cycles_through_the_states_and_raises_the_finger_for_5_of_every_15_seconds()
    {
        var clock = new ManualClock(Now);
        using var demo = new DemoDriver(clock);
        var views = new List<UsageView>();
        var finger = new List<bool>();
        demo.ViewChanged += views.Add;
        demo.FingerChanged += finger.Add;

        demo.Start();
        var (steps, raise) = (clock.Timers[0], clock.Timers[1]);
        Assert.Equal(TimeSpan.Zero, steps.Due); // first state at once
        for (var i = 0; i < 8; i++)
            steps.Fire();
        var expected = DemoDriver.States(Now, TimeZoneInfo.Local);
        Assert.Equal(expected.Select(s => s.View.FiveHour?.LeftPct), views.Take(7).Select(v => v.FiveHour?.LeftPct));
        Assert.Equal((views[0].FiveHour, views[0].SevenDay), (views[7].FiveHour, views[7].SevenDay)); // wraps around

        Assert.Equal(DemoDriver.FingerDown, raise.Due);
        raise.Fire();
        Assert.Equal(DemoDriver.FingerUp, raise.Due);
        raise.Fire();
        Assert.Equal(DemoDriver.FingerDown, raise.Due);
        raise.Fire();
        Assert.Equal([true, false, true], finger);

        demo.Stop(); // lowers the finger it left up
        Assert.Equal([true, false, true, false], finger);
        Assert.True(steps.Disposed && raise.Disposed);
    }
}

public class SettingsFormTests
{
    private static readonly CaptureDevice BuiltIn = new("{0.0.1}.{array}", "{0.0.1}.{001.{ARRAY}}", "Microphone Array (Realtek(R) Audio)", 115, false);
    private static readonly CaptureDevice Iriun = new("{0.0.1}.{iriun}", "{0.0.1}.{001.{IRIUN}}", "Microphone (Iriun Webcam)", -30, true);
    private static readonly CaptureDevice Headset = new("{0.0.1}.{headset}", null, "Headset (AirPods Max)", -75, false);
    private static readonly CaptureDevice[] Devices = [BuiltIn, Iriun, Headset];

    [Fact]
    public void Round_trip_through_settings_json_keeps_the_other_keys()
    {
        using var dir = new TempDir();
        var path = dir.File("settings.json");
        new AppSettings { KwsSensitivity = 7, StatuslineFreshSeconds = 240, MicrophoneDeviceId = Iriun.StableId, DebugSaveLastTrigger = true }.Save(path);

        var form = SettingsForm.From(AppSettings.Load(path), Devices);
        Assert.Equal(7, form.KwsSensitivity);
        Assert.Equal(Iriun.StableId, form.Microphone!.Value);
        form.KwsSensitivity = 3;
        form.SpeechModel = form.SpeechModels[1];
        form.FingerHoldSeconds = 4.5;
        form.FingerMaxSeconds = 90;
        form.FingerCooldownSeconds = 2;
        form.UsagePollSeconds = 300;
        var settings = AppSettings.Load(path);
        form.ApplyTo(settings);
        settings.Save(path);

        var back = AppSettings.Load(path);
        Assert.Equal(3, back.KwsSensitivity);
        Assert.Equal(SettingsForm.RussianModel, back.VoskModel);
        Assert.Equal((4.5, 90.0, 2.0, 300),
            (back.FingerHoldSeconds, back.FingerMaxSeconds, back.FingerCooldownSeconds, back.UsagePollSeconds));
        Assert.Equal((240, Iriun.StableId, true), (back.StatuslineFreshSeconds, back.MicrophoneDeviceId, back.DebugSaveLastTrigger)); // settings.json only
    }

    [Fact]
    public void Save_keeps_a_sensitivity_the_microphone_test_saved_meanwhile()
    {
        var form = SettingsForm.From(new AppSettings { KwsSensitivity = 5 }, Devices);
        var disk = new AppSettings { KwsSensitivity = 8 }; // the slider moved while the settings were open
        form.ApplyTo(disk);
        Assert.Equal(8, disk.KwsSensitivity);

        form.KwsSensitivity = 3; // changed here: this one wins
        form.ApplyTo(disk);
        Assert.Equal(3, disk.KwsSensitivity);
    }

    [Fact]
    public void Out_of_range_input_is_clamped_and_nonsense_keeps_the_old_value()
    {
        var settings = new AppSettings();
        new SettingsForm
        {
            KwsSensitivity = 17, FingerHoldSeconds = double.NaN, FingerMaxSeconds = 9999, FingerCooldownSeconds = -3,
            UsagePollSeconds = 10,
        }.ApplyTo(settings);

        Assert.Equal(10, settings.KwsSensitivity);
        Assert.Equal((3.0, 600.0, 0.0, 60), (settings.FingerHoldSeconds, settings.FingerMaxSeconds, settings.FingerCooldownSeconds, settings.UsagePollSeconds));
        new SettingsForm { KwsSensitivity = -2 }.ApplyTo(settings);
        Assert.Equal(1, settings.KwsSensitivity);
    }
}
