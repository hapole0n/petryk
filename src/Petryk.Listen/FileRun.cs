using System.Text.Json;
using System.Text.Json.Serialization;
using Petryk.Speech;

namespace Petryk.Listen;

/// <summary>
/// Collects what the pipeline reports about one file: every detection, the events (words closer than 2 s are one), the times
/// at which the hare would raise and lower its finger, and with --scores the highest threshold each word passed. The clock of
/// the pipeline and of the finger rules is the position in the file.
/// </summary>
internal sealed class FileRun
{
    private const int Rate = SpeechPipeline.SampleRate;

    internal static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Cyrillic keywords stay readable
    };

    private readonly StreamClock _clock;
    private readonly FingerOptions _options;
    private readonly string _vosk;
    private readonly double _threshold;
    private readonly List<object> _detections = [], _events = [];
    private readonly List<double[]> _finger = [], _speech = [];
    private readonly SortedDictionary<DateTimeOffset, KwsCandidate> _scores = [];
    private FingerController _rules = null!;
    private long _position;

    public FileRun(SpeechPipeline pipeline, StreamClock clock, FingerOptions options, string vosk, double threshold)
    {
        (_clock, _options, _vosk, _threshold) = (clock, options, vosk, threshold);
        pipeline.Detected += d =>
        {
            _position = d.Position;
            AdvanceTo(d.Position);
            _detections.Add(new
            {
                src = d.Source == SpeechPipeline.KwsSource ? d.Source : $"{d.Source}:{_vosk}",
                kw = d.Keyword,
                t = Round((double)d.Position / Rate),
                end = d.EndSeconds is { } e ? Round(e) : (double?)null,
                score = d.Confidence is { } c ? Round(c) : (double?)null,
                thr = d.Source == SpeechPipeline.KwsSource ? _threshold : (double?)null,
                reported = d.Reported ? true : (bool?)null, // a partial result raised this word already: no event
            });
        };
        pipeline.WordDetected += e =>
        {
            _events.Add(new { t = Round((double)_position / Rate), src = e.Source, kw = e.Keyword });
            _rules.OnWord();
        };
        pipeline.SpeechChanged += speaking =>
        {
            AdvanceTo(pipeline.SamplesProcessed);
            _rules.OnSpeech(speaking);
            if (speaking)
                _speech.Add([Seconds(_clock.Now), -1]);
            else if (_speech.Count > 0)
                _speech[^1][1] = Seconds(_clock.Now);
        };
        pipeline.Telemetry += t =>
        {
            foreach (var c in t.RecentCandidates)
                _scores[c.Utc] = c;
        };
    }

    public int TotalDetections { get; private set; }
    public int TotalEvents { get; private set; }

    /// <summary>A new file: time 0 and fresh finger rules.</summary>
    public void Begin()
    {
        _detections.Clear();
        _events.Clear();
        _finger.Clear();
        _speech.Clear();
        _scores.Clear();
        _clock.Now = DateTimeOffset.UnixEpoch;
        _position = 0;
        _rules = new FingerController(_clock, () => _options);
        _rules.FingerChanged += on =>
        {
            if (on)
                _finger.Add([Seconds(_clock.Now), -1]);
            else
                _finger[^1][1] = Seconds(_clock.Now);
        };
    }

    /// <summary>Lets a finger that is still up run out after the end of the file.</summary>
    public void End(double duration)
    {
        AdvanceTo((long)(duration * Rate));
        if (_speech.Count > 0 && _speech[^1][1] < 0)
            _speech[^1][1] = Round(duration);
        AdvanceTo(_clock.Now + TimeSpan.FromHours(1));
        TotalDetections += _detections.Count;
        TotalEvents += _events.Count;
    }

    public void Print(TextWriter output, string file, double duration, Options options)
    {
        var scores = options.Scores
            ? _scores.Values.Select(c => new { t = Seconds(c.Utc), kw = c.Keyword, score = Round(c.HighestThresholdFired) }).ToList()
            : null;
        if (options.Json)
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                type = "file", file, dur = Round(duration), detections = _detections, events = _events, finger = _finger, speech = _speech, scores,
            }, Json));
            return;
        }
        output.WriteLine(FormattableString.Invariant($"{file} ({duration:0.00} s)"));
        foreach (var d in _detections)
            output.WriteLine($"  heard {JsonSerializer.Serialize(d, Json)}");
        foreach (var e in _events)
            output.WriteLine($"  event {JsonSerializer.Serialize(e, Json)}");
        foreach (var f in _finger)
            output.WriteLine(FormattableString.Invariant($"  finger up from {f[0]:0.00} to {f[1]:0.00} s"));
        foreach (var s in scores ?? [])
            output.WriteLine(FormattableString.Invariant($"  score {s.score:0.00} for {s.kw} at {s.t:0.00} s"));
        if (_detections.Count == 0)
            output.WriteLine("  nothing");
    }

    public void AdvanceTo(long position) => AdvanceTo(DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds((double)position / Rate));

    // Steps the clock through every deadline of the finger before the target, so the times show when it really came down.
    private void AdvanceTo(DateTimeOffset target)
    {
        while (_rules.Tick() is { } delay && _clock.Now + delay <= target)
            _clock.Now += delay;
        if (target > _clock.Now)
            _clock.Now = target;
    }

    private static double Seconds(DateTimeOffset t) => Round((t - DateTimeOffset.UnixEpoch).TotalSeconds);

    internal static double Round(double v) => Math.Round(v, 3);
}

/// <summary>The position in the file as wall clock and monotonic clock.</summary>
internal sealed class StreamClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
    public override long GetTimestamp() => Now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}
