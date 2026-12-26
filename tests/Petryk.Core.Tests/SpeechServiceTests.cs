using System.Diagnostics;
using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Speech;
using NAudio.Wave;

namespace Petryk.Tests;

public class SpeechServiceTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(DateTimeOffset.UnixEpoch);
    private readonly FakeSource _source = new();

    private string SettingsPath => _dir.File("settings.json");
    private string DebugPath => Path.Combine(_dir.Path, "debug", "last_trigger.wav");

    /// <summary>An empty models folder: the service can never load the pipeline.</summary>
    private SpeechService Create(AppSettings? settings = null) =>
        new(settings ?? new AppSettings(), _source, SettingsPath, _dir.File("models"), _clock, DebugPath);

    private ManualTimer Heartbeat => _clock.Timers[0];

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Missing_models_show_the_problem_and_never_open_the_source()
    {
        using var speech = Create();
        var states = new List<MicState>();
        speech.MicChanged += states.Add;
        speech.Start();
        await speech.WhenIdle();

        Assert.Equal((MicProblem.ModelsMissing, false), (speech.Mic.Problem, speech.Mic.Listening));
        Assert.Contains("encoder", speech.Mic.Detail);
        Assert.Equal(speech.Mic, Assert.Single(states));
        Assert.Equal(0, _source.Starts);

        _source.Raise(new MicState("Microphone Array", false, MicProblem.PausedDisplayOff, null));
        Assert.Equal(MicProblem.ModelsMissing, speech.Mic.Problem); // the speech problem wins over the source's state
    }

    [Fact]
    public async Task The_sensitivity_slider_saves_at_once_and_keeps_the_other_keys()
    {
        new AppSettings { KwsSensitivity = 5, UsagePollSeconds = 300, MicrophoneDeviceId = "mic" }.Save(SettingsPath);
        using var speech = Create(AppSettings.Load(SettingsPath));

        speech.SetSensitivity(8);
        await speech.WhenIdle();

        var back = AppSettings.Load(SettingsPath);
        Assert.Equal((8, 300, "mic"), (back.KwsSensitivity, back.UsagePollSeconds, back.MicrophoneDeviceId));
        Assert.Equal(8, speech.Sensitivity);
        speech.SetSensitivity(42);
        await speech.WhenIdle();
        Assert.Equal(10, AppSettings.Load(SettingsPath).KwsSensitivity);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(_dir.Path).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    public async Task Saved_settings_reopen_the_source_only_for_a_new_device()
    {
        using var speech = Create();
        speech.Apply(new AppSettings { KwsSensitivity = 3 });
        await speech.WhenIdle();
        Assert.Equal(0, _source.Restarts);
        Assert.Equal(3, speech.Settings.KwsSensitivity);

        speech.Apply(new AppSettings { MicrophoneDeviceId = "{0.0.1}.{usb}" });
        await speech.WhenIdle();
        Assert.Equal(1, _source.Restarts);
        Assert.Equal("{0.0.1}.{usb}", speech.Settings.MicrophoneDeviceId);
    }

    [Fact]
    public void The_heartbeat_reopens_a_source_that_went_silent_while_listening()
    {
        using var speech = Create();
        Assert.Equal(SpeechService.HeartbeatEvery, Heartbeat.Due);

        Heartbeat.Fire(); // not listening: nothing to reopen
        Assert.Equal(0, _source.Restarts);

        _source.Raise(new MicState("Microphone Array", true, MicProblem.None, null));
        _source.Deliver(new float[160]);
        Heartbeat.Fire(); // audio arrived this minute
        Assert.Equal(0, _source.Restarts);

        Heartbeat.Fire(); // a whole minute without audio while listening
        Assert.Equal(1, _source.Restarts);
    }

    [Fact]
    public async Task Display_state_and_resume_go_to_the_source()
    {
        using var speech = Create();
        speech.SetDisplayOn(false);
        speech.SetDisplayOn(true);
        speech.Restart();
        await speech.WhenIdle();
        Assert.Equal(new[] { false, true }, _source.Display);
        Assert.Equal(new[] { true }, _source.RestartKinds); // after resume: skipped when display on has just opened it
    }

    [Fact]
    public async Task A_speech_model_that_fails_to_load_stops_the_source()
    {
        using var speech = Create();
        speech.Apply(new AppSettings { VoskModel = "vosk-model-small-ru-0.22" });
        await speech.WhenIdle();
        Assert.Equal((0, 1), (_source.Starts, _source.Stops)); // nothing would hear the audio: the microphone is released
        Assert.Equal(MicProblem.ModelsMissing, speech.Mic.Problem);
    }

    [Fact]
    public async Task A_microphone_that_was_switched_off_stays_off_after_a_restart()
    {
        using var speech = Create(new AppSettings { MicrophoneOn = false });
        speech.Start();
        speech.Apply(new AppSettings { MicrophoneOn = false, VoskModel = "other", MicrophoneDeviceId = "usb", KwsSensitivity = 7 });
        await speech.WhenIdle();
        Assert.Equal((0, 0), (_source.Starts, _source.Restarts));
        Assert.Equal((MicProblem.SwitchedOff, false), (speech.Mic.Problem, speech.Mic.Listening)); // and no word about missing models
    }

    [Fact]
    public async Task The_switch_releases_the_microphone_and_is_saved_with_the_other_keys_kept()
    {
        new AppSettings { KwsSensitivity = 8, MicrophoneDeviceId = "mic" }.Save(SettingsPath);
        using var speech = Create(AppSettings.Load(SettingsPath));
        speech.SetMicrophoneOn(false);
        await speech.WhenIdle();
        Assert.Equal((0, 1), (_source.Starts, _source.Stops));
        Assert.Equal(MicProblem.SwitchedOff, speech.Mic.Problem);
        var saved = AppSettings.Load(SettingsPath);
        Assert.Equal((false, 8, "mic"), (saved.MicrophoneOn, saved.KwsSensitivity, saved.MicrophoneDeviceId));

        speech.SetMicrophoneOn(false); // a second time: nothing to do
        await speech.WhenIdle();
        Assert.Equal(1, _source.Stops);

        speech.SetMicrophoneOn(true);
        await speech.WhenIdle();
        Assert.True(AppSettings.Load(SettingsPath).MicrophoneOn);
        Assert.Equal(MicProblem.ModelsMissing, speech.Mic.Problem); // it tried to listen: the models folder of this test is empty
    }

    [ModelsFact]
    public async Task With_the_real_models_the_switch_starts_and_stops_listening()
    {
        using var speech = new SpeechService(new AppSettings { VoskModel = SpeechModelPaths.NoVosk }, _source, SettingsPath, AppPaths.ModelsDir, _clock, DebugPath);
        speech.Start();
        await speech.WhenIdle();
        _source.Raise(new MicState("Microphone Array", true, MicProblem.None, null));
        Assert.Equal((1, true), (_source.Starts, speech.Mic.Listening));

        speech.SetMicrophoneOn(false);
        await speech.WhenIdle();
        _source.Deliver(new float[1600]); // a last block on its way: nobody takes it
        Assert.Equal((1, MicProblem.SwitchedOff, false), (_source.Stops, speech.Mic.Problem, speech.Mic.Listening));

        speech.SetMicrophoneOn(true);
        await speech.WhenIdle();
        Assert.Equal((2, true), (_source.Starts, speech.Mic.Listening));
    }

    [Fact]
    public async Task With_the_debug_option_off_no_recording_stays_on_disk()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DebugPath)!);
        File.WriteAllText(DebugPath, "audio from when the option was on");
        File.WriteAllText(DebugPath + ".tmp", "an interrupted write");
        using (var speech = Create())
        {
            await speech.WhenIdle();
            Assert.False(File.Exists(DebugPath) || File.Exists(DebugPath + ".tmp"));
        }

        using var on = Create(new AppSettings { DebugSaveLastTrigger = true });
        await on.WhenIdle();
        File.WriteAllText(DebugPath, "a recording");
        on.Apply(new AppSettings { DebugSaveLastTrigger = true }); // unchanged: kept
        await on.WhenIdle();
        Assert.True(File.Exists(DebugPath));
        on.Apply(new AppSettings());
        await on.WhenIdle();
        for (var wait = Stopwatch.StartNew(); File.Exists(DebugPath) && wait.Elapsed < TimeSpan.FromSeconds(10);)
            await Task.Delay(10); // deleted once a write under way has finished
        Assert.False(File.Exists(DebugPath));
    }

    internal sealed class FakeSource : IAudioSource
    {
        public MicState State { get; private set; } = new(null, false, MicProblem.None, null);
        public int Starts { get; private set; }
        public int Restarts { get; private set; }
        public List<bool> Display { get; } = [];
        public bool Disposed { get; private set; }

        public event Action<MicState>? StateChanged;
        public event SamplesHandler? Samples;

        public int Stops { get; private set; }
        public List<bool> RestartKinds { get; } = []; // afterResume of each Restart

        public void Start() => Starts++;
        public void Stop() => Stops++;
        public void SetDisplayOn(bool on) => Display.Add(on);
        public void Restart(bool afterResume = false)
        {
            Restarts++;
            RestartKinds.Add(afterResume);
        }
        public void Dispose() => Disposed = true;

        public void Raise(MicState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }

        public void Deliver(float[] samples) => Samples?.Invoke(samples);
    }
}

