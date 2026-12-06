using System.Globalization;
using ClaudePetryk.Audio;
using ClaudePetryk.Speech;

namespace ClaudePetryk.UI;

/// <summary>What the microphone test window (<see cref="MicTestWindow"/>) listens to. Events may arrive on any thread.</summary>
public interface ICalibrationSource
{
    MicState Mic { get; }

    /// <summary>1..10; the KWS threshold is <see cref="KwsThreshold.For"/>.</summary>
    int Sensitivity { get; }

    /// <summary>Applies and persists to settings.json.</summary>
    void SetSensitivity(int s);

    event Action<SpeechTelemetry>? Telemetry;
    event Action<WakeWordEvent>? WordDetected;
    event Action<MicState>? MicChanged;

    /// <summary>Extra spotters and telemetry on (the window opened).</summary>
    void BeginCalibration();

    /// <summary>Back to the normal detectors only (the window closed).</summary>
    void EndCalibration();
}

/// <summary>The keyword sensitivity setting, 1..10, and the KWS threshold it sets (docs/KWS_BENCHMARK.md §4.3).</summary>
public static class KwsThreshold
{
    public const int MinSensitivity = 1, MaxSensitivity = 10;

    /// <summary>0.55 - 0.05 × sensitivity: 1 → 0.50, 5 → 0.30, 10 → 0.05 (out-of-range values are clamped).</summary>
    public static double For(int sensitivity) => (double)(0.55m - 0.05m * Math.Clamp(sensitivity, MinSensitivity, MaxSensitivity));

    /// <summary>"5 · threshold 0.30"</summary>
    public static string Describe(int sensitivity) =>
        $"{Math.Clamp(sensitivity, MinSensitivity, MaxSensitivity)} · threshold {For(sensitivity).ToString("0.00", CultureInfo.InvariantCulture)}";
}

/// <summary>The input level meter's scale: -60..0 dBFS; its middle, -30 dBFS, is a good speech level at 2 m.</summary>
public static class LevelMeter
{
    public const double MinDb = -60;

    /// <summary>Position on the meter, 0..1; silence (-∞) and NaN give 0.</summary>
    public static double Fraction(double dbfs) => double.IsNaN(dbfs) ? 0 : Math.Clamp((dbfs - MinDb) / -MinDb, 0, 1);

    /// <summary>"-34 dBFS", "below -60 dBFS", or "—" when unknown.</summary>
    public static string Text(double dbfs) =>
        double.IsNaN(dbfs) ? "—" : dbfs < MinDb ? "below -60 dBFS" : ((int)Math.Round(Math.Min(dbfs, 0))).ToString(CultureInfo.InvariantCulture) + " dBFS";
}

/// <summary>Peak hold for the level meter: a new high moves the mark at once, a lower peak only after <c>hold</c>.</summary>
public sealed class PeakHold(TimeSpan hold)
{
    private double _db = double.NegativeInfinity;
    private TimeSpan _at;

    public double Update(double peakDbfs, TimeSpan now)
    {
        if (double.IsNaN(peakDbfs))
            peakDbfs = double.NegativeInfinity;
        if (peakDbfs >= _db || now - _at > hold)
            (_db, _at) = (peakDbfs, now);
        return _db;
    }
}

/// <summary>
/// At most one UI update per <c>interval</c>, however fast events come. Any thread calls <see cref="Request"/>; the update
/// it asks for calls <see cref="Ran"/> on the UI thread before it reads the shared state, so nothing that arrives during the
/// update is lost.
/// </summary>
public sealed class UiThrottle(TimeSpan interval)
{
    private readonly Lock _gate = new();
    private bool _scheduled;
    private TimeSpan _lastRun = -interval;

    /// <summary>Delay after which to run the update, or null when one is already scheduled.</summary>
    public TimeSpan? Request(TimeSpan now)
    {
        lock (_gate)
        {
            if (_scheduled)
                return null;
            _scheduled = true;
            var wait = _lastRun + interval - now;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }
    }

    public void Ran(TimeSpan now)
    {
        lock (_gate)
            (_scheduled, _lastRun) = (false, now);
    }
}

/// <summary>One row of the microphone test's list. <paramref name="IsEvent"/>: it raised the finger (else it stayed below the threshold).</summary>
public sealed record CalibrationRow(string Time, string Source, string Keyword, string Score, string Result, bool IsEvent);

/// <summary>
/// The microphone test's list, newest first and capped at <see cref="MaxRows"/>, plus the session's event count. Events
/// (<see cref="WakeWordEvent"/>) get a row each; KWS candidates only when they stayed below the threshold, because the ones
/// above it come as events too. UI thread only. Only the matched keyword is shown, never other recognized words.
/// </summary>
public sealed class CalibrationFeed(TimeZoneInfo timeZone)
{
    public const int MaxRows = 50;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private KwsCandidate? _last;     // the newest candidate seen: a higher spotter may still fire on the same word
    private CalibrationRow? _lastRow; // its row, while it is below the threshold

    public int Events { get; private set; }

    public void AddEvent(IList<CalibrationRow> rows, WakeWordEvent e)
    {
        Events++;
        Add(rows, new CalibrationRow(Time(e.Utc), e.Source, e.Keyword, e.Confidence is { } c ? c.ToString("0.00", Inv) : "—", "event", true));
    }

    /// <summary>
    /// Every telemetry update repeats the recent candidates, so only those newer than the last one seen count, and the last
    /// one again when its highest threshold rose (the spotters fire a decode step apart): its row then shows the new value, or
    /// goes when it reached the threshold, because the word came as an event. <paramref name="threshold"/>: the main
    /// spotter's, see <see cref="KwsThreshold.For"/>.
    /// </summary>
    public void AddCandidates(IList<CalibrationRow> rows, IReadOnlyList<KwsCandidate> candidates, double threshold)
    {
        foreach (var c in candidates.OrderBy(c => c.Utc))
        {
            if (_last is { } last && (c.Utc < last.Utc || (c.Utc == last.Utc && c.HighestThresholdFired <= last.HighestThresholdFired)))
                continue;
            var row = c.HighestThresholdFired < threshold - 0.001 // thresholds are multiples of 0.05: absorbs float noise
                ? new CalibrationRow(Time(c.Utc), "kws", c.Keyword, "≥ " + c.HighestThresholdFired.ToString("0.00", Inv), "below threshold", false)
                : null;
            var at = _last?.Utc == c.Utc && _lastRow is not null ? IndexOf(rows, _lastRow) : -1;
            if (at >= 0 && row is not null)
                rows[at] = row;
            else if (at >= 0)
                rows.RemoveAt(at);
            else if (row is not null && _last?.Utc != c.Utc)
                Add(rows, row);
            (_last, _lastRow) = (c, row);
        }
    }

    private static int IndexOf(IList<CalibrationRow> rows, CalibrationRow row)
    {
        for (var i = 0; i < rows.Count; i++)
            if (ReferenceEquals(rows[i], row))
                return i;
        return -1;
    }

    /// <summary>Inserts at the top and drops the oldest rows beyond <see cref="MaxRows"/>.</summary>
    public static void Add(IList<CalibrationRow> rows, CalibrationRow row)
    {
        rows.Insert(0, row);
        while (rows.Count > MaxRows)
            rows.RemoveAt(rows.Count - 1);
    }

    private string Time(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, timeZone).ToString("HH:mm:ss", Inv);
}
