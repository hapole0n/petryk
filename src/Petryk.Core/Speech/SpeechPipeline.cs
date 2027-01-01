using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Petryk.Infrastructure;
using SherpaOnnx;

namespace Petryk.Speech;

/// <param name="Source">kws | vosk-partial | vosk-final</param>
/// <param name="Keyword">The matched token only (e.g. PATRICK or петрику), never the surrounding speech.</param>
/// <param name="Confidence">Vosk's word confidence for vosk-final; null otherwise (the spotter gives no score).</param>
public sealed record WakeWordEvent(DateTimeOffset Utc, string Source, string Keyword, double? Confidence);

/// <summary>A keyword spotter hit in calibration: the highest of the thresholds (0.20/0.40/0.50 and the current one) that fired.</summary>
public sealed record KwsCandidate(DateTimeOffset Utc, string Keyword, double HighestThresholdFired);

/// <param name="LevelDbfs">RMS level of the last 100 ms.</param>
/// <param name="PeakDbfs">Peak of the last 100 ms.</param>
/// <param name="LivePartialText">What Vosk hears right now: for the screen only, never logged or stored.</param>
public sealed record SpeechTelemetry(double LevelDbfs, double PeakDbfs, bool Speech, IReadOnlyList<KwsCandidate> RecentCandidates, string? LivePartialText);

/// <summary>
/// The wake-word detector of docs/WAKE_WORD.md, with the benchmark's settings: on one 16 kHz stream in 20 ms blocks,
/// the sherpa-onnx keyword spotter takes every block, Silero VAD gives speech on/off, and the Vosk recognizer (full language
/// model) is fed only while the VAD hears speech, starting with the 0.5 s before it, flushed 0.3 s after it ends, partial
/// results every 100 ms. A word = a spotter hit or a Vosk word that matches <see cref="KeywordMatcher"/>; words closer than 2 s
/// are one event, and a final result does not repeat a word its partial results already reported. Without a Vosk model
/// (<see cref="SpeechModelPaths.NoVosk"/>) the spotter works alone. Runs on its own thread
/// (below normal priority); all events are raised there. The audio waits in a ring of about 10 s; nothing is written to
/// disk and no recognized text is logged.
/// </summary>
public sealed class SpeechPipeline : IDisposable
{
    public const int SampleRate = 16000;
    internal const string KwsSource = "kws", VoskPartialSource = "vosk-partial", VoskFinalSource = "vosk-final";
    internal const int Block = SampleRate / 50;      // 20 ms, the benchmark's chunk
    private const int PreRollBlocks = 25;            // 0.5 s fed to Vosk before the speech start
    private const int KwsReplayBlocks = 50;          // 1.0 s fed to fresh spotter streams at a speech start
    private const int Hangover = SampleRate * 3 / 10; // 0.3 s of VAD silence, then the utterance is flushed
    private const int PartialEvery = 5;              // a Vosk partial result every 100 ms of fed audio
    private const int WakeEvery = SampleRate / 10;   // the thread wakes for every 100 ms of audio
    // A Vosk recognizer keeps the parts of its lookahead graph it has expanded until it is freed: 24 min of TV speech grew
    // the process from 240 to 511 MB. A new recognizer at the first utterance end after 10 s of decoding kept it under
    // 315 MB for 27 % more CPU on that stream (after every utterance: 300 MB, +56 %; after 30 s: 335 MB, +15 %).
    private const long RecycleAfter = 10L * SampleRate; // samples a recognizer decodes before it is replaced
    private const int MaxCandidates = 10;
    private static readonly double[] CalibrationThresholds = [0.20, 0.40, 0.50];
    private readonly IReadOnlyList<double> _calibrationThresholds;

    private readonly TimeProvider _time;
    private readonly AudioRing _ring = new(10 * SampleRate);
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread? _thread;
    private readonly KeywordEngine _kws;
    private readonly VoiceActivityDetector _vad;
    private readonly nint _voskModel;
    private readonly short[] _shorts = new short[Block];
    private readonly short[] _preRoll = new short[PreRollBlocks * Block];
    private readonly float[] _replay = new float[Block];
    private readonly float[] _kwsRing = new float[KwsReplayBlocks * Block]; // the last blocks, replayed by RestartSpotters
    private int _kwsNext, _kwsCount;
    private readonly List<Spotter> _extra = [];
    private readonly List<KwsCandidate> _candidates = [];
    private Spotter _main;
    private nint _rec;
    private char[] _chars = new char[1024];

