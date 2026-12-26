using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Speech;
using Petryk.UI;
using static Petryk.Tests.TestUtil;

namespace Petryk.Tests;

public class MicStatusTextTests
{
    private const string Device = "Microphone Array (Realtek(R) Audio)";
    private const string Nb = "\u00A0"; // no-break space: a wrapped status moves to the next line whole

    [Theory]
    [InlineData(MicProblem.None, true, Device, null, "Microphone: " + Device + "," + Nb + "listening")]
    [InlineData(MicProblem.None, true, null, null, "Microphone: listening")]
    [InlineData(MicProblem.None, false, Device, null, "Microphone: " + Device + "," + Nb + "starting…")]
    [InlineData(MicProblem.PausedDisplayOff, false, Device, null, "Microphone: " + Device + "," + Nb + "paused while the display is off")]
    [InlineData(MicProblem.SwitchedOff, false, null, null, "Microphone: switched off in the menu")]
    [InlineData(MicProblem.AccessDenied, false, Device, null,
        "Microphone: access is off in Windows Settings" + Nb + "›" + Nb + "Privacy" + Nb + "&" + Nb + "security" + Nb + "›" + Nb + "Microphone")]
    [InlineData(MicProblem.NotFound, false, null, null, "Microphone: built-in microphone not found, choose one in Settings")]
    [InlineData(MicProblem.DeviceLost, false, Device, null, "Microphone: " + Device + " lost," + Nb + "reconnecting")]
    [InlineData(MicProblem.DeviceLost, false, " ", null, "Microphone: device lost, reconnecting")]
    [InlineData(MicProblem.ModelsMissing, false, Device, null, "Microphone: speech models missing, reinstall Petryk")]
    [InlineData(MicProblem.Error, false, Device, "audio engine error 0x88890004", "Microphone: error, audio engine error 0x88890004")]
    [InlineData(MicProblem.Error, false, Device, null, "Microphone: error, see the logs")]
    public void Popup_line_for_every_state(MicProblem problem, bool listening, string? device, string? detail, string expected) =>
        Assert.Equal(expected, MicStatusText.Mic(new MicState(device, listening, problem, detail)));

    [Fact]
    public void Every_problem_has_a_line()
    {
        foreach (var problem in Enum.GetValues<MicProblem>())
            Assert.StartsWith("Microphone: ", MicStatusText.Mic(new MicState(Device, false, problem, null)));
    }

    [Fact]
    public void Line_adds_the_last_trigger_in_local_time()
    {
        var state = new MicState(Device, true, MicProblem.None, null);
        Assert.Equal(MicStatusText.Mic(state) + "\nLast “Petryk”: never", MicStatusText.Line(state, null));

        var at = DateTimeOffset.UtcNow.AddSeconds(-5);
        Assert.Equal(MicStatusText.Mic(state) + "\n" + PopupText.LastTrigger(at, DateTimeOffset.UtcNow, TimeZoneInfo.Local), MicStatusText.Line(state, at));
        Assert.Matches(@"\nLast “Petryk”: (\w{3} )?\d\d:\d\d:\d\d$", MicStatusText.Line(state, at));
    }

    [Fact]
    public void Tooltip_hint_only_for_problems_and_one_short_line()
    {
        foreach (var problem in Enum.GetValues<MicProblem>())
        {
            var hint = MicStatusText.TooltipHint(new MicState(Device, problem == MicProblem.None, problem, "some detail"));
            if (problem is MicProblem.None or MicProblem.PausedDisplayOff)
                Assert.Null(hint);
            else
            {
                Assert.NotNull(hint);
                Assert.DoesNotContain('\n', hint);
                Assert.InRange(hint.Length, 10, 60);
            }
        }
        Assert.Equal("Microphone blocked in Windows privacy settings", MicStatusText.TooltipHint(new(Device, false, MicProblem.AccessDenied, null)));
        Assert.Equal("Built-in microphone not found, choose one in Settings", MicStatusText.TooltipHint(new(null, false, MicProblem.NotFound, null)));
    }
}

public class CalibrationTests
{
    private static readonly DateTimeOffset T0 = T("2026-12-10T14:00:00Z"); // 15:00:00 in Warsaw

