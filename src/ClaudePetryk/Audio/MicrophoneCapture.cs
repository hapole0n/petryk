using System.Runtime.InteropServices;
using ClaudePetryk.Infrastructure;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ClaudePetryk.Audio;

public enum MicProblem { None, NotFound, AccessDenied, DeviceLost, ModelsMissing, PausedDisplayOff, Error }

/// <summary>What the microphone does now. Problem None and not listening = not started yet.</summary>
public sealed record MicState(string? DeviceName, bool Listening, MicProblem Problem, string? Detail);

/// <summary>A block of 16 kHz mono float samples in [-1, 1]; the span is valid only during the call.</summary>
public delegate void SamplesHandler(ReadOnlySpan<float> mono16k);

/// <summary>Where the 16 kHz audio comes from: <see cref="MicrophoneCapture"/>, or <see cref="WavFileSource"/> for --mic-file.</summary>
public interface IAudioSource : IDisposable
{
    MicState State { get; }
    event Action<MicState>? StateChanged;
    event SamplesHandler? Samples;
    void Start();

    /// <summary>Stop listening until the next <see cref="Start"/>: nothing would hear the audio (the speech engine failed).</summary>
    void Stop();

    void SetDisplayOn(bool on);

    /// <param name="afterResume">After resume from sleep: skip it when the display-on event has just opened the stream.</param>
    void Restart(bool afterResume = false);
}

/// <summary>
/// Always-on capture from the built-in microphone: WASAPI shared mode, event-driven, 16 kHz mono float.
/// Takes the saved device or the built-in one (<see cref="CaptureDevices.Resolve"/>, never the default device), reconnects
/// with backoff when the device is lost, and releases the endpoint while the display is off. Control steps run one at a
/// time on the thread pool (so COM lives in the MTA and the UI thread never waits on a device); <see cref="Samples"/> is
/// raised on NAudio's capture thread.
/// </summary>
public sealed class MicrophoneCapture : IAudioSource
{
    public const int SampleRate = 16000;
    private const int BufferMs = 100; // WASAPI buffer; the engine signals every ~10 ms

    /// <summary>
    /// Wait before the next attempt after 1, 2, ... failures in a row; the last one repeats. A loss counts as the first, or as
    /// one more when the stream had been open less than <see cref="StableFor"/> (an endpoint that opens, then dies at once).
    /// </summary>
    internal static readonly TimeSpan[] Backoff = [.. new[] { 1, 2, 5, 10, 30, 60 }.Select(s => TimeSpan.FromSeconds(s))];
    internal static readonly TimeSpan AccessDeniedRetry = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan StableFor = TimeSpan.FromSeconds(30);
    /// <summary>A resume restart is skipped when the stream opened this recently (the display came on first and opened it).</summary>
    internal static readonly TimeSpan FreshOpen = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RescanDelay = TimeSpan.FromMilliseconds(500);