public class WavFileSourceTests
{
    private const int Rate = 16000;

    [Fact]
    public void Plays_the_file_in_real_time_and_loops()
    {
        using var dir = new TempDir();
        var path = dir.File("half_second.wav");
        using (var writer = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1)))
            for (var i = 0; i < Rate / 2; i++)
                writer.WriteSample(0.25f);

        using var source = new WavFileSource(path);
        long received = 0;
        var level = 0f;
        source.Samples += s =>
        {
            level = s[0];
            Interlocked.Add(ref received, s.Length);
        };
        var clock = Stopwatch.StartNew();
        source.Start();
        while (Interlocked.Read(ref received) < Rate && clock.Elapsed < TimeSpan.FromSeconds(10))
            Thread.Sleep(10);

        Assert.True(Interlocked.Read(ref received) >= Rate, "a second of audio from a half-second file: it loops");
        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(0.8), $"real time, not as fast as possible ({clock.Elapsed})");
        Assert.Equal(0.25f, level, 0.001f);
        Assert.Equal(new MicState("WAV file half_second.wav", true, MicProblem.None, null), source.State);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_an_error_state()
    {
        using var dir = new TempDir();
        using var source = new WavFileSource(dir.File("missing.wav"));
        using var changed = new ManualResetEventSlim();
        source.StateChanged += _ => changed.Set();
        source.Start();

        Assert.True(changed.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal((MicProblem.Error, false), (source.State.Problem, source.State.Listening));
    }
}