    [Theory]
    [InlineData(1, 0.50, "1, threshold 0.50")]
    [InlineData(5, 0.30, "5, threshold 0.30")]
    [InlineData(7, 0.20, "7, threshold 0.20")]
    [InlineData(10, 0.05, "10, threshold 0.05")]
    [InlineData(0, 0.50, "1, threshold 0.50")]
    [InlineData(15, 0.05, "10, threshold 0.05")]
    public void Sensitivity_sets_the_kws_threshold(int sensitivity, double threshold, string text) => WithCulture("pl-PL", () =>
    {
        Assert.Equal(threshold, KwsThreshold.For(sensitivity), 10);
        Assert.Equal(text, KwsThreshold.Describe(sensitivity));
    });

    [Theory]
    [InlineData(-60.0, 0.0)]
    [InlineData(-30.0, 0.5)]
    [InlineData(-15.0, 0.75)]
    [InlineData(0.0, 1.0)]
    [InlineData(3.0, 1.0)]
    [InlineData(-90.0, 0.0)]
    [InlineData(double.NegativeInfinity, 0.0)]
    [InlineData(double.NaN, 0.0)]
    public void Level_meter_maps_minus_60_to_0_dbfs(double dbfs, double fraction) => Assert.Equal(fraction, LevelMeter.Fraction(dbfs), 10);

    [Theory]
    [InlineData(-34.4, "-34 dBFS")]
    [InlineData(-0.4, "0 dBFS")]
    [InlineData(2.0, "0 dBFS")]
    [InlineData(-61.0, "below -60 dBFS")]
    [InlineData(double.NegativeInfinity, "below -60 dBFS")]
    [InlineData(double.NaN, "-")]
    public void Level_text(double dbfs, string expected) => WithCulture("pl-PL", () => Assert.Equal(expected, LevelMeter.Text(dbfs)));

    [Fact]
    public void Peak_hold_follows_rises_at_once_and_drops_after_the_hold()
    {
        var hold = new PeakHold(TimeSpan.FromSeconds(1.5));
        Func<double, TimeSpan> s = TimeSpan.FromSeconds;
        Assert.Equal(-40, hold.Update(-40, s(0)));
        Assert.Equal(-20, hold.Update(-20, s(0.1)));
        Assert.Equal(-20, hold.Update(-45, s(0.5)));
        Assert.Equal(-20, hold.Update(double.NaN, s(1.5)));
        Assert.Equal(-45, hold.Update(-45, s(1.7))); // 1.6 s after the high
        Assert.Equal(-30, hold.Update(-30, s(1.8)));
    }

    [Fact]
    public void Throttle_coalesces_a_burst_into_one_update_per_interval()
    {
        var throttle = new UiThrottle(TimeSpan.FromMilliseconds(66));
        Func<double, TimeSpan> ms = TimeSpan.FromMilliseconds;

        Assert.Equal(TimeSpan.Zero, throttle.Request(ms(1000))); // the first event: at once
        for (var i = 1; i <= 100; i++)
            Assert.Null(throttle.Request(ms(1000 + i * 0.1))); // the rest of the burst rides on it
        throttle.Ran(ms(1010));

        Assert.Equal(ms(56), throttle.Request(ms(1020))); // 66 ms after the last update
        Assert.Null(throttle.Request(ms(1030)));
        throttle.Ran(ms(1076));
        Assert.Equal(TimeSpan.Zero, throttle.Request(ms(1300))); // long after: at once again

        // 15 updates per second at most: a request every millisecond for a second runs about 15 times.
        var t = new UiThrottle(TimeSpan.FromSeconds(1.0 / 15));
        var (runs, due) = (0, (TimeSpan?)null);
        for (var now = 0; now < 1000; now++)
        {
            if (due is { } d && ms(now) >= d)
            {
                t.Ran(ms(now));
                (runs, due) = (runs + 1, null);
            }
            if (t.Request(ms(now)) is { } delay)
                due = ms(now) + delay;
        }
        Assert.InRange(runs, 14, 15);
    }

