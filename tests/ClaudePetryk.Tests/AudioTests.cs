using System.Runtime.InteropServices;
using ClaudePetryk.Audio;
using NAudio.Wave;
using static ClaudePetryk.Audio.CaptureDevices;

namespace ClaudePetryk.Tests;

public class CaptureDeviceScoreTests
{
    private static readonly Guid Local = new("00000000-0000-0000-ffff-ffffffffffff");
    private static readonly Guid BtContainer = new("6f1b4c2e-0000-4000-8000-000000000003");
    private static readonly Guid JackContainer = new("a120a8e6-0000-4000-8000-000000000004");
    private static readonly Guid UsbContainer = new("c0de0000-0000-4000-8000-000000000008");

    // The 11 capture endpoints of docs/recon/audio.md with the scores computed there (the AirPods owner's name left out).
    public static TheoryData<string, Guid?, Guid?, uint?, string?, int> Recon => new()
    {
        { "Microphone Array (Realtek(R) Audio)", Local, MicrophoneArray, 4, "INTELAUDIO", 115 },
        { "Microphone (Iriun Webcam)", Local, Microphone, 4, "ROOT", -30 },
        { "Headset (Someone's AirPods Max #2)", BtContainer, Headset, 5, "INTELAUDIO", -75 },
        { "Microphone (Realtek(R) Audio)", JackContainer, Microphone, 4, "INTELAUDIO", 35 },
        { "Stereo Mix (Realtek(R) Audio)", Local, AnalogConnector, 10, "INTELAUDIO", -55 },
        { "MIDI (Iriun Webcam)", Local, Synthesizer, 2, "ROOT", -130 },
        { "MIDI (Iriun Webcam) ", Local, Synthesizer, 2, "ROOT", -130 }, // #7, the NOTPRESENT twin
        { "Microphone (Realtek Audio USB)", UsbContainer, Microphone, 4, "USB", 0 },
        { "Microphone (Razer Barracuda X 2.4)", UsbContainer, Microphone, 4, "USB", 0 },
        { "Headset (Razer Barracuda X (BT))", BtContainer, Headset, 5, "INTELAUDIO", -75 },
        { "Headset (Redmi Buds 3 Lite)", BtContainer, Headset, 5, "INTELAUDIO", -75 },
    };

    [Theory]
    [MemberData(nameof(Recon))]
    public void Scores_match_the_recon_table(string name, Guid? container, Guid? jack, uint? formFactor, string? enumerator, int expected) =>
        Assert.Equal(expected, Score(new EndpointTraits(name, container, jack, formFactor, enumerator)));

    [Theory]
    [InlineData("Microphone (USB Camera)", "USB", 60)] // a webcam microphone inside the laptop: local container, not penalized
    [InlineData("Microphone (Steam Streaming Microphone)", "SWD", -30)]
    [InlineData("Mikrofon wewnętrzny", "BTHENUM", 10)]
    [InlineData("Microphone", null, 60)] // missing enumerator property
    public void Other_cases_from_the_heuristic(string name, string? enumerator, int expected) =>
        Assert.Equal(expected, Score(new EndpointTraits(name, Local, null, 4, enumerator)));

    private static CaptureDevice Device(string id, int score, Guid? jack = null, bool isDefault = false, string? stableId = null) =>
        new(id, stableId ?? "stable-" + id, "name-" + id, score, isDefault)
        {
            Traits = new EndpointTraits("name-" + id, Local, jack ?? Microphone, 4, "INTELAUDIO"),
        };

    private static readonly CaptureDevice BuiltIn = Device("{1}", 115, MicrophoneArray);
    private static readonly CaptureDevice Iriun = Device("{2}", -30, isDefault: true);
    private static readonly CaptureDevice AirPods = Device("{3}", -75, Headset);

    [Fact]
    public void Built_in_wins_and_the_default_device_is_never_taken()
    {
        Assert.Same(BuiltIn, PickBuiltIn([Iriun, AirPods, BuiltIn]));
        Assert.Null(PickBuiltIn([Iriun, AirPods])); // the default device scores below the threshold: NotFound
        Assert.Null(PickBuiltIn([Device("{4}", 49, isDefault: true)]));
        Assert.NotNull(PickBuiltIn([Device("{4}", 50)]));
    }

    [Fact]
    public void Ties_prefer_a_microphone_array_then_the_smaller_id()
    {
        var plain = Device("{a}", 80);
        var array = Device("{b}", 80, MicrophoneArray);
        var processing = Device("{c}", 80, ProcessingMicrophoneArray);
        Assert.Same(array, PickBuiltIn([plain, processing, array]));
        Assert.Same(plain, PickBuiltIn([Device("{z}", 80), plain]));
    }

