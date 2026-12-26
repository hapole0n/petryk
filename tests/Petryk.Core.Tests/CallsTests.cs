using System.Text.Json;
using Petryk.Audio;
using Petryk.Speech;

namespace Petryk.Tests;

/// <summary>
/// The detector on spoken sentences: tests/data/calls.wav, three synthetic voices. Two sentences call the hare, one is ordinary and
/// one begins like the name ("Patrzę"), which is known to fool the spotter at times (docs/WAKE_WORD.md), so nothing is asked of it.
/// Needs the models of tools/get-models.sh (the CI downloads them); without them these tests are skipped.
/// </summary>
public class CallsTests
{
    private sealed record Line(double Start, double End, string Voice, string Text, bool Call, bool Similar);

    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "data");
    private static readonly Line[] Lines =
        JsonSerializer.Deserialize<Line[]>(File.ReadAllText(Path.Combine(Folder, "calls.json")), JsonSerializerOptions.Web)!;

    private static SpeechModelPaths Models() => SpeechModelPaths.Locate(ModelsFactAttribute.Settings, out _)!;

    private static void Play(SpeechPipeline pipeline, ManualClock clock)
    {
        using var wav = new WavFile(Path.Combine(Folder, "calls.wav"));
        pipeline.BeginStream();
        var block = new float[SpeechPipeline.Block];
        for (int n; (n = wav.Read(block)) > 0;)
        {
            clock.Now += TimeSpan.FromSeconds((double)n / SpeechPipeline.SampleRate);
            pipeline.ProcessDirect(block, n);
        }
    }

    [ModelsFact]
    public void Hears_both_calls_once_and_nothing_in_the_ordinary_sentence()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        using var pipeline = new SpeechPipeline(Models(), 5, clock, startThread: false);
        var heard = new List<double>();
        pipeline.WordDetected += _ => heard.Add((clock.Now - DateTimeOffset.UnixEpoch).TotalSeconds);
        Play(pipeline, clock);

        Assert.Equal((2, 1, 1), (Lines.Count(l => l.Call), Lines.Count(l => l.Similar), Lines.Count(l => !l.Call && !l.Similar)));
        Assert.All(Lines.Where(l => l.Call), l => Assert.Single(heard, t => t >= l.Start && t <= l.End + 1));
        Assert.DoesNotContain(heard, t => !Lines.Any(l => (l.Call || l.Similar) && t >= l.Start && t <= l.End + 1));
    }

    [ModelsFact]
    public void Extra_thresholds_score_the_calls_also_without_the_pipeline_thread()
    {
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        using var pipeline = new SpeechPipeline(Models(), 5, clock, startThread: false, [0.1, 0.3, 0.5]) { Calibration = true };
        var scores = new Dictionary<DateTimeOffset, double>();
        pipeline.Telemetry += t =>
        {
            foreach (var c in t.RecentCandidates)
                scores[c.Utc] = c.HighestThresholdFired;
        };
        Play(pipeline, clock);

        Assert.All(Lines.Where(l => l.Call), l => Assert.Contains(scores, s =>
            s.Value >= 0.3 && (s.Key - DateTimeOffset.UnixEpoch).TotalSeconds is var t && t >= l.Start && t <= l.End + 1));
    }
}