    [Fact]
    public void Feed_lists_events_and_only_the_candidates_below_the_threshold()
    {
        var feed = new CalibrationFeed(Warsaw);
        var rows = new List<CalibrationRow>();
        feed.AddCandidates(rows, [new(T0, "PATRICK", 0.2), new(T0.AddSeconds(1), "PATRYK", 0.4), new(T0.AddSeconds(2), "PETRIK", 0.3)], 0.30);
        feed.AddEvent(rows, new WakeWordEvent(T0.AddSeconds(3), "vosk-final", "петрику", 0.876));
        feed.AddEvent(rows, new WakeWordEvent(T0.AddSeconds(4), "kws", "PATRICK", null));

        Assert.Equal(
            new[]
            {
                new CalibrationRow("15:00:04", "kws", "PATRICK", "-", "event", true),
                new CalibrationRow("15:00:03", "vosk-final", "петрику", "0.88", "event", true),
                new CalibrationRow("15:00:00", "kws", "PATRICK", "≥ 0.20", "below threshold", false),
            },
            rows);
        Assert.Equal(2, feed.Events);
    }

    [Fact]
    public void Feed_skips_candidates_it_has_already_seen()
    {
        var feed = new CalibrationFeed(Warsaw);
        var rows = new List<CalibrationRow>();
        KwsCandidate a = new(T0, "PATRICK", 0.2), b = new(T0.AddSeconds(5), "PETRIK", 0.2), c = new(T0.AddSeconds(9), "PATRYK", 0.4);
        feed.AddCandidates(rows, [a], 0.45);
        feed.AddCandidates(rows, [a, b], 0.45); // each telemetry update repeats the recent ones
        feed.AddCandidates(rows, [b, a, c], 0.45);
        feed.AddCandidates(rows, [], 0.45);

        Assert.Equal(["15:00:09", "15:00:05", "15:00:00"], rows.Select(r => r.Time));
        Assert.Equal(0, feed.Events);
    }

    [Fact]
    public void Feed_updates_a_candidate_while_higher_spotters_fire_on_the_same_word()
    {
        var feed = new CalibrationFeed(Warsaw);
        var rows = new List<CalibrationRow>();
        feed.AddCandidates(rows, [new(T0, "PATRICK", 0.2)], 0.45);
        feed.AddCandidates(rows, [new(T0, "PATRICK", 0.4)], 0.45); // the 0.40 spotter a decode step later
        Assert.Equal("≥ 0.40", Assert.Single(rows).Score);

        feed.AddCandidates(rows, [new(T0, "PATRICK", 0.4), new(T0.AddSeconds(5), "PATRYK", 0.2)], 0.30);
        feed.AddEvent(rows, new WakeWordEvent(T0.AddSeconds(5), "kws", "PATRYK", null));
        feed.AddCandidates(rows, [new(T0, "PATRICK", 0.4), new(T0.AddSeconds(5), "PATRYK", 0.3)], 0.30); // reached it: an event
        Assert.Equal(new[] { ("15:00:05", "event"), ("15:00:00", "below threshold") }, rows.Select(r => (r.Time, r.Result)));
    }

    [Fact]
    public void Feed_keeps_the_newest_50_rows()
    {
        var feed = new CalibrationFeed(Warsaw);
        var rows = new List<CalibrationRow>();
        for (var i = 0; i < 60; i++)
            feed.AddEvent(rows, new WakeWordEvent(T0.AddSeconds(i), "kws", "PATRICK", null));

        Assert.Equal(CalibrationFeed.MaxRows, rows.Count);
        Assert.Equal("15:00:59", rows[0].Time);
        Assert.Equal("15:00:10", rows[^1].Time);
        Assert.Equal(60, feed.Events); // the counter counts the whole session
    }
}

public class SettingsChoiceTests
{
    private static readonly CaptureDevice BuiltIn = new("{0.0.1}.{array}", "{0.0.1}.{001.{ARRAY}}", "Microphone Array (Realtek(R) Audio)", 115, false);
    private static readonly CaptureDevice Iriun = new("{0.0.1}.{iriun}", "{0.0.1}.{001.{IRIUN}}", "Microphone (Iriun Webcam)", -30, true);
    private static readonly CaptureDevice Headset = new("{0.0.1}.{headset}", null, "Headset (AirPods Max)", -75, false);
    private static readonly CaptureDevice[] Devices = [BuiltIn, Iriun, Headset];