    // Settings changed from other threads, applied on the pipeline thread.
    private volatile int _wantSensitivity;
    private volatile bool _wantCalibration;
    private volatile bool _wantReset;
    private volatile bool _stopping;
    private int _sensitivity;
    private bool _calibrating;
    private long _pushedSinceWake; // producer only

    // Stream state (pipeline thread).
    private long _pos;              // samples processed
    private bool _speech;
    private bool _open;             // Vosk gate
    private int _quiet;             // samples of VAD silence while the gate is open
    private int _preStart, _preCount;
    private long _voskFed, _voskOffset; // samples the current recognizer got; stream position of its time 0
    private int _voskChunks, _partialHits;
    private MergeWindow _merge;
    private long _candidateAt = long.MinValue;
    private string? _livePartial;
    private double _sumSquares, _peak;
    private int _meterSamples, _meterBlocks;
    private int _errors, _handlerErrors, _voskErrors, _behind;
    private long _allocated;

    /// <summary>Loads the models (about 1-2 s, so construct it off the UI thread) and starts the thread. Throws when a model
    /// cannot be loaded.</summary>
    public SpeechPipeline(SpeechModelPaths models, int sensitivity, TimeProvider time) : this(models, sensitivity, time, startThread: true) { }

    /// <param name="startThread">False: nothing runs by itself; the caller drives <see cref="ProcessDirect"/> (petryk-listen, tests).</param>
    /// <param name="calibrationThresholds">Thresholds of the extra spotters while <see cref="Calibration"/> is on; a fine scale
    /// gives a score for every word.</param>
    internal SpeechPipeline(SpeechModelPaths models, int sensitivity, TimeProvider time, bool startThread,
        IReadOnlyList<double>? calibrationThresholds = null)
    {
        _calibrationThresholds = calibrationThresholds ?? CalibrationThresholds;
        var started = System.Diagnostics.Stopwatch.StartNew();
        _time = time;
        _sensitivity = _wantSensitivity = Math.Clamp(sensitivity, 1, 10);
        _kws = new KeywordEngine(models);
        try
        {
            _main = _kws.NewSpotter(ThresholdFor(_sensitivity));
            var c = new VadModelConfig();
            c.SileroVad.Model = models.VadModel;
            c.SileroVad.Threshold = 0.5f;
            c.SileroVad.MinSilenceDuration = 0.3f;
            c.SileroVad.MinSpeechDuration = 0.25f;
            c.SileroVad.MaxSpeechDuration = 8f;
            c.SileroVad.WindowSize = 512;
            c.SampleRate = SampleRate;
            c.NumThreads = 1;
            c.Provider = "cpu";
            c.Debug = 0;
            // Seconds of audio its segment buffer starts with (allocated and zeroed up front; 60 s held 3.8 MB). A longer
            // speech segment doubles it without data loss: 40 s in the benchmark's 24 min TV stream.
            _vad = new VoiceActivityDetector(c, 20);
            if (models.VoskModelDir is { } vosk)
            {
                VoskNative.vosk_set_log_level(-1);
                _voskModel = VoskNative.vosk_model_new(vosk);
                if (_voskModel == 0)
                    throw new InvalidOperationException($"Vosk could not load {vosk}");
            }
            BeginStream();
        }
        catch
        {
            DisposeEngines();
            throw;
        }
        Log.Info($"Speech pipeline ready in {started.Elapsed.TotalSeconds:0.0} s: KWS threshold {_main.Threshold:0.00} "
            + $"(sensitivity {_sensitivity}), Vosk {Path.GetFileName(models.VoskModelDir) ?? SpeechModelPaths.NoVosk}");
        if (startThread)
        {
            _thread = new Thread(Run) { Name = "Speech pipeline", IsBackground = true, Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }
    }

    /// <summary>A word; events closer than 2 s are merged into the first.</summary>
    public event Action<WakeWordEvent>? WordDetected;

    /// <summary>Silero VAD: speech started (true) or ended (false).</summary>
    public event Action<bool>? SpeechChanged;

    /// <summary>About 10 times a second while <see cref="Calibration"/> is on.</summary>
    public event Action<SpeechTelemetry>? Telemetry;

    /// <summary>Every detection before the 2 s merge, with the stream position (developer tool and tests).</summary>
    internal event Action<Detection>? Detected;

    /// <summary>Extra spotter streams at 0.20/0.40/0.50 and <see cref="Telemetry"/>, only while on (each stream costs about
    /// 0.5 % CPU; they share the loaded model).</summary>
    public bool Calibration
    {
        get => _wantCalibration;
        set { _wantCalibration = value; _wake.Set(); }
    }

    /// <summary>Samples processed so far; read it inside an event handler for the stream position of the event.</summary>
    internal long SamplesProcessed => Volatile.Read(ref _pos);

    /// <summary>Samples lost because the thread fell more than 10 s behind (pipeline thread).</summary>
    internal long Dropped => _ring.Dropped;

    /// <summary>Bytes the pipeline thread has allocated, updated at every wake-up (developer tool).</summary>
    internal long AllocatedBytes => Volatile.Read(ref _allocated);

    /// <summary>The KWS threshold for a sensitivity of 1..10 (docs/WAKE_WORD.md): 0.55 - 0.05 x s, 5 = 0.30.</summary>
    internal static double ThresholdFor(int sensitivity) => Math.Round(0.55 - 0.05 * Math.Clamp(sensitivity, 1, 10), 2);

    /// <summary>Capture thread: copies the samples (16 kHz mono, -1..1) into the ring; never blocks.</summary>
    public void Push(ReadOnlySpan<float> mono16k)
    {
        if (_stopping)
            return;
        _ring.Write(mono16k);
        _pushedSinceWake += mono16k.Length;
        if (_pushedSinceWake >= WakeEvery)
        {
            _pushedSinceWake = 0;
            _wake.Set();
        }
    }

    /// <summary>1..10; the pipeline thread starts a spotter stream with the new threshold (no model load).</summary>
    public void SetSensitivity(int sensitivity)
    {
        _wantSensitivity = Math.Clamp(sensitivity, 1, 10);
        _wake.Set();
    }

    /// <summary>
    /// The audio stopped (display off, device lost, access denied): at once, the pipeline thread processes what is still in
    /// the ring, then ends the speech (<see cref="SpeechChanged"/> false), flushes Vosk and starts fresh VAD and spotter
    /// streams, so the next audio is not joined onto the old.
    /// </summary>
    public void Reset()
    {
        _wantReset = true;
        _wake.Set();
    }

    public void Dispose()
    {
        if (_stopping)
            return;
        _stopping = true;
        if (_thread is null)
        {
            DisposeEngines();
            return;
        }
        _wake.Set(); // the event is never disposed: Push may still be running on the capture thread
        if (Thread.CurrentThread != _thread && !_thread.Join(TimeSpan.FromSeconds(5)))
            Log.Warn("Speech pipeline thread did not stop within 5 s");
    }

    private void Run()
    {
        var block = new float[Block];
        long dropped = 0;
        try
        {
            while (!_stopping)
            {
                _wake.WaitOne();
                try
                {
                    ApplyChanges();
                }
                catch (Exception e) // the old spotters stay; tried again at the next wake
                {
                    Fault(e);
                }
                while (!_stopping && _ring.TryRead(block))
                {
                    try
                    {
                        ProcessBlock(block, Block);
                    }
                    catch (Exception e) // only this block is lost, never the rest of the ring
                    {
                        Fault(e);
                    }
                }
                if (_wantReset)
                {
                    _wantReset = false;
                    try
                    {
                        ResetStream();
                    }
                    catch (Exception e)
                    {
                        Fault(e);
                    }
                }
                if (_ring.Dropped != dropped)
                {
                    if (Log.Sample(ref _behind))
                        Log.Warn($"Speech pipeline fell behind: {(_ring.Dropped - dropped) * 1000 / SampleRate} ms of audio dropped");
                    dropped = _ring.Dropped;
                }
                Volatile.Write(ref _allocated, GC.GetAllocatedBytesForCurrentThread());
            }
        }
        finally
        {
            DisposeEngines();
        }
    }

    private void Fault(Exception e)
    {
        if (Log.Sample(ref _errors))
            Log.Error("Speech pipeline error", e);
    }

    // New thresholds are new streams on the one loaded model: no model load, no extra copy in memory, no pause in the audio.
    private void ApplyChanges()
    {
        var sensitivity = _wantSensitivity;
        if (sensitivity != _sensitivity)
        {
            var main = _kws.NewSpotter(ThresholdFor(sensitivity)); // the old one stays if this throws
            _main.Dispose();
            (_main, _sensitivity) = (main, sensitivity);
            Log.Info($"KWS threshold {_main.Threshold:0.00} (sensitivity {_sensitivity})");
        }
        var calibrating = _wantCalibration;
        if (calibrating == _calibrating)
            return;
        foreach (var s in _extra)
            s.Dispose();
        _extra.Clear();
        _candidates.Clear();
        (_sumSquares, _peak, _meterSamples, _meterBlocks, _livePartial) = (0, 0, 0, 0, null);
        if (calibrating)
            foreach (var threshold in _calibrationThresholds)
                _extra.Add(_kws.NewSpotter(threshold));
        _calibrating = calibrating;
    }

    /// <summary>Developer tool: processes one block (or the shorter last piece of a file) on the caller's thread.</summary>
    internal void ProcessDirect(float[] block, int length) => ProcessBlock(block, length);

    private void ProcessBlock(float[] block, int n)
    {
        var input = n == block.Length ? block : block[..n]; // only the last piece of a file is shorter
        Volatile.Write(ref _pos, _pos + n);
        _vad.AcceptWaveform(input);
        while (!_vad.IsEmpty())
            _vad.Pop(); // the segments are not needed, only the speech flag
        var speech = _vad.IsSpeechDetected();
        if (speech != _speech)
        {
            _speech = speech;
            Raise(SpeechChanged, speech);
        }

        for (var i = 0; i < n; i++)
            _shorts[i] = (short)Math.Clamp(MathF.Round(input[i] * 32768f), short.MinValue, short.MaxValue);
        if (!_open && speech)
            RestartSpotters();
        Spot(input);
        if (n == Block)
        {
            Array.Copy(input, 0, _kwsRing, _kwsNext * Block, Block);
            _kwsNext = (_kwsNext + 1) % KwsReplayBlocks;
            _kwsCount = Math.Min(_kwsCount + 1, KwsReplayBlocks);
        }
        Gate(speech, n);

        if (_calibrating)
            Meter(input);
    }

    private void Spot(float[] input)
    {
        if (_main.Feed(input) is { } keyword)
        {
            Candidate(_main.Threshold, keyword);
            Detect(KwsSource, keyword, _pos, null, null);
        }
        foreach (var s in _extra)
            if (s.Feed(input) is { } k)
                Candidate(s.Threshold, k);
    }

    /// <summary>At each speech start after silence: fresh spotter streams, fed the last 1.0 s (the current block follows).
    /// A stream that ran through seconds of silence or noise misses words a fresh one finds; a fresh one needs more lead-in
    /// than the VAD's 0.5 s pre-roll gives (docs/WAKE_WORD.md).</summary>
    private void RestartSpotters()
    {
        _main.NewStream();
        foreach (var s in _extra)
            s.NewStream();
        for (var i = 0; i < _kwsCount; i++)
        {
            Array.Copy(_kwsRing, (_kwsNext - _kwsCount + i + KwsReplayBlocks) % KwsReplayBlocks * Block, _replay, 0, Block);
            Spot(_replay);
        }
    }

    /// <summary>The benchmark's VoskGate: Vosk hears the speech plus 0.5 s before it; 0.3 s after the VAD says silence the
    /// utterance is flushed.</summary>
    private void Gate(bool speech, int n)
    {
        if (!_open && speech)
        {
            _open = true;
            _quiet = 0;
            _voskOffset = _pos - n - _preCount * Block - _voskFed; // stream position of the recognizer's time 0
            for (var i = 0; i < _preCount; i++)
                if (!VoskFeed(_preRoll.AsSpan((_preStart + i) % PreRollBlocks * Block, Block)))
                    return;
            _preCount = 0;
        }
        if (_open)
        {
            if (!VoskFeed(_shorts.AsSpan(0, n)))
                return;
            _quiet = speech ? 0 : _quiet + n;
            if (_quiet >= Hangover)
            {
                // final_result, not result: keeping the speaker adaptation helped one speaker on separate clips but lost
                // 1.6 points with changing voices on a continuous stream and nothing on the recorded calls (docs/WAKE_WORD.md)
                FinalResult();
                _open = false;
                Recycle();
            }
            return;
        }
        if (n != Block)
            return; // the short last piece of a file is never needed as pre-roll
        if (_preCount == PreRollBlocks)
            _preStart = (_preStart + 1) % PreRollBlocks;
        else
            _preCount++;
        _shorts.CopyTo(_preRoll, (_preStart + _preCount - 1) % PreRollBlocks * Block);
    }

    /// <summary>False when Vosk failed to decode: the gate is closed and a new recognizer waits for the next speech.</summary>
    private bool VoskFeed(ReadOnlySpan<short> samples)
    {
        if (_voskModel == 0)
            return true; // the gate still opens and closes: a new speech restarts the spotters
        _voskFed += samples.Length;
        var partial = ++_voskChunks % PartialEvery == 0;
        var r = VoskNative.vosk_recognizer_accept_waveform_s(_rec, samples, samples.Length);
        if (r < 0)
        {
            // A recognizer that failed once fails on every later block: drop this utterance and start a new one.
            if (Log.Sample(ref _voskErrors))
                Log.Warn($"Vosk failed to decode (error {_voskErrors}); starting a new recognizer");
            (_open, _quiet, _preCount, _partialHits) = (false, 0, 0, 0);
            NewRecognizer();
            _voskFed = 0; // the next gate opening sets the new recognizer's time 0
            return false;
        }
        if (r > 0)
        {
            Final(VoskNative.vosk_recognizer_result(_rec));
            Recycle(); // Vosk found the end of an utterance inside a long stretch of speech
        }
        else if (partial)
            Partial(VoskNative.vosk_recognizer_partial_result(_rec));
        return true;
    }

    /// <summary>At an utterance end: a new recognizer once this one has decoded <see cref="RecycleAfter"/>; the next sample
    /// fed is its time 0.</summary>
    private void Recycle()
    {
        if (_voskFed < RecycleAfter)
            return;
        NewRecognizer();
        _voskOffset += _voskFed;
        _voskFed = 0;
    }

    /// <summary>Creates the new recognizer before freeing the old one: if Vosk fails, the old one stays (never a null handle).</summary>
    private void NewRecognizer()
    {
        var rec = VoskNative.vosk_recognizer_new(_voskModel, SampleRate);
        if (rec == 0)
            throw new InvalidOperationException("Vosk could not create a recognizer");
        VoskNative.vosk_recognizer_set_words(rec, 1); // word list with times and confidences in final results
        if (_rec != 0)
            VoskNative.vosk_recognizer_free(_rec);
        _rec = rec;
    }

    // Partial results arrive long before the utterance-final one; report each occurrence of the name once per utterance.
    private void Partial(nint json)
    {
        var reader = new Utf8JsonReader(Utf8(json));
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("partial"u8) || !reader.Read())
                continue;
            var text = CopyString(ref reader);
            if (_calibrating)
                _livePartial = text.ToString();
            var count = KeywordMatcher.Count(text);
            for (var i = _partialHits; i < count; i++)
                Detect(VoskPartialSource, KeywordMatcher.Nth(text, i)!, _pos, null, null);
            _partialHits = Math.Max(_partialHits, count);
            return;
        }
    }

    private void FinalResult()
    {
        if (_voskModel != 0)
            Final(VoskNative.vosk_recognizer_final_result(_rec));
    }

    // {"result": [{"conf": .., "end": .., "start": .., "word": ".."}, ...], "text": ".."}
    // The first matches were already raised by the partial results of this utterance: they are only Detected, flagged, and
    // raise no second event (a final result can come more than 2 s after its partial one).
    private void Final(nint json)
    {
        var reported = _partialHits;
        _partialHits = 0;
        var reader = new Utf8JsonReader(Utf8(json));
        double? conf = null, end = null;
        string? keyword = null;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    (conf, end, keyword) = (null, null, null);
                    break;
                case JsonTokenType.EndObject when keyword is not null:
                    Detect(VoskFinalSource, keyword, _pos, conf, end + (double)_voskOffset / SampleRate, reported-- > 0);
                    keyword = null;
                    break;
                case JsonTokenType.PropertyName when reader.ValueTextEquals("word"u8) && reader.Read():
                    keyword = KeywordMatcher.Nth(CopyString(ref reader), 0);
                    break;
                case JsonTokenType.PropertyName when reader.ValueTextEquals("conf"u8) && reader.Read():
                    conf = reader.GetDouble();
                    break;
                case JsonTokenType.PropertyName when reader.ValueTextEquals("end"u8) && reader.Read():
                    end = reader.GetDouble();
                    break;
                case JsonTokenType.PropertyName when _calibrating && reader.ValueTextEquals("text"u8) && reader.Read():
                    _livePartial = reader.GetString();
                    break;
            }
        }
    }

    private static unsafe ReadOnlySpan<byte> Utf8(nint json) =>
        json == 0 ? default : MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)json);

    private ReadOnlySpan<char> CopyString(ref Utf8JsonReader reader)
    {
        var max = reader.HasValueSequence ? (int)reader.ValueSequence.Length : reader.ValueSpan.Length; // UTF-8 bytes >= chars
        if (_chars.Length < max)
            _chars = new char[Math.Max(max, 2 * _chars.Length)];
        return _chars.AsSpan(0, reader.CopyString(_chars));
    }

    private void Detect(string source, string keyword, long position, double? confidence, double? endSeconds, bool reported = false)
    {
        Raise(Detected, new Detection(source, keyword, position, confidence, endSeconds, reported));
        if (!reported && _merge.IsNew(position))
            Raise(WordDetected, new WakeWordEvent(_time.GetUtcNow(), source, keyword, confidence));
    }

    // Spotters at different thresholds fire on the same word within a decode step or two: one candidate per second.
    private void Candidate(double threshold, string keyword)
    {
        if (!_calibrating)
            return;
        if (_candidates.Count > 0 && _pos - _candidateAt <= SampleRate)
        {
            var last = _candidates[^1];
            if (threshold > last.HighestThresholdFired)
                _candidates[^1] = last with { HighestThresholdFired = threshold };
            return;
        }
        _candidateAt = _pos;
        _candidates.Add(new KwsCandidate(_time.GetUtcNow(), keyword, threshold));
        if (_candidates.Count > MaxCandidates)
            _candidates.RemoveAt(0);
    }

    private void Meter(float[] input)
    {
        foreach (var x in input)
        {
            _sumSquares += x * x;
            _peak = Math.Max(_peak, Math.Abs(x));
        }
        _meterSamples += input.Length;
        if (++_meterBlocks < 5)
            return;
        static double Dbfs(double v) => v > 1e-5 ? 20 * Math.Log10(v) : -100;
        Raise(Telemetry, new SpeechTelemetry(Dbfs(Math.Sqrt(_sumSquares / _meterSamples)), Dbfs(_peak), _speech,
            _candidates.ToArray(), _livePartial));
        (_sumSquares, _peak, _meterSamples, _meterBlocks) = (0, 0, 0, 0);
    }

    private void Raise<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
            return;
        try
        {
            handler(arg);
        }
        catch (Exception e)
        {
            if (Log.Sample(ref _handlerErrors))
                Log.Error("Speech event handler failed", e);
        }
    }

    /// <summary><see cref="Reset"/> on the pipeline thread. The words of the cut utterance still count; the stream position
    /// goes on, but the merge window starts again (the gap in the audio is not in the position).</summary>
    private void ResetStream()
    {
        if (_open)
        {
            FinalResult();
            _open = false;
            Recycle();
        }
        (_quiet, _preStart, _preCount, _kwsCount) = (0, 0, 0, 0);
        _merge = default;
        _vad.Reset();
        _main.NewStream();
        foreach (var s in _extra)
            s.NewStream();
        if (_speech)
        {
            _speech = false;
            Raise(SpeechChanged, false);
        }
    }

    /// <summary>A fresh stream (developer tool: one per file, like the benchmark): new spotter streams and recognizer,
    /// VAD and gate reset, position 0.</summary>
    internal void BeginStream()
    {
        ApplyChanges(); // without the thread nobody else does it: --scores of petryk-listen had no extra spotters
        _main.NewStream();
        foreach (var s in _extra)
            s.NewStream();
        _vad.Reset();
        if (_voskModel != 0)
            NewRecognizer();
        (_pos, _speech, _open, _quiet, _preStart, _preCount) = (0, false, false, 0, 0, 0);
        (_voskFed, _voskOffset, _voskChunks, _partialHits) = (0, 0, 0, 0);
        _merge = default;
    }

    /// <summary>Developer tool, end of a file as in the benchmark: Vosk's final result, then 0.5 s of silence through the
    /// spotter to push its last frames out, and the VAD flushed.</summary>
    internal void EndStream()
    {
        FinalResult();
        var tail = new float[SampleRate / 2];
        if (_main.Finish(tail) is { } keyword)
            Detect(KwsSource, keyword, _pos + tail.Length, null, null);
        _vad.Flush();
        while (!_vad.IsEmpty())
            _vad.Pop();
    }

    private void DisposeEngines()
    {
        _main?.Dispose();
        foreach (var s in _extra)
            s.Dispose();
        _kws.Dispose(); // after its streams
        _vad?.Dispose();
        if (_rec != 0)
            VoskNative.vosk_recognizer_free(_rec);
        if (_voskModel != 0)
            VoskNative.vosk_model_free(_voskModel);
        _rec = 0;
    }
}

