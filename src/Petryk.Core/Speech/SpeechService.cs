using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.UI;

namespace Petryk.Speech;

/// <summary>
/// Normal mode's ears: an <see cref="IAudioSource"/> (the built-in microphone, or a WAV file for --mic-file) feeds
/// the <see cref="SpeechPipeline"/>, and the <see cref="DebugTriggerRecorder"/> only while settings.json enables it (off: its
/// file is deleted). The models load off the UI thread and the source runs only while a pipeline is loaded; missing models or
/// a failing native DLL become <see cref="MicProblem.ModelsMissing"/> / <see cref="MicProblem.Error"/> and never stop the
/// widget. When the source stops listening the pipeline ends the speech and starts fresh streams. Logs one heartbeat line a
/// minute (numbers only) and reopens a source that delivered nothing for a minute while listening. Also the microphone test
/// window's source. Control steps run one at a time on the thread pool; events come on the pipeline's, the capture's or the
/// pool's threads.
/// </summary>
public sealed class SpeechService : ICalibrationSource, IDisposable
{
    private static readonly TimeSpan TriggerBefore = TimeSpan.FromSeconds(3), TriggerAfter = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMinutes(1);

    private readonly IAudioSource _source;
    private readonly string _settingsPath, _modelsDir, _debugPath;
    private readonly TimeProvider _time;
    private readonly ITimer _heartbeat;
    // _level: the capture thread's sums, shared only with the heartbeat, so the capture thread never waits for the
    // below-normal pipeline thread; _stats: the pipeline thread's counters.
    private readonly Lock _gate = new(), _level = new(), _stats = new();
    private Task _tail = Task.CompletedTask;
    private bool _closing, _calibrating; // _calibrating: control steps only
    private bool _listening; // the source's last state: its StateChanged handler only (raised one at a time)
    private int _wantSensitivity; // the slider's newest value
    private AppSettings _settings;
    private SpeechPipeline? _pipeline;
    private DebugTriggerRecorder? _recorder;
    private MicState? _problem; // the speech side failed: shown instead of the source's state

    // Heartbeat counters since the last line: audio under _level, speech and events under _stats.
    private double _sumSquares, _peak;
    private long _samples, _speechSince;
    private TimeSpan _speech;
    private int _events;

    /// <param name="source">The microphone, or a <see cref="WavFileSource"/> for --mic-file. The service disposes it.</param>
    public SpeechService(AppSettings settings, IAudioSource source)
        : this(settings, source, AppPaths.SettingsFile, AppPaths.ModelsDir, TimeProvider.System) { }

    /// <param name="debugPath">The debug recording; <see cref="DebugTriggerRecorder.DefaultPath"/> by default (tests pass a temp file).</param>
    internal SpeechService(AppSettings settings, IAudioSource source, string settingsPath, string modelsDir, TimeProvider time,
        string? debugPath = null)
    {
        (_settings, _settingsPath, _modelsDir, _time) = (settings, settingsPath, modelsDir, time);
        _debugPath = debugPath ?? DebugTriggerRecorder.DefaultPath;
        _source = source;
        _source.StateChanged += OnSourceState;
        _source.Samples += OnSamples;
        if (settings.DebugSaveLastTrigger)
            _recorder = new DebugTriggerRecorder(true, _debugPath);
        else
            Post(() => DebugTriggerRecorder.DeleteLast(_debugPath)); // a recording left from when the option was on
        _heartbeat = time.CreateTimer(_ => Heartbeat(), null, HeartbeatEvery, HeartbeatEvery);
    }

    /// <summary>The settings in effect; <see cref="Apply"/> replaces them.</summary>
    public AppSettings Settings => Volatile.Read(ref _settings);

    public MicState Mic => Volatile.Read(ref _problem) ?? _source.State;

    public int Sensitivity => Settings.KwsSensitivity;