    private static SettingsForm Form(string? savedId, params CaptureDevice[] devices) =>
        SettingsForm.From(new AppSettings { MicrophoneDeviceId = savedId }, devices);

    [Fact]
    public void Automatic_comes_first_then_the_devices_by_name_with_the_default_marked()
    {
        var form = Form(null, Devices);
        Assert.Equal(
            new Choice[]
            {
                new("Automatic: built-in microphone (Microphone Array (Realtek(R) Audio))", null),
                new("Headset (AirPods Max)", "{0.0.1}.{headset}"), // no StableId: the Id
                new("Microphone (Iriun Webcam) (default)", "{0.0.1}.{001.{IRIUN}}"),
                new("Microphone Array (Realtek(R) Audio)", "{0.0.1}.{001.{ARRAY}}"),
            },
            form.Microphones);
        Assert.Same(form.Microphones[0], form.Microphone);
    }

    [Fact]
    public void Without_a_built_in_microphone_automatic_says_not_found()
    {
        Assert.Equal("Automatic: built-in microphone (not found)", Form(null, Iriun, Headset).Microphones[0].Label);
        Assert.Equal("Automatic: built-in microphone (not found)", Form(null).Microphones.Single().Label);
    }

    [Fact]
    public void A_saved_StableId_or_Id_selects_its_device_and_saves_the_StableId()
    {
        Assert.Equal("Microphone (Iriun Webcam) (default)", Form(Iriun.StableId, Devices).Microphone!.Label);
        Assert.Equal("Headset (AirPods Max)", Form(Headset.Id, Devices).Microphone!.Label);

        var byOldId = Form(Iriun.Id, Devices);
        Assert.Equal("Microphone (Iriun Webcam) (default)", byOldId.Microphone!.Label);
        var settings = new AppSettings { MicrophoneDeviceId = Iriun.Id };
        byOldId.ApplyTo(settings);
        Assert.Equal(Iriun.StableId, settings.MicrophoneDeviceId);

        var automatic = Form(Iriun.StableId, Devices);
        automatic.Microphone = automatic.Microphones[0];
        automatic.ApplyTo(settings);
        Assert.Null(settings.MicrophoneDeviceId);
    }

    [Fact]
    public void A_saved_device_that_is_not_connected_is_kept()
    {
        var form = Form("{0.0.1}.{001.{GONE}}", Devices);
        Assert.Equal(new Choice("Previously chosen device (not connected now)", "{0.0.1}.{001.{GONE}}"), form.Microphone);
        Assert.Equal(5, form.Microphones.Count);
        var settings = new AppSettings();
        form.ApplyTo(settings);
        Assert.Equal("{0.0.1}.{001.{GONE}}", settings.MicrophoneDeviceId);

        var blank = Form("  ", Devices); // blank = automatic
        Assert.Null(blank.Microphone!.Value);
        Assert.Equal(4, blank.Microphones.Count);
    }

    [Fact]
    public void Speech_model_choices_default_to_Ukrainian_and_keep_a_hand_edited_name()
    {
        var form = SettingsForm.From(new AppSettings(), []);
        Assert.Equal(["Ukrainian (default)", "Russian", "None: English and Polish only, less memory"], form.SpeechModels.Select(c => c.Label));
        Assert.Equal(SettingsForm.UkrainianModel, form.SpeechModel!.Value);

        Assert.Equal("Russian", SettingsForm.From(new AppSettings { VoskModel = SettingsForm.RussianModel }, []).SpeechModel!.Label);
        Assert.Equal(form.SpeechModels[2], SettingsForm.From(new AppSettings { VoskModel = SpeechModelPaths.NoVosk }, []).SpeechModel);

        var custom = SettingsForm.From(new AppSettings { VoskModel = "vosk-model-small-uk-v3-nano" }, []);
        Assert.Equal(new Choice("vosk-model-small-uk-v3-nano", "vosk-model-small-uk-v3-nano"), custom.SpeechModel);
        var settings = new AppSettings();
        custom.ApplyTo(settings);
        Assert.Equal("vosk-model-small-uk-v3-nano", settings.VoskModel);
    }
}
