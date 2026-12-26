using Petryk.Audio;

namespace Petryk.Tests;

public class MicrophoneCaptureTests
{
    private readonly ManualClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly Queue<OpenResult> _results = new();
    private int _opens;

    private MicrophoneCapture Create() => new(() => null, _clock, () =>
    {
        _opens++;
        return _results.TryDequeue(out var r) ? r : new(MicProblem.None, "Microphone Array", null);
    });

    private ManualTimer Retry => _clock.Timers[0]; // created first

    private static readonly OpenResult NotFound = new(MicProblem.NotFound, null, "no built-in microphone found");
    private static readonly OpenResult Denied = new(MicProblem.AccessDenied, "Microphone Array", "access is off");

    private async Task Fire(MicrophoneCapture mic)
    {
        Retry.Fire();
        await mic.WhenIdle();
    }

    [Theory]
    [InlineData(MicProblem.NotFound, 1, 1)]
    [InlineData(MicProblem.DeviceLost, 3, 5)]
    [InlineData(MicProblem.Error, 6, 60)]
    [InlineData(MicProblem.Error, 99, 60)]
    [InlineData(MicProblem.AccessDenied, 1, 60)]
    public void Retry_delays(MicProblem problem, int failures, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), MicrophoneCapture.RetryDelay(problem, failures));

    [Fact]
    public async Task Not_found_backs_off_1_2_5_10_30_60_then_stays_at_60()
    {
        using var mic = Create();
        for (var i = 0; i < 7; i++)
            _results.Enqueue(NotFound);
        mic.Start();
        await mic.WhenIdle();
        var delays = new List<double> { Retry.Due.TotalSeconds };
        for (var i = 0; i < 7; i++)
        {
            await Fire(mic);
            delays.Add(Retry.Due.TotalSeconds);
        }
        Assert.Equal(new[] { 1, 2, 5, 10, 30, 60, 60, Timeout.InfiniteTimeSpan.TotalSeconds }, delays); // the 8th try succeeds
        Assert.Equal(new MicState("Microphone Array", true, MicProblem.None, null), mic.State);
        Assert.Equal(8, _opens);
    }

    [Fact]
    public async Task A_lost_device_reconnects_from_1_s_and_reports_device_lost_meanwhile()
    {
        using var mic = Create();
        var states = new List<MicState>();
        mic.StateChanged += states.Add;
        mic.Start();
        await mic.WhenIdle();
        Assert.True(mic.State.Listening);

        mic.OnLost(null, "unplugged");
        await mic.WhenIdle();
        Assert.Equal((MicProblem.DeviceLost, false, "unplugged"), (mic.State.Problem, mic.State.Listening, mic.State.Detail));
        Assert.Equal(TimeSpan.FromSeconds(1), Retry.Due);

        _results.Enqueue(NotFound); // still gone: shown as DeviceLost, not NotFound
        await Fire(mic);
        Assert.Equal(MicProblem.DeviceLost, mic.State.Problem);
        Assert.Equal(TimeSpan.FromSeconds(2), Retry.Due);

        await Fire(mic); // back
        Assert.True(mic.State.Listening);
        Assert.Equal(Timeout.InfiniteTimeSpan, Retry.Due);
        Assert.Equal(new[] { MicProblem.None, MicProblem.DeviceLost, MicProblem.DeviceLost, MicProblem.None }, states.Select(s => s.Problem));

        mic.OnLost(null, "first");
        mic.OnLost(null, "second");
        await mic.WhenIdle();
        Assert.Equal("first", mic.State.Detail); // the second report found the stream closed already
    }

    [Fact]
    public async Task A_stream_that_dies_right_after_each_open_backs_off_until_one_lives_30_s()
    {
        using var mic = Create();
        mic.Start();
        await mic.WhenIdle();
        var delays = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            mic.OnLost(null, "AUDCLNT_E_RESOURCES_INVALIDATED");
            await mic.WhenIdle();
            delays.Add(Retry.Due.TotalSeconds);
            await Fire(mic); // opens fine, and dies again at once
            Assert.True(mic.State.Listening);
        }
        Assert.Equal(new double[] { 1, 2, 5, 10 }, delays);

        _clock.Now += MicrophoneCapture.StableFor; // this time it lived 30 s: a fresh loss
        mic.OnLost(null, "unplugged");
        await mic.WhenIdle();
        Assert.Equal(TimeSpan.FromSeconds(1), Retry.Due);
    }

    [Fact]
    public async Task Stop_releases_until_the_next_start()
    {
        using var mic = Create();
        _results.Enqueue(NotFound);
        mic.Start();
        await mic.WhenIdle();
        mic.Stop();
        await mic.WhenIdle();
        Assert.Equal(new MicState(null, false, MicProblem.None, null), mic.State);
        Assert.Equal(Timeout.InfiniteTimeSpan, Retry.Due);
        await Fire(mic); // a retry already on its way opens nothing
        Assert.Equal(1, _opens);

        mic.Start();
        await mic.WhenIdle();
        Assert.Equal((2, true), (_opens, mic.State.Listening));
        mic.Stop();
        await mic.WhenIdle();
        Assert.Equal(new MicState("Microphone Array", false, MicProblem.None, null), mic.State);
    }

    [Fact]
    public async Task A_resume_restart_skips_a_stream_the_display_opened_moments_ago()
    {
        using var mic = Create();
        mic.Start();
        await mic.WhenIdle();
        mic.Restart(afterResume: true); // display on opened it just now
        await mic.WhenIdle();
        Assert.Equal(1, _opens);

        _clock.Now += MicrophoneCapture.FreshOpen;
        mic.Restart(afterResume: true);
        await mic.WhenIdle();
        Assert.Equal((2, true), (_opens, mic.State.Listening));
    }

    [Fact]
    public async Task Access_denied_retries_every_60_s()
    {
        using var mic = Create();
        _results.Enqueue(Denied);
        _results.Enqueue(Denied);
        mic.Start();
        await mic.WhenIdle();
        Assert.Equal((MicProblem.AccessDenied, "access is off"), (mic.State.Problem, mic.State.Detail));
        Assert.Equal(TimeSpan.FromSeconds(60), Retry.Due);
        await Fire(mic);
        Assert.Equal(TimeSpan.FromSeconds(60), Retry.Due);
        await Fire(mic);
        Assert.True(mic.State.Listening);
    }

    [Fact]
    public async Task Display_off_releases_and_display_on_listens_again()
    {
        using var mic = Create();
        _results.Enqueue(NotFound);
        mic.Start();
        await mic.WhenIdle();
        Assert.Equal(TimeSpan.FromSeconds(1), Retry.Due);

        mic.SetDisplayOn(false);
        await mic.WhenIdle();
        Assert.Equal(MicProblem.PausedDisplayOff, mic.State.Problem);
        Assert.Equal(Timeout.InfiniteTimeSpan, Retry.Due); // no retries while off
        var opens = _opens;
        await Fire(mic); // a retry that was already on its way
        Assert.Equal((opens, MicProblem.PausedDisplayOff), (_opens, mic.State.Problem));

        mic.SetDisplayOn(true);
        await mic.WhenIdle();
        Assert.Equal((opens + 1, true), (_opens, mic.State.Listening));

        mic.SetDisplayOn(false);
        await mic.WhenIdle();
        Assert.Equal(new MicState("Microphone Array", false, MicProblem.PausedDisplayOff, "released while the display is off"), mic.State);
    }

    [Fact]
    public async Task Display_off_before_start_starts_paused()
    {
        using var mic = Create();
        mic.SetDisplayOn(false);
        mic.Start();
        await mic.WhenIdle();
        Assert.Equal((0, MicProblem.PausedDisplayOff), (_opens, mic.State.Problem));
    }

    [Fact]
    public async Task Restart_reopens_and_resets_the_backoff()
    {
        using var mic = Create();
        _results.Enqueue(NotFound);
        _results.Enqueue(NotFound);
        _results.Enqueue(NotFound);
        mic.Start();
        await mic.WhenIdle();
        await Fire(mic);
        Assert.Equal(TimeSpan.FromSeconds(2), Retry.Due);

        mic.Restart();
        await mic.WhenIdle();
        Assert.Equal(TimeSpan.FromSeconds(1), Retry.Due); // counted from the start again

        mic.Restart(); // succeeds; a restart of an open stream closes it and opens it again
        mic.Restart();
        await mic.WhenIdle();
        Assert.Equal((5, true), (_opens, mic.State.Listening));
    }

    [Fact]
    public async Task Dispose_stops_the_timers_and_ignores_later_calls()
    {
        var mic = Create();
        mic.Start();
        await mic.WhenIdle();
        mic.Dispose();
        Assert.All(_clock.Timers, t => Assert.True(t.Disposed));
        mic.Restart();
        mic.Dispose();
        await mic.WhenIdle();
        Assert.Equal(1, _opens);
    }
}