    [Fact]
    public void Resolve_takes_the_saved_device_by_stable_id_then_id_then_the_built_in_one()
    {
        CaptureDevice[] active = [BuiltIn, Iriun, AirPods];
        Assert.Same(Iriun, Resolve(active, Iriun.StableId)); // the user's explicit choice beats the score
        Assert.Same(AirPods, Resolve(active, AirPods.Id));
        Assert.Same(BuiltIn, Resolve(active, null));
        Assert.Same(BuiltIn, Resolve(active, ""));
        Assert.Same(BuiltIn, Resolve(active, "{unplugged}")); // saved device not active: automatic
        Assert.Null(Resolve([Iriun, AirPods], "{unplugged}")); // and never the default device
        Assert.Null(Resolve([], null));
    }

    [Fact]
    public void Resolve_matches_the_stable_id_before_the_id()
    {
        var byStable = Device("{s}", 0, stableId: "X");
        var byId = Device("X", 0);
        Assert.Same(byStable, Resolve([byId, byStable], "X"));
    }
}

public class SoftwareConverterTests
{
    private const int InRate = 48000, OutRate = 16000;

    /// <summary>Stereo 48 kHz float sine (both channels equal) through the converter in 10 ms packets; returns the 16 kHz output.</summary>
    private static float[] Convert(double frequency, double amplitude, double seconds, out long steadyStateBytes)
    {
        var converter = new SoftwareConverter(WaveFormat.CreateIeeeFloatWaveFormat(InRate, 2));
        var frames = (int)(InRate * seconds);
        var interleaved = new float[frames * 2];
        for (var n = 0; n < frames; n++)
            interleaved[2 * n] = interleaved[2 * n + 1] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * n / InRate));
        var output = new float[frames / 3 + 16];
        var count = 0;
        steadyStateBytes = -1;
        long start = 0;
        for (var at = 0; at < frames; at += 480)
        {
            if (at == 48000) // after warm-up: from here on nothing may allocate
                start = GC.GetAllocatedBytesForCurrentThread();
            var packet = MemoryMarshal.AsBytes(interleaved.AsSpan(2 * at, 2 * Math.Min(480, frames - at)));
            var block = converter.Convert(packet);
            block.CopyTo(output.AsSpan(count));
            count += block.Length;
        }
        steadyStateBytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(count, frames / 3 - 40, frames / 3); // only the last half kernel is still pending
        return output[..count];
    }

    [Fact]
    public void One_kilohertz_keeps_its_frequency_and_level()
    {
        var output = Convert(1000, 0.5, 2, out var allocated);
        var window = output.AsSpan(1600, OutRate); // skip the onset; exactly 1000 cycles
        double i = 0, q = 0, energy = 0;
        for (var n = 0; n < window.Length; n++)
        {
            var phase = 2 * Math.PI * 1000 * n / OutRate;
            (i, q, energy) = (i + window[n] * Math.Cos(phase), q + window[n] * Math.Sin(phase), energy + window[n] * window[n]);
        }
        var amplitude = 2 * Math.Sqrt(i * i + q * q) / window.Length;
        Assert.InRange(20 * Math.Log10(amplitude / 0.5), -0.5, 0.5);
        // All the energy sits at 1 kHz: a shifted frequency would cancel in the correlation and leave energy elsewhere.
        var rms = Math.Sqrt(energy / window.Length);
        Assert.InRange(rms / (amplitude / Math.Sqrt(2)), 0.99, 1.01);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Ten_kilohertz_is_attenuated_by_at_least_40_dB()
    {
        var output = Convert(10000, 0.5, 2, out _);
        var window = output.AsSpan(1600, OutRate);
        double energy = 0;
        foreach (var s in window)
            energy += s * s;
        var attenuation = 20 * Math.Log10(Math.Sqrt(energy / window.Length) / (0.5 / Math.Sqrt(2)));
        Assert.True(attenuation <= -40, $"10 kHz attenuated by only {-attenuation:0.0} dB");
    }

    [Fact]
    public void Sixteen_kilohertz_input_is_only_downmixed()
    {
        var converter = new SoftwareConverter(new WaveFormat(OutRate, 16, 2));
        short[] pcm = [16384, 0, -32768, -32768];
        Assert.Equal(new[] { 0.25f, -1f }, converter.Convert(MemoryMarshal.AsBytes(pcm.AsSpan())).ToArray());
    }

    [Fact]
    public void Unsupported_formats_are_refused() =>
        Assert.Throws<NotSupportedException>(() => new SoftwareConverter(new WaveFormat(InRate, 24, 2)));

    [Fact]
    public void Downmix_averages_the_channels()
    {
        var mono = new float[3];
        SoftwareConverter.Downmix([1f, 0f, 0.5f, 0.5f, -1f, 1f], 2, mono);
        Assert.Equal(new[] { 0.5f, 0.5f, 0f }, mono);
        SoftwareConverter.Downmix([0.3f, 0.6f, 0.9f], 3, mono.AsSpan(0, 1));
        Assert.Equal(0.6f, mono[0], 6);

        var fromPcm = new float[3];
        SoftwareConverter.Downmix([32767, 32767, -32768, -32768, 16384, -16384], 2, fromPcm);
        Assert.Equal(new[] { 32767f / 32768, -1f, 0f }, fromPcm);
    }
}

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

