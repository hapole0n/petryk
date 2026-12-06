using ClaudePetryk.Audio;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Speech;
using ClaudePetryk.UI;

namespace ClaudePetryk;

/// <summary>
/// Normal mode's ears: an <see cref="IAudioSource"/> (the built-in microphone, or a WAV file for --mic-file) feeds
/// the <see cref="SpeechPipeline"/>, and the <see cref="DebugTriggerRecorder"/> only while settings.json enables it. The models
/// load off the UI thread and the source starts only once they have; missing models or a failing native DLL become
/// <see cref="MicProblem.ModelsMissing"/> / <see cref="MicProblem.Error"/> and never stop the widget. Logs one heartbeat line a
/// minute (numbers only) and reopens a source that delivered nothing for a minute while listening. Also the microphone test
/// window's source. Control steps run one at a time on the thread pool; events come on the pipeline's, the capture's or the
/// pool's threads.
/// </summary>
public sealed class SpeechService : ICalibrationSource, IDisposable
{
    private static readonly TimeSpan TriggerBefore = TimeSpan.FromSeconds(3), TriggerAfter = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromMinutes(1);

    private readonly IAudioSource _source;
    private readonly string _settingsPath, _modelsDir;
    private readonly TimeProvider _time;
    private readonly ITimer _heartbeat;
    private readonly Lock _gate = new(), _stats = new();
    private Task _tail = Task.CompletedTask;
    private bool _closing, _calibrating; // _calibrating: control steps only
    private AppSettings _settings;
    private SpeechPipeline? _pipeline;
    private DebugTriggerRecorder? _recorder;
    private MicState? _problem; // the speech side failed: shown instead of the source's state

    // Heartbeat counters since the last line, under _stats.
    private double _sumSquares, _peak;
    private long _samples, _speechSince;
    private TimeSpan _speech;
    private int _events;

    /// <param name="micFile">--mic-file: play this WAV file instead of opening the microphone.</param>
    public SpeechService(AppSettings settings, string? micFile)
        : this(settings, micFile is null ? null : new WavFileSource(micFile), AppPaths.SettingsFile, AppPaths.ModelsDir, TimeProvider.System) { }

    /// <param name="source">Null = the microphone of <see cref="AppSettings.MicrophoneDeviceId"/> (tests pass a fake).</param>
    internal SpeechService(AppSettings settings, IAudioSource? source, string settingsPath, string modelsDir, TimeProvider time)
    {
        (_settings, _settingsPath, _modelsDir, _time) = (settings, settingsPath, modelsDir, time);
        _source = source ?? new MicrophoneCapture(() => Settings.MicrophoneDeviceId, time);
        _source.StateChanged += _ => RaiseMic();
        _source.Samples += OnSamples;
        if (settings.DebugSaveLastTrigger)
            _recorder = new DebugTriggerRecorder(true);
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

    /// <summary>Loads the models, then starts the source; returns at once.</summary>
    public void Start() => Post(() =>
    {
        if (Load())
            _source.Start();
    });

    /// <summary>Display off: release the microphone; on: take it again.</summary>
    public void SetDisplayOn(bool on) => _source.SetDisplayOn(on);

    /// <summary>After resume from sleep: reopen the microphone, choosing the device anew.</summary>
    public void Restart() => _source.Restart();

    /// <summary>
    /// The settings window saved <paramref name="settings"/>: a new device reopens the microphone, a new sensitivity retunes the
    /// spotter, a new Vosk model reloads the pipeline (on the thread pool), the debug option creates or drops the recorder.
    /// </summary>
    public void Apply(AppSettings settings) => Post(() =>
    {
        var old = Settings;
        Volatile.Write(ref _settings, settings);
        if (settings.DebugSaveLastTrigger != old.DebugSaveLastTrigger)
            Volatile.Write(ref _recorder, settings.DebugSaveLastTrigger ? new DebugTriggerRecorder(true) : null);
        if (settings.VoskModel != old.VoskModel)
        {
            Unload(); // first: two pipelines at once would not fit in the 300 MB budget
            if (Load())
                _source.Start();
        }
        else if (settings.KwsSensitivity != old.KwsSensitivity)
            _pipeline?.SetSensitivity(settings.KwsSensitivity);
        if (settings.MicrophoneDeviceId != old.MicrophoneDeviceId)
            _source.Restart();
    });

    /// <summary>The microphone test's slider: saved to settings.json at once (atomic, other keys kept), then applied.</summary>
    public void SetSensitivity(int s)
    {
        s = Math.Clamp(s, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);
        try
        {
            var file = AppSettings.Load(_settingsPath);
            file.KwsSensitivity = s;
            file.Save(_settingsPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Saving the sensitivity to {_settingsPath} failed: {e.Message}");
        }
        Post(() =>
        {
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

    private void Unload() => Interlocked.Exchange(ref _pipeline, null)?.Dispose();

    private void Shutdown()
    {
        _heartbeat.Dispose();
        _source.Dispose();
        Unload();
    }

    /// <summary>Capture thread: into the pipeline's ring (and the debug recorder), and the heartbeat's level. Never waits.</summary>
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
        lock (_stats)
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
            lock (_stats)
            {
                if (_speechSince != 0)
                    (_speech, _speechSince) = (_speech + _time.GetElapsedTime(_speechSince, now), now);
                (sum, peak, samples, speech, events) = (_sumSquares, _peak, _samples, _speech, _events);
                (_sumSquares, _peak, _samples, _speech, _events) = (0, 0, 0, TimeSpan.Zero, 0);
            }
            var mic = Mic;
            var dropped = Volatile.Read(ref _pipeline)?.Dropped ?? 0;
            Log.Info(FormattableString.Invariant(
                $"Heartbeat: {mic.DeviceName ?? "no device"}, {(mic.Listening ? "listening" : mic.Problem.ToString())}, audio {samples / (double)MicrophoneCapture.SampleRate:0.0} s, ")
                + FormattableString.Invariant(
                $"level {Dbfs(samples > 0 ? Math.Sqrt(sum / samples) : 0):0.0} dBFS, peak {Dbfs(peak):0.0} dBFS, speech {speech.TotalSeconds:0.0} s, events {events}, ring drops {dropped * 1000 / MicrophoneCapture.SampleRate} ms, private WS {ProcessMemory.PrivateWorkingSetMb():0} MB"));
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