    private const int E_ACCESSDENIED = unchecked((int)0x80070005), E_INVALIDARG = unchecked((int)0x80070057),
        E_NOTFOUND = unchecked((int)0x80070490), AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004),
        AUDCLNT_E_UNSUPPORTED_FORMAT = unchecked((int)0x88890008);

    private readonly Func<string?> _preferredDeviceId;
    private readonly Func<OpenResult>? _fakeOpen;
    private readonly TimeProvider _time;
    private readonly ITimer _retry, _rescan;
    private readonly Lock _gate = new();
    private Task _tail = Task.CompletedTask;
    private bool _closing;

    // Owned by the control steps, which never overlap.
    private MMDeviceEnumerator? _enumerator; // for the notifications only
    private MMDeviceNotificationClient? _notifications;
    private MMDevice? _device;
    private WasapiRecorder? _recorder;
    private string? _deviceId, _deviceName;
    private bool _started, _open, _lost, _displayOn = true;
    private int _failures, _sampleErrors;
    private long _openedAt; // TimeProvider timestamp of the last successful open

    private MicState _state = new(null, false, MicProblem.None, null);

    /// <param name="preferredDeviceId">AppSettings.MicrophoneDeviceId (StableId or Id); null = the built-in microphone. Read at every attempt.</param>
    public MicrophoneCapture(Func<string?> preferredDeviceId, TimeProvider time) : this(preferredDeviceId, time, null) { }

    /// <summary>Tests: <paramref name="fakeOpen"/> stands in for the whole device layer.</summary>
    internal MicrophoneCapture(Func<string?> preferredDeviceId, TimeProvider time, Func<OpenResult>? fakeOpen)
    {
        _preferredDeviceId = preferredDeviceId;
        _fakeOpen = fakeOpen;
        _time = time;
        _retry = time.CreateTimer(_ => Post(Open), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _rescan = time.CreateTimer(_ => Post(Rescan), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public MicState State => Volatile.Read(ref _state);

    /// <summary>Raised on a thread-pool thread whenever <see cref="State"/> changes.</summary>
    public event Action<MicState>? StateChanged;

    /// <summary>Raised on the capture thread; handlers must return at once (copy, never block).</summary>
    public event SamplesHandler? Samples;

    /// <summary>How the 16 kHz stream is made, for diagnostics; null while closed.</summary>
    internal string? FormatPath { get; private set; }

    public void Start() => Post(() =>
    {
        if (_started)
            return;
        (_started, _failures, _lost) = (true, 0, false);
        if (_notifications is null) // kept across Stop
            Subscribe();
        if (_displayOn)
            Open();
        else
            SetState(Paused());
    });

    public void Stop() => Post(() =>
    {
        if (!_started)
            return;
        _started = false;
        _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Close();
        SetState(new(_deviceName, false, MicProblem.None, null)); // "not started"
    });

    /// <summary>Off: stop and release the endpoint (the Windows microphone indicator goes off). On: listen again.</summary>
    public void SetDisplayOn(bool on) => Post(() =>
    {
        if (_displayOn == on)
            return;
        _displayOn = on;
        if (on)
        {
            _failures = 0;
            Open();
            return;
        }
        _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Close();
        if (_started)
            SetState(Paused());
    });

    private MicState Paused() => new(_deviceName, false, MicProblem.PausedDisplayOff, "released while the display is off");

    /// <summary>Close and open again, choosing the device anew: after resume from sleep or a settings change.</summary>
    public void Restart(bool afterResume = false) => Post(() =>
    {
        if (afterResume && _open && _time.GetElapsedTime(_openedAt) < FreshOpen)
            return; // the display-on event of the same wake opened it a moment ago
        _failures = 0;
        Close();
        Open();
    });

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
        if (!last.Wait(TimeSpan.FromSeconds(5)))
            Log.Warn("Microphone: shutdown took longer than 5 s");
    }

    /// <summary>Tests: completes when every step posted so far has run.</summary>
    internal Task WhenIdle()
    {
        lock (_gate)
            return _tail;
    }

    /// <summary>The open stream died (removed, disabled, invalidated): close it and reconnect with backoff. Any thread.</summary>
    internal void OnLost(WasapiRecorder? recorder, string detail) => Post(() =>
    {
        if (!_open || (recorder is not null && recorder != _recorder))
            return; // an older stream, or closed on purpose meanwhile
        var stable = _time.GetElapsedTime(_openedAt) >= StableFor;
        Close();
        (_lost, _failures) = (true, stable ? 1 : _failures + 1); // dies right after each open: back off, not every second
        _retry.Change(RetryDelay(MicProblem.DeviceLost, _failures), Timeout.InfiniteTimeSpan);
        SetState(new(_deviceName, false, MicProblem.DeviceLost, detail));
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
            Log.Error("Microphone control step failed", e);
        }
    }

    private void Open()
    {
        if (!_started || !_displayOn || _open)
            return;
        _retry.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var r = _fakeOpen?.Invoke() ?? OpenDevice();
        if (r.Problem == MicProblem.None)
        {
            // _failures stays: OnLost judges by how long the stream lived; Start, Restart and display on reset it
            (_open, _lost, _deviceName, _openedAt) = (true, false, r.DeviceName, _time.GetTimestamp());
            SetState(new(r.DeviceName, true, MicProblem.None, null));
            return;
        }
        _failures++;
        var problem = r.Problem == MicProblem.NotFound && _lost ? MicProblem.DeviceLost : r.Problem; // still reconnecting after a loss
        _retry.Change(RetryDelay(problem, _failures), Timeout.InfiniteTimeSpan);
        SetState(new(r.DeviceName ?? _deviceName, false, problem, r.Detail));
    }

    internal static TimeSpan RetryDelay(MicProblem problem, int failures) =>
        problem == MicProblem.AccessDenied ? AccessDeniedRetry : Backoff[Math.Clamp(failures, 1, Backoff.Length) - 1];

    /// <summary>Endpoints changed (debounced): try now when closed; switch when the choice changed (the saved device came back).</summary>
    private void Rescan()
    {
        if (!_started || !_displayOn || _fakeOpen is not null)
            return;
        if (!_open)
        {
            Open();
            return;
        }
        if (CaptureDevices.Resolve(CaptureDevices.ListActive(), _preferredDeviceId()) is { } want && want.Id != _deviceId)
        {
            Log.Info($"Microphone: switching to {want.Name}");
            _failures = 0;
            Close();
            Open();
        }
    }

    private void Subscribe()
    {
        if (_fakeOpen is not null)
            return;
        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            // These come on the audio service's worker thread: only re-arm a timer there, never touch the audio stack.
            _notifications.DeviceAdded += (_, _) => RearmRescan();
            _notifications.DeviceRemoved += (_, _) => RearmRescan();
            _notifications.DeviceStateChanged += (_, _) => RearmRescan();
        }
        catch (Exception e)
        {
            Log.Warn($"Microphone: no device notifications ({e.Message}); the retries still run");
        }
    }

    private void RearmRescan()
    {
        try
        {
            _rescan.Change(RescanDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // a late notification during shutdown
        }
    }

    private OpenResult OpenDevice()
    {
        CaptureDevice? pick = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator(); // fresh each attempt: survives an audio service restart
            var preferred = _preferredDeviceId();
            pick = CaptureDevices.Resolve(CaptureDevices.ListActive(enumerator), preferred);
            if (pick is null)
                return new(MicProblem.NotFound, null, preferred is { Length: > 0 }
                    ? "the selected microphone is not connected, and no built-in microphone was found"
                    : "no built-in microphone found");
            _device = enumerator.GetDevice(pick.Id);
            _recorder = StartRecorder(_device);
            _deviceId = pick.Id;
            Log.Info($"Microphone open: {pick.Name} (score {pick.Score}), {FormatPath}");
            return new(MicProblem.None, pick.Name, null);
        }
        catch (Exception e)
        {
            Release();
            return e.HResult switch
            {
                E_ACCESSDENIED => new(MicProblem.AccessDenied, pick?.Name, MicrophonePrivacy.DeniedDetail()),
                AUDCLNT_E_DEVICE_INVALIDATED or E_NOTFOUND => new(MicProblem.DeviceLost, pick?.Name, "the device went away while opening"),
                _ => new(MicProblem.Error, pick?.Name, $"{e.Message} (0x{e.HResult:X8})"),
            };
        }
    }

    /// <summary>
    /// Asks the engine for 16 kHz mono float: in shared mode NAudio 3.3's WasapiRecorder initializes with
    /// AUTOCONVERTPCM | SRC_DEFAULT_QUALITY, so Windows downmixes and resamples. If the endpoint refuses, captures the mix
    /// format and converts here (<see cref="SoftwareConverter"/>).
    /// </summary>
    private WasapiRecorder StartRecorder(MMDevice device)
    {
        try
        {
            return StartRecorder(device, WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1));
        }
        catch (Exception e) when (e.HResult is AUDCLNT_E_UNSUPPORTED_FORMAT or E_INVALIDARG)
        {
            Log.Warn($"Microphone: the engine refused 16 kHz mono ({e.Message}); converting in software");
            return StartRecorder(device, null);
        }
    }

    private WasapiRecorder StartRecorder(MMDevice device, WaveFormat? format)
    {
        var builder = new WasapiRecorderBuilder().WithDevice(device).WithBufferLength(BufferMs); // shared mode, event sync: the defaults
        if (format is not null)
            builder.WithFormat(format);
        var recorder = builder.Build();
        try
        {
            var converter = format is null ? new SoftwareConverter(recorder.WaveFormat) : null;
            FormatPath = converter?.Description
                ?? $"WASAPI engine converter (AUTOCONVERTPCM, SRC_DEFAULT_QUALITY): {DeviceFormat(device)} -> 16000 Hz mono float";
            recorder.DataAvailable += (buffer, _, _, _) => Deliver(buffer, converter);
            recorder.RecordingStopped += (_, e) =>
            {
                if (e.Exception is { } ex) // null when we stopped it
                    OnLost(recorder, $"{ex.Message} (0x{ex.HResult:X8})");
            };
            recorder.StartRecording();
            return recorder;
        }
        catch
        {
            recorder.Dispose();
            throw;
        }
    }

    private void Deliver(ReadOnlySpan<byte> packet, SoftwareConverter? converter)
    {
        try
        {
            var samples = converter is null ? MemoryMarshal.Cast<byte, float>(packet) : converter.Convert(packet);
            if (!samples.IsEmpty)
                Samples?.Invoke(samples);
        }
        catch (Exception e)
        {
            if (Log.Sample(ref _sampleErrors)) // a converter or consumer bug must not stop the capture thread
                Log.Error($"Microphone: a packet could not be converted or handled (error {_sampleErrors})", e);
        }
    }

    /// <summary>"48000 Hz 2 ch 16-bit" from PKEY_AudioEngine_DeviceFormat (a WAVEFORMATEX blob): what the engine converts from.</summary>
    private static string DeviceFormat(MMDevice device)
    {
        try
        {
            return device.Properties.TryGetValue<byte[]>(PropertyKeys.PKEY_AudioEngine_DeviceFormat, out var f) && f.Length >= 16
                ? $"{BitConverter.ToInt32(f, 4)} Hz {BitConverter.ToUInt16(f, 2)} ch {BitConverter.ToUInt16(f, 14)}-bit"
                : "device format unknown";
        }
        catch (Exception e) when (e is COMException or InvalidCastException or NotImplementedException)
        {
            return "device format unknown";
        }
    }

    private void Close()
    {
        if (!_open)
            return;
        _open = false;
        Release();
        Log.Info($"Microphone released: {_deviceName}");
    }

    private void Release()
    {
        var (recorder, device) = (_recorder, _device);
        (_recorder, _device, _deviceId, FormatPath) = (null, null, null, null);
        try
        {
            recorder?.Dispose(); // stops and joins the capture thread, releases the IAudioClient
        }
        catch (Exception e)
        {
            Log.Warn($"Microphone: closing the stream failed: {e.Message}");
        }
        device?.Dispose();
    }

    private void Shutdown()
    {
        _started = false;
        Close();
        _notifications?.Dispose();
        _enumerator?.Dispose();
        (_notifications, _enumerator) = (null, null);
        _retry.Dispose();
        _rescan.Dispose();
    }

    private void SetState(MicState state)
    {
        if (state == _state)
            return;
        Volatile.Write(ref _state, state);
        Log.Info($"Microphone state: {state.Problem}{(state.Listening ? ", listening" : "")}, {state.DeviceName ?? "no device"}"
            + (state.Detail is { } d ? $": {d}" : ""));
        try
        {
            StateChanged?.Invoke(state);
        }
        catch (Exception e)
        {
            Log.Error("Microphone: a StateChanged handler failed", e);
        }
    }
}

/// <summary>What one attempt to open the microphone gave (Problem None = listening).</summary>
internal readonly record struct OpenResult(MicProblem Problem, string? DeviceName, string? Detail);