    /// <summary>Raised on any thread when <see cref="Mic"/> may have changed.</summary>
    public event Action<MicState>? MicChanged;

    /// <summary>A wake word, already logged (source, keyword and confidence only). Pipeline thread.</summary>
    public event Action<WakeWordEvent>? WordDetected;

    /// <summary>Silero VAD speech on (true) or off. Pipeline thread.</summary>
    public event Action<bool>? SpeechChanged;

    /// <summary>About 10 times a second while calibrating. Pipeline thread.</summary>
    public event Action<SpeechTelemetry>? Telemetry;

    /// <summary>Loads the models, then starts the source; returns at once. With the microphone switched off it does neither.</summary>
    public void Start() => Post(() => Listen(Settings.MicrophoneOn));

    /// <summary>The switch in the menu, saved to settings.json (other keys kept). Off: the microphone is released and the models
    /// leave the memory, so nothing listens until it is switched on again.</summary>
    public void SetMicrophoneOn(bool on) => Post(() =>
    {
        if (on == Settings.MicrophoneOn)
            return;
        Save(s => s.MicrophoneOn = on, "the microphone switch");
        Settings.MicrophoneOn = on;
        Listen(on);
    });

    /// <summary>Display off: release the microphone; on: take it again (nobody is in front of the computer then).</summary>
    public void SetDisplayOn(bool on) => _source.SetDisplayOn(on);

    /// <summary>After resume from sleep: reopen the microphone, choosing the device anew, unless the display-on event of the
    /// same wake has just opened it.</summary>
    public void Restart() => _source.Restart(afterResume: true);

    /// <summary>
    /// The settings window saved <paramref name="settings"/>: a new device reopens the microphone, a new sensitivity retunes the
    /// spotter, a new Vosk model reloads the pipeline (on the thread pool; the microphone stops when that fails), the debug
    /// option (settings.json only) creates the recorder or stops it and deletes its file.
    /// </summary>
    public void Apply(AppSettings settings) => Post(() =>
    {
        var old = Settings;
        Volatile.Write(ref _settings, settings);
        if (settings.DebugSaveLastTrigger != old.DebugSaveLastTrigger)
        {
            var previous = Interlocked.Exchange(ref _recorder, settings.DebugSaveLastTrigger ? new DebugTriggerRecorder(true, _debugPath) : null);
            // After a write already under way, never before it: the audio must not stay on disk.
            previous?.Stop().ContinueWith(_ => DebugTriggerRecorder.DeleteLast(_debugPath), TaskScheduler.Default);
        }
        if (settings.MicrophoneOn != old.MicrophoneOn)
            Listen(settings.MicrophoneOn);
        else if (!settings.MicrophoneOn)
            return; // nothing runs: the new values are read when the microphone is switched on
        else if (settings.VoskModel != old.VoskModel)
        {
            Unload(); // first: two pipelines at once would not fit in the 300 MB budget
            if (Load())
                _source.Start();
            else
                _source.Stop(); // nothing would hear the audio: release the microphone (and its indicator)
        }
        else if (settings.KwsSensitivity != old.KwsSensitivity)
            _pipeline?.SetSensitivity(settings.KwsSensitivity);
        if (settings.MicrophoneDeviceId != old.MicrophoneDeviceId)
            _source.Restart();
    });

    /// <summary>The microphone test's slider: saved to settings.json (atomic, other keys kept) and applied on the thread pool,
    /// never on the caller's (UI) thread; while dragging, only the newest value is written.</summary>
    public void SetSensitivity(int s)
    {
        s = Math.Clamp(s, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);
        Volatile.Write(ref _wantSensitivity, s);
        Post(() =>
        {
            if (s != Volatile.Read(ref _wantSensitivity))
                return; // a newer value is queued behind this step
            Save(file => file.KwsSensitivity = s, "the sensitivity");
            Settings.KwsSensitivity = s;
            _pipeline?.SetSensitivity(s);
        });
    }

