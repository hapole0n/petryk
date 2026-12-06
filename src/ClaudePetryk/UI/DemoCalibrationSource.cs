using ClaudePetryk.Audio;
using ClaudePetryk.Speech;

namespace ClaudePetryk.UI;

/// <summary>
/// Fake <see cref="ICalibrationSource"/> for --dev-ui and --demo: a 4 s loop of 1.6 s "speech" and silence, with a candidate or
/// an event near the end of each utterance, telemetry at 10 Hz on a timer thread (like the real pipeline), only between
/// <see cref="BeginCalibration"/> and <see cref="EndCalibration"/>, and only while <paramref name="mic"/> is listening.
/// Nothing here touches a microphone.
/// </summary>
public sealed class DemoCalibrationSource(MicState mic, int sensitivity = 5) : ICalibrationSource, IDisposable
{
    private const int Period = 40, SpeechTicks = 16; // ticks of 100 ms
    // What the fake "room" says in each of the 4 utterances of the loop: early and late partial text.
    private static readonly string[][] Partials =
        [["hey", "hey patrick, look"], ["петрику", "петрику йди сюди"], ["kot", "kot patrzy w okno"], ["patryku", "patryku chodź tutaj"]];

    private readonly Lock _gate = new();
    private readonly Random _random = new(7);
    private readonly List<KwsCandidate> _recent = [];
    private Timer? _timer;
    private int _tick;

    public MicState Mic { get; } = mic;
    public int Sensitivity { get; private set; } = Math.Clamp(sensitivity, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);

    public event Action<SpeechTelemetry>? Telemetry;
    public event Action<WakeWordEvent>? WordDetected;

    /// <summary>Never raised: the fake microphone keeps its state.</summary>
    public event Action<MicState>? MicChanged { add { } remove { } }

    public void SetSensitivity(int s) => Sensitivity = Math.Clamp(s, KwsThreshold.MinSensitivity, KwsThreshold.MaxSensitivity);

    public void BeginCalibration()
    {
        lock (_gate)
        {
            if (_timer is not null)
                return;
            // A short made-up history, so the list is not empty at first: two look-alikes, then two events (first tick).
            var now = DateTimeOffset.UtcNow;
            _recent.Clear();
            _recent.Add(new KwsCandidate(now.AddSeconds(-50), "PATRICK", 0.2));
            _recent.Add(new KwsCandidate(now.AddSeconds(-42), "PETRIK", 0.2));
            _tick = 0;
            _timer = new Timer(_ => Step(), null, 0, 100);
        }
    }

    public void EndCalibration()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    public void Dispose() => EndCalibration();

    private void Step()
    {
        SpeechTelemetry telemetry;
        WakeWordEvent[] words = [];
        lock (_gate)
        {
            if (_timer is null || Mic.Problem != MicProblem.None || !Mic.Listening)
                return; // no audio, no telemetry
            var (cycle, t) = (_tick / Period, _tick % Period);
            var now = DateTimeOffset.UtcNow;
            if (_tick++ == 0)
                words = [new(now.AddSeconds(-30), "kws", "PATRYK", null), new(now.AddSeconds(-9), "vosk-final", "петрику", 0.93)];
            var speech = t < SpeechTicks;
            // Speech swings around -32 dBFS (a call from about 2 m); the room sits near -55 dBFS.
            var level = speech ? -32 + 9 * Math.Sin(t * 1.3) + _random.NextDouble() * 4 : -56 + _random.NextDouble() * 5;
            if (t == SpeechTicks - 3)
            {
                switch (cycle % 4)
                {
                    case 0: words = [new(now, "kws", "PATRICK", null)]; break;
                    case 1: words = [new(now, "vosk-partial", "петрику", null)]; break;
                    case 2: _recent.Add(new KwsCandidate(now, "PATRYK", 0.2)); break; // "kot patrzy": a look-alike below the threshold
                    default: words = [new(now, "vosk-final", "patryku", 0.88)]; break;
                }
                if (_recent.Count > 5)
                    _recent.RemoveAt(0);
            }
            var partial = speech && t > 3 ? Partials[cycle % 4][t > 9 ? 1 : 0] : null;
            telemetry = new SpeechTelemetry(level, level + 4 + _random.NextDouble() * 4, speech, _recent.ToArray(), partial);
        }
        Telemetry?.Invoke(telemetry);
        foreach (var w in words)
            WordDetected?.Invoke(w);
    }
}
