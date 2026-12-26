using System.Text.Json;
using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Speech;

namespace Petryk.Tests;

/// <summary>
/// The detector on real speech audio: tests/data/calls.wav, four sentences of three synthetic voices, two of them with the name.
/// Needs the models of tools/get-models.sh (the CI downloads them); without them the test does nothing.
/// </summary>
public class CallsTests
{
    private sealed record Line(double Start, double End, string Voice, string Text, bool Call);

    [Fact]
    public void Hears_the_name_in_both_calls_and_in_nothing_else()
    {
        if (SpeechModelPaths.Locate(new AppSettings { VoskModel = SpeechModelPaths.NoVosk }, out _) is not { } models)
            return;
        var folder = Path.Combine(AppContext.BaseDirectory, "data");
        var lines = JsonSerializer.Deserialize<Line[]>(File.ReadAllText(Path.Combine(folder, "calls.json")), JsonSerializerOptions.Web)!;
        var clock = new ManualClock(DateTimeOffset.UnixEpoch);
        using var pipeline = new SpeechPipeline(models, 5, clock, startThread: false);
        var heard = new List<double>();
        pipeline.WordDetected += _ => heard.Add((clock.Now - DateTimeOffset.UnixEpoch).TotalSeconds);

        using var wav = new WavFile(Path.Combine(folder, "calls.wav"));
        pipeline.BeginStream();
        var block = new float[SpeechPipeline.Block];
        for (int n; (n = wav.Read(block)) > 0;)
        {
            clock.Now += TimeSpan.FromSeconds((double)n / SpeechPipeline.SampleRate);
            pipeline.ProcessDirect(block, n);
        }

        Assert.All(lines.Where(l => l.Call), l => Assert.Single(heard, t => t >= l.Start && t <= l.End + 1));
        Assert.Equal(lines.Count(l => l.Call), heard.Count);
    }
}