    public void BeginCalibration() => SetCalibration(true);

    public void EndCalibration() => SetCalibration(false);

    public void Dispose()
    {
        Task last;
        lock (_gate)
        {
            if (_closing)
                return;
            _closing = true;
            last = _tail = _tail.ContinueWith(_ => Run(Shutdown), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        if (!last.Wait(TimeSpan.FromSeconds(10)))
            Log.Warn("Speech service: shutdown took longer than 10 s");
    }

    /// <summary>Tests: completes when every step posted so far has run.</summary>
    internal Task WhenIdle()
    {
        lock (_gate)
            return _tail;
    }

    private void SetCalibration(bool on) => Post(() =>
    {
        _calibrating = on;
        if (_pipeline is { } p)
            p.Calibration = on;
    });

    private void Post(Action step)
    {
        lock (_gate)
        {
            if (!_closing)
                _tail = _tail.ContinueWith(_ => Run(step), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private static void Run(Action step)
    {
        try
        {
            step();
        }
        catch (Exception e)
        {
            Log.Error("Speech service step failed", e);
        }
    }

    /// <summary>Changes one key of settings.json; a file that cannot be written is only logged.</summary>
    private void Save(Action<AppSettings> change, string what)
    {
        try
        {
            var file = AppSettings.Load(_settingsPath);
            change(file);
            file.Save(_settingsPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Saving {what} to {_settingsPath} failed: {e.Message}");
        }
    }

    private void Listen(bool on)
    {
        if (on)
        {
            if (Load())
                _source.Start();
            return;
        }
        _source.Stop();
        Unload();
        Log.Info("Microphone switched off");
        Volatile.Write(ref _problem, new MicState(null, false, MicProblem.SwitchedOff, null));
        RaiseMic();
    }

    /// <summary>Creates the pipeline for the current settings (1-2 s); false, with the problem shown and logged, when it cannot.</summary>
    private bool Load()
    {
        var settings = Settings;
        try
        {
            if (SpeechModelPaths.Locate(settings, _modelsDir, out var missing) is not { } models)
                return Fail(MicProblem.ModelsMissing, missing ?? "speech models missing", null);
            var pipeline = new SpeechPipeline(models, settings.KwsSensitivity, _time) { Calibration = _calibrating };
            pipeline.WordDetected += OnWord;
            pipeline.SpeechChanged += OnSpeech;
            pipeline.Telemetry += OnTelemetry;
            Volatile.Write(ref _pipeline, pipeline);
            ProcessMemory.Trim(); // what loading left behind would hold the whole app near the 300 MB budget
            if (Interlocked.Exchange(ref _problem, null) is not null)
                RaiseMic();
            return true;
        }
        catch (Exception e) // a missing or broken native DLL or model: the widget runs on without the word
        {
            return Fail(MicProblem.Error, "speech engine failed to load: " + e.Message, e);
        }
    }

    private bool Fail(MicProblem problem, string detail, Exception? e)
    {
        if (e is null)
            Log.Warn($"Not listening: {detail}");
        else
            Log.Error($"Not listening: {detail}", e);
        Volatile.Write(ref _problem, new MicState(null, false, problem, detail));
        RaiseMic();
        return false;
    }

    private void Unload()
    {
        if (Interlocked.Exchange(ref _pipeline, null) is not { } old)
            return;
        old.Dispose(); // joins its thread: no event of it comes after this
        bool speaking;
        lock (_stats)
            speaking = _speechSince != 0;
        if (speaking)
            OnSpeech(false); // nothing else would end the speech of the old pipeline
    }

    private void Shutdown()
    {
        _heartbeat.Dispose();
        _source.Dispose();
        Unload();
    }

    private void OnSourceState(MicState state)
    {
        if (_listening && !state.Listening)
            Volatile.Read(ref _pipeline)?.Reset(); // no audio now: end the speech; the next audio starts fresh streams
        _listening = state.Listening;
        RaiseMic();
    }

    /// <summary>Capture thread: into the pipeline's ring (and the debug recorder), and the heartbeat's level. Never waits
    /// for the pipeline thread.</summary>
    private void OnSamples(ReadOnlySpan<float> samples)
    {
        Volatile.Read(ref _pipeline)?.Push(samples);
        Volatile.Read(ref _recorder)?.Push(samples);
        double sum = 0, peak = 0;
        foreach (var x in samples)
        {
            sum += x * x;
            peak = Math.Max(peak, Math.Abs(x));
        }
        lock (_level)
        {
            (_sumSquares, _samples) = (_sumSquares + sum, _samples + samples.Length);
            _peak = Math.Max(_peak, peak);
        }
    }

    private void OnWord(WakeWordEvent e)
    {
        lock (_stats)
            _events++;
        Log.Info(FormattableString.Invariant($"Wake word: {e.Source} \"{e.Keyword}\"")
            + (e.Confidence is { } c ? FormattableString.Invariant($", confidence {c:0.00}") : ""));
        Volatile.Read(ref _recorder)?.SaveLast(TriggerBefore, TriggerAfter);
        WordDetected?.Invoke(e);
    }

    private void OnSpeech(bool speaking)
    {
        var now = _time.GetTimestamp();
        lock (_stats)
        {
            if (speaking)
                _speechSince = now;
            else if (_speechSince != 0)
                (_speech, _speechSince) = (_speech + _time.GetElapsedTime(_speechSince, now), 0);
        }
        SpeechChanged?.Invoke(speaking);
    }

    private void OnTelemetry(SpeechTelemetry t) => Telemetry?.Invoke(t);

    private void RaiseMic() => MicChanged?.Invoke(Mic);

    /// <summary>
    /// Once a minute: device, state, audio seconds, RMS level and peak, VAD speech seconds, events and ring drops: numbers only,
    /// never text or audio. A source that delivered nothing for the whole minute while listening is reopened: a WASAPI stream can
    /// stop without an error.
    /// </summary>
    private void Heartbeat()
    {
        try
        {
            double sum, peak;
            long samples;
            TimeSpan speech;
            int events;
            var now = _time.GetTimestamp();
            lock (_level)
            {
                (sum, peak, samples) = (_sumSquares, _peak, _samples);
                (_sumSquares, _peak, _samples) = (0, 0, 0);
            }
            lock (_stats)
            {
                if (_speechSince != 0)
                    (_speech, _speechSince) = (_speech + _time.GetElapsedTime(_speechSince, now), now);
                (speech, events) = (_speech, _events);
                (_speech, _events) = (TimeSpan.Zero, 0);
            }
            var mic = Mic;
            var dropped = Volatile.Read(ref _pipeline)?.Dropped ?? 0;
            Log.Info(FormattableString.Invariant(
                $"Heartbeat: {mic.DeviceName ?? "no device"}, {(mic.Listening ? "listening" : mic.Problem.ToString())}, audio {samples / (double)SpeechPipeline.SampleRate:0.0} s, ")
                + FormattableString.Invariant(
                $"level {Dbfs(samples > 0 ? Math.Sqrt(sum / samples) : 0):0.0} dBFS, peak {Dbfs(peak):0.0} dBFS, speech {speech.TotalSeconds:0.0} s, events {events}, ring drops {dropped * 1000 / SpeechPipeline.SampleRate} ms, private WS {ProcessMemory.PrivateWorkingSetMb():0} MB"));
            if (mic.Listening && samples == 0)
            {
                Log.Warn("No audio for a minute while listening: reopening the audio source");
                _source.Restart();
            }
        }
        catch (Exception e) // a timer callback must never throw: that would end the process
        {
            Log.Error("Speech heartbeat failed", e);
        }
    }

    private static double Dbfs(double v) => v > 1e-5 ? 20 * Math.Log10(v) : -100;
}