/// <summary>One detection before the merge. Position = stream samples when it was reported; EndSeconds = Vosk's word end;
/// Reported = a final result's word that a partial result already raised (no event of its own).</summary>
internal readonly record struct Detection(string Source, string Keyword, long Position, double? Confidence, double? EndSeconds, bool Reported);

/// <summary>Events closer than 2 s chain into one, like bench_eval.py's merge: a gap of more than 2 s starts a new event.</summary>
internal struct MergeWindow
{
    private long _last;
    private bool _any;

    public bool IsNew(long position)
    {
        var fresh = !_any || position - _last > 2 * SpeechPipeline.SampleRate;
        (_any, _last) = (true, position);
        return fresh;
    }
}

/// <summary>
/// The sherpa-onnx keyword spotter: one copy of the model and its onnxruntime session for every <see cref="Spotter"/>. Its own
/// keyword list is empty (<see cref="SpeechModelPaths.NoKeywordsFile"/>); each stream brings the benchmark's keyword lines
/// with its own threshold. A list of the spotter's own would be appended after the stream's, and where token paths repeat
/// the last one sets the threshold, so every stream would fall back to the spotter's threshold.
/// </summary>
internal sealed class KeywordEngine : IDisposable
{
    private static readonly FieldInfo? HandleField = typeof(KeywordSpotter).GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic);
    private readonly string[] _keywords;

    public KeywordEngine(SpeechModelPaths models)
    {
        _keywords = [.. File.ReadAllLines(models.KeywordsFile).Select(l => l.Trim()).Where(l => l.Length > 0)];
        var c = new KeywordSpotterConfig();
        c.FeatConfig.SampleRate = SpeechPipeline.SampleRate;
        c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Transducer.Encoder = models.KwsFile("encoder");
        c.ModelConfig.Transducer.Decoder = models.KwsFile("decoder");
        c.ModelConfig.Transducer.Joiner = models.KwsFile("joiner");
        c.ModelConfig.Tokens = Path.Combine(models.KwsDir, "tokens.txt");
        c.ModelConfig.Provider = "cpu";
        c.ModelConfig.NumThreads = 1; // 2 threads spin-wait between chunks: 13x the CPU (ENGINES.md)
        c.ModelConfig.Debug = 0;
        c.MaxActivePaths = 5; // room in the beam for the boosted spellings (docs/WAKE_WORD.md)
        c.NumTrailingBlanks = 1;
        c.KeywordsScore = 1.0f;
        c.KeywordsThreshold = 0.5f; // never used: every stream keyword carries its own #threshold
        c.KeywordsFile = models.NoKeywordsFile; // must exist (else sherpa-onnx ends the process) and be empty
        Spotter = new KeywordSpotter(c);
        if (HandleField?.GetValue(Spotter) is HandleRef h)
        {
            if (h.Handle == 0) // a refused config gives a null spotter: a stream on it would crash the process
                throw new InvalidOperationException("sherpa-onnx could not create the keyword spotter");
            Native = h.Handle;
        }
    }

    public KeywordSpotter Spotter { get; }

    /// <summary>The native spotter for the allocation-free result check; 0 = use the wrapper's GetResult.</summary>
    public nint Native { get; }

    public Spotter NewSpotter(double threshold) => new(this, threshold);

    /// <summary>The keyword lines with <paramref name="threshold"/> on each, '/' between them (CreateStream's format; passed as UTF-8).</summary>
    public string KeywordsAt(double threshold) => string.Join('/', _keywords.Select(k => FormattableString.Invariant($"{k} #{threshold:0.00}")));

    public void Dispose() => Spotter.Dispose();
}