public class DebugTriggerRecorderTests
{
    private const int Rate = 16000;

    [Fact]
    public async Task Disabled_keeps_no_buffer_and_writes_nothing()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "debug", "last_trigger.wav");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var recorder = new DebugTriggerRecorder(enabled: false, path);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1024, "a disabled recorder must not allocate the 8 s ring");
        var block = new float[160];
        recorder.Push(block); // warm-up
        recorder.SaveLast(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 500; i++)
            recorder.Push(block);
        recorder.SaveLast(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
        for (var i = 0; i < 500; i++)
            recorder.Push(block);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);

        await recorder.Written;
        Assert.False(recorder.Enabled);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [Fact]
    public async Task Enabled_writes_3_s_before_and_2_s_after_the_trigger_from_a_wav_file()
    {
        using var dir = new TempDir();
        var input = dir.File("input.wav");
        using (var writer = new WaveFileWriter(input, new WaveFormat(Rate, 16, 1)))
            for (var n = 0; n < 10 * Rate; n++)
                writer.WriteSample((float)(0.5 * Math.Sin(2 * Math.PI * n * 0.0123))); // the phase tells every position apart
        var expected = ReadSamples(input);

        var path = Path.Combine(dir.Path, "debug", "last_trigger.wav");
        var recorder = new DebugTriggerRecorder(enabled: true, path);
        for (var at = 0; at < expected.Length; at += 160)
        {
            recorder.Push(expected.AsSpan(at, 160));
            if (at + 160 == 6 * Rate)
                recorder.SaveLast(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
        }
        await recorder.Written;

        using (var reader = new WaveFileReader(path))
            Assert.Equal((Rate, 16, 1), (reader.WaveFormat.SampleRate, reader.WaveFormat.BitsPerSample, reader.WaveFormat.Channels));
        var clip = ReadSamples(path);
        Assert.Equal(5 * Rate, clip.Length);
        for (var n = 0; n < clip.Length; n++)
            Assert.True(Math.Abs(clip[n] - expected[3 * Rate + n]) <= 1.5f / 32768, $"sample {n}");
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Stop_lets_a_write_under_way_finish_and_starts_none_after_it()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "debug", "last_trigger.wav");
        var recorder = new DebugTriggerRecorder(enabled: true, path);
        var block = new float[160];
        recorder.SaveLast(TimeSpan.Zero, TimeSpan.FromMilliseconds(10));
        recorder.Push(block); // the clip is complete: its write starts
        recorder.SaveLast(TimeSpan.Zero, TimeSpan.FromMilliseconds(10)); // a second one, pending
        await recorder.Stop();
        Assert.True(File.Exists(path));

        DebugTriggerRecorder.DeleteLast(path);
        recorder.Push(block); // would complete the pending clip
        recorder.SaveLast(TimeSpan.Zero, TimeSpan.Zero);
        recorder.Push(block);
        await recorder.Written;
        Assert.False(File.Exists(path));
        DebugTriggerRecorder.DeleteLast(path); // nothing there: no error
    }

    [Fact]
    public void The_default_file_is_in_the_local_app_folder() =>
        Assert.Equal(Path.Combine(Infrastructure.AppPaths.LocalDir, "debug", "last_trigger.wav"), DebugTriggerRecorder.DefaultPath);

    private static float[] ReadSamples(string path)
    {
        using var reader = new WaveFileReader(path);
        var provider = reader.ToSampleProvider();
        var samples = new float[reader.SampleCount];
        var read = 0;
        while (read < samples.Length && provider.Read(samples.AsSpan(read)) is > 0 and var n)
            read += n;
        return samples[..read];
    }
}