/// <summary>One stream of the <see cref="KeywordEngine"/> at one threshold (the benchmark's Kws, one pass).</summary>
internal sealed class Spotter : IDisposable
{
    private readonly KeywordSpotter _kws;
    private readonly nint _native;
    private readonly string _keywords;
    private OnlineStream _stream;

    public Spotter(KeywordEngine engine, double threshold)
    {
        (_kws, _native, Threshold) = (engine.Spotter, engine.Native, threshold);
        _keywords = engine.KeywordsAt(threshold);
        _stream = Create();
    }

    public double Threshold { get; }

    public void NewStream()
    {
        var stream = Create();
        _stream.Dispose();
        _stream = stream;
    }

    private OnlineStream Create()
    {
        var stream = _kws.CreateStream(_keywords);
        return stream.Handle != 0 ? stream : throw new InvalidOperationException("The keyword spotter refused the keyword list");
    }

    /// <summary>Feeds the samples and decodes what is ready; the first keyword that fired, or null.</summary>
    public string? Feed(float[] samples)
    {
        _stream.AcceptWaveform(SpeechPipeline.SampleRate, samples);
        return Decode();
    }

    /// <summary>The last samples of a stream (end of a file).</summary>
    public string? Finish(float[] tail)
    {
        _stream.AcceptWaveform(SpeechPipeline.SampleRate, tail);
        _stream.InputFinished();
        return Decode();
    }

    private string? Decode()
    {
        string? first = null;
        while (_kws.IsReady(_stream))
        {
            _kws.Decode(_stream);
            if (Keyword() is not { } keyword)
                continue;
            _kws.Reset(_stream); // required right after every detection
            first ??= keyword;
        }
        return first;
    }

    private string? Keyword()
    {
        if (_native == 0)
            return _kws.GetResult(_stream).Keyword is { Length: > 0 } k ? k : null;
        var result = SherpaNative.SherpaOnnxGetKeywordResult(_native, _stream.Handle);
        try
        {
            var keyword = result == 0 ? 0 : Marshal.ReadIntPtr(result); // SherpaOnnxKeywordResult.keyword
            return keyword == 0 || Marshal.ReadByte(keyword) == 0 ? null : Marshal.PtrToStringUTF8(keyword);
        }
        finally
        {
            if (result != 0)
                SherpaNative.SherpaOnnxDestroyKeywordResult(result);
        }
    }

    public void Dispose() => _stream.Dispose(); // the engine is shared: the pipeline frees it after its streams
}
