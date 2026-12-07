using System.Diagnostics;
using System.Globalization;
using System.Text;
using ClaudePetryk.Infrastructure;
using ClaudePetryk.Speech;
using Xunit;

namespace ClaudePetryk.Tests;

public class KeywordMatcherTests
{
    // The forms of the name, plus what recognizers write (glued words, Polish vocative, Ukrainian/Russian spellings).
    [Theory]
    [InlineData("Patrick")]
    [InlineData("Patric")]
    [InlineData("Patrik")]
    [InlineData("Patryk")]
    [InlineData("Patryku")]
    [InlineData("Patryka")]
    [InlineData("Patrykiem")]
    [InlineData("Petrik")]
    [InlineData("Petryk")]
    [InlineData("Petrick's")]
    [InlineData("PATRICK")]
    [InlineData("Петрик")]
    [InlineData("Петрику")]
    [InlineData("Петрика")]
    [InlineData("Петриком")]
    [InlineData("петрику")]
    [InlineData("Пэтрык")]
    [InlineData("Патрик")]
    [InlineData("Патрік")]
    [InlineData("Верная шпетрик.")]
    [InlineData("— Patryk, chodź!")]
    [InlineData("Patręku kod!")]
    public void Finds_every_form_of_the_name(string text) => Assert.Equal(1, KeywordMatcher.Count(text));

    [Theory]
    [InlineData("patrz")]
    [InlineData("patrzy")]
    [InlineData("pattern")]
    [InlineData("patriot")]
    [InlineData("patriotic")]
    [InlineData("petrol")]
    [InlineData("Petra")]
    [InlineData("Peter")]
    [InlineData("Piotr")]
    [InlineData("Patricia")]
    [InlineData("Patrycja")]
    [InlineData("metric")]
    [InlineData("repatriate")]
    [InlineData("Петро")]
    [InlineData("Петра")]
    [InlineData("Петя")]
    [InlineData("метрика")]
    [InlineData("петрушка")]
    [InlineData("патрон")]
    [InlineData("патриот")]
    [InlineData("Петриківка")]
    [InlineData("Patrz ten patrę do patriota i petrol.")]
    [InlineData("Петро і потягу пиле петрушку аметриканита.")]
    public void Ignores_similar_words(string text) => Assert.Equal(0, KeywordMatcher.Count(text));

    [Fact]
    public void Returns_only_the_matched_token()
    {
        const string text = "ну петрику, петрику ходи сюди hey Patrick.";
        Assert.Equal(3, KeywordMatcher.Count(text));
        Assert.Equal(new string?[] { "петрику", "петрику", "Patrick", null }, Enumerable.Range(0, 4).Select(i => KeywordMatcher.Nth(text, i)));
    }
}

public class SpeechPipelineRulesTests
{
    [Theory]
    [InlineData(1, 0.50)]
    [InlineData(3, 0.40)]
    [InlineData(5, 0.30)] // the benchmark's chosen threshold
    [InlineData(7, 0.20)]
    [InlineData(10, 0.05)]
    [InlineData(0, 0.50)] // clamped to 1..10
    [InlineData(42, 0.05)]
    public void Sensitivity_sets_the_kws_threshold(int sensitivity, double threshold) =>
        Assert.Equal(threshold, SpeechPipeline.ThresholdFor(sensitivity), 9);

    [Fact]
    public void Words_closer_than_two_seconds_are_one_event()
    {
        const int S = SpeechPipeline.SampleRate;
        var merge = new MergeWindow();
        Assert.True(merge.IsNew(1 * S));
        Assert.False(merge.IsNew(2 * S));         // Vosk's partial 1 s after the spotter
        Assert.False(merge.IsNew(4 * S));         // a gap of exactly 2 s still chains (bench_eval.py: gap > 2 s)
        Assert.False(merge.IsNew(5 * S + S / 2)); // chained: 4.5 s after the first word
        Assert.True(merge.IsNew(7 * S + S / 2 + 1));
    }

    [Fact]
    public void Ring_returns_blocks_in_order_across_the_wrap()
    {
        var ring = new AudioRing(1000);
        var block = new float[320];
        Assert.False(ring.TryRead(block));
        ring.Write(Ramp(0, 700));
        Assert.True(ring.TryRead(block));
        Assert.Equal((0f, 319f), (block[0], block[^1]));
        Assert.True(ring.TryRead(block));
        Assert.False(ring.TryRead(block)); // 60 samples wait for the rest of a block
        ring.Write(Ramp(700, 600));        // wraps around the end of the buffer
        Assert.True(ring.TryRead(block));
        Assert.Equal((640f, 959f), (block[0], block[^1]));
        Assert.Equal(0, ring.Dropped);
    }

    [Fact]
    public void Ring_overflow_drops_the_oldest_audio_and_counts_it()
    {
        var ring = new AudioRing(1000);
        var block = new float[100];
        ring.Write(Ramp(0, 2500)); // the producer never waits: 1500 samples too many
        var read = new List<float>();
        while (ring.TryRead(block))
            read.AddRange(block);
        // the newest 1000 survived; the reader skipped a quarter more to get clear of the writer
        Assert.Equal(1750, ring.Dropped);
        Assert.Equal(Ramp(1750, 700), read);
    }

    [Fact]
    public void Ring_blocks_stay_whole_while_the_producer_laps_the_reader()
    {
        const int Mod = 1 << 20; // floats stay exact
        var ring = new AudioRing(4096);
        var stop = false;
        var producer = new Thread(() =>
        {
            var chunk = new float[160];
            for (var next = 0; !Volatile.Read(ref stop);)
            {
                for (var i = 0; i < chunk.Length; i++, next = (next + 1) % Mod)
                    chunk[i] = next;
                ring.Write(chunk);
            }
        });
        producer.Start();
        var block = new float[320];
        var blocks = 0;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 300)
        {
            if (!ring.TryRead(block))
                continue;
            blocks++;
            var torn = Enumerable.Range(1, block.Length - 1).FirstOrDefault(i => (int)block[i] != ((int)block[i - 1] + 1) % Mod);
            Assert.True(torn == 0, $"block {blocks} jumps at sample {torn}");
            Thread.SpinWait(blocks % 7 * 2000); // fall behind now and then
        }
        Volatile.Write(ref stop, true);
        producer.Join();
        Assert.True(blocks > 0 && ring.Dropped > 0, $"{blocks} blocks, {ring.Dropped} dropped");
    }

    private static float[] Ramp(int from, int count) => Enumerable.Range(from, count).Select(i => (float)i).ToArray();
}

public class FingerControllerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 20, 0, 0, TimeSpan.Zero);
    private readonly ManualClock _clock = new(T0);
    private readonly List<(double At, bool Finger)> _changes = [];
    private readonly FingerController _finger;
    private FingerOptions _options = new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1));

    public FingerControllerTests()
    {
        _finger = new FingerController(_clock, () => _options);
        _finger.FingerChanged += on => _changes.Add(((_clock.Now - T0).TotalSeconds, on));
    }

    private void At(double seconds) => _clock.Now = T0 + TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));

    private double? Tick() => _finger.Tick()?.TotalSeconds;

    [Fact]
    public void A_wall_clock_step_moves_no_deadline()
    {
        var clock = new SplitClock();
        var finger = new FingerController(clock, () => _options);
        finger.OnWord();
        clock.Wall -= TimeSpan.FromHours(1); // set back, e.g. a time sync after resume
        clock.Elapsed = TimeSpan.FromSeconds(2);
        Assert.Equal(1, finger.Tick()!.Value.TotalSeconds, 6);
        clock.Elapsed = TimeSpan.FromSeconds(3);
        Assert.Null(finger.Tick());

        clock.Wall += TimeSpan.FromHours(2); // and forward: the 1 s cooldown still holds
        clock.Elapsed = TimeSpan.FromSeconds(3.5);
        finger.OnWord();
        Assert.False(finger.IsFinger);
        clock.Elapsed = TimeSpan.FromSeconds(4);
        finger.OnWord();
        Assert.True(finger.IsFinger);
    }

    /// <summary>The wall clock and the monotonic clock apart.</summary>
    private sealed class SplitClock : TimeProvider
    {
        public DateTimeOffset Wall { get; set; } = T0;
        public TimeSpan Elapsed { get; set; }
        public override DateTimeOffset GetUtcNow() => Wall;
        public override long GetTimestamp() => TimeSpan.TicksPerDay + Elapsed.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    [Fact]
    public void A_word_alone_holds_the_finger_for_3_s()
    {
        At(10);
        _finger.OnWord();
        Assert.True(_finger.IsFinger);
        Assert.Equal(3, Tick());
        At(12.9);
        Assert.Equal(0.1, Tick()!.Value, 6);
        At(13);
        Assert.Null(Tick());
        Assert.Equal([(10.0, true), (13.0, false)], _changes);
    }

    [Fact]
    public void Speech_holds_the_finger_until_3_s_after_it_ends()
    {
        At(0);
        _finger.OnSpeech(true);
        At(1);
        _finger.OnWord();
        At(20);
        Assert.Equal(41, Tick()); // only the 60 s cap is pending while someone speaks
        _finger.OnSpeech(false);
        At(22.9);
        Assert.True(_finger.IsFinger);
        At(23);
        Assert.Null(Tick());
        Assert.Equal([(1.0, true), (23.0, false)], _changes);
    }

    [Fact]
    public void Word_reported_after_the_speech_ended_still_holds_3_s()
    {
        At(0);
        _finger.OnSpeech(true);
        At(2);
        _finger.OnSpeech(false);
        At(2.4); // Vosk's final result comes after the VAD's end
        _finger.OnWord();
        Assert.Equal(3, Tick());
    }

    [Fact]
    public void Endless_speech_ends_the_finger_60_s_after_the_last_word()
    {
        At(0);
        _finger.OnSpeech(true);
        _finger.OnWord();
        At(59.9);
        Assert.True(_finger.IsFinger);
        At(60);
        Assert.Null(Tick());
        Assert.False(_finger.IsFinger);
    }

    [Fact]
    public void A_repeated_word_extends_the_hold_and_the_cap()
    {
        At(0);
        _finger.OnWord();
        At(2);
        _finger.OnWord();
        At(4);
        Assert.Equal(1, Tick()); // 3 s after the second word, not the first

        _finger.OnSpeech(true);
        At(40);
        _finger.OnWord();
        At(61);
        Assert.Equal(39, Tick()); // the cap counts from the last word: 40 + 60
        At(100);
        Assert.Null(Tick());
        Assert.Equal([(0.0, true), (100.0, false)], _changes);
    }

    [Fact]
    public void Words_are_ignored_for_1_s_after_the_finger_drops()
    {
        At(0);
        _finger.OnWord();
        At(3.5); // nobody ticked at 3 s: the cooldown still runs from the deadline
        _finger.OnWord();
        Assert.False(_finger.IsFinger);
        At(3.99);
        _finger.OnWord();
        Assert.False(_finger.IsFinger);
        At(4);
        _finger.OnWord();
        Assert.True(_finger.IsFinger);
        Assert.Equal([(0.0, true), (3.5, false), (4.0, true)], _changes); // the drop is noticed at 3.5, dated 3
    }

    [Fact]
    public void Speech_without_a_word_never_raises_the_finger()
    {
        At(0);
        _finger.OnSpeech(true);
        At(30);
        _finger.OnSpeech(false);
        At(40);
        Assert.Null(Tick());
        Assert.Empty(_changes);
    }

    [Fact]
    public void Options_are_read_live()
    {
        At(0);
        _finger.OnWord();
        _options = _options with { Hold = TimeSpan.FromSeconds(10) };
        At(5);
        Assert.Equal(5, Tick());
        _options = _options with { Max = TimeSpan.FromSeconds(6), Cooldown = TimeSpan.Zero };
        At(6);
        Assert.Null(Tick());
        _finger.OnWord(); // no cooldown any more
        Assert.True(_finger.IsFinger);
    }
}

public class SpeechModelPathsTests
{
    private static readonly string[] Tokens = ["<blk>", "▁PA", "T", "RI", "CK", "C", "K", "RY", "▁P", "ET", "Y", "▁BA", "D", "TH", "RO", "P"];

    private static void Put(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>The layout of %LOCALAPPDATA%\ClaudePetryk\models with tiny stand-in files, Vosk uk-v3-nano as downloaded.</summary>
    private static string FakeModels(TempDir dir)
    {
        var kws = Path.Combine(dir.Path, "sherpa", SpeechModelPaths.KwsModelName);
        foreach (var part in new[] { "encoder", "decoder", "joiner" })
        {
            Put(Path.Combine(kws, $"{part}-epoch-12-avg-2-chunk-16-left-64.int8.onnx"));
            Put(Path.Combine(kws, $"{part}-epoch-12-avg-2-chunk-16-left-64.onnx"));
        }
        Put(Path.Combine(kws, "tokens.txt"), string.Join('\n', Tokens.Select((t, i) => $"{t} {i}")));
        Put(Path.Combine(dir.Path, "sherpa", "silero_vad.onnx"));
        Put(Path.Combine(dir.Path, "vosk", "vosk-model-small-uk-v3-nano", "am", "final.mdl"));
        Put(Path.Combine(dir.Path, "vosk", "vosk-model-small-uk-v3-nano", "conf", "model.conf"), "--min-active=200\n--beam=13.0\n--lattice-beam=6.0\n");
        return dir.Path;
    }

    [Fact]
    public void Finds_the_models_writes_the_keyword_list_and_makes_the_beam_10_copy()
    {
        using var dir = new TempDir();
        var models = SpeechModelPaths.Locate(new AppSettings(), FakeModels(dir), out var problem);

        Assert.Null(problem);
        Assert.NotNull(models);
        Assert.EndsWith("encoder-epoch-12-avg-2-chunk-16-left-64.onnx", models.KwsFile("encoder")); // fp32, as benchmarked
        var bytes = File.ReadAllBytes(models.KeywordsFile);
        Assert.NotEqual(0xEF, bytes[0]); // no BOM
        var lines = Encoding.UTF8.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(11, lines.Length);
        Assert.Equal("▁BA TH RO P :0.5 @PETRIK", lines[^1]); // a spelling of the user's voice, with its boost
        Assert.Equal("▁PA T RI CK @PATRICK", lines[0]); // LF only, no '\r'
        Assert.Equal(0, new FileInfo(models.NoKeywordsFile).Length); // the spotter's own list: empty, not even a line break
        Assert.EndsWith(@"vosk\vosk-model-small-uk-v3-nano-beam10", models.VoskModelDir);
        Assert.Equal("--min-active=200\n--beam=10.0\n--lattice-beam=6.0\n", File.ReadAllText(Path.Combine(models.VoskModelDir, "conf", "model.conf")));
        Assert.True(File.Exists(Path.Combine(models.VoskModelDir, "am", "final.mdl")));
        Assert.Contains("--beam=13.0", File.ReadAllText(Path.Combine(dir.Path, "vosk", "vosk-model-small-uk-v3-nano", "conf", "model.conf")));
        Assert.Single(Directory.GetDirectories(Path.Combine(dir.Path, "vosk"), "*beam10*")); // no temp folder left

        File.WriteAllText(models.KeywordsFile, "edited"); // a different list is replaced
        Assert.Equal(models, SpeechModelPaths.Locate(new AppSettings(), dir.Path, out _));
        Assert.Equal(bytes, File.ReadAllBytes(models.KeywordsFile));
    }

    [Fact]
    public void A_missing_model_gives_null_and_names_the_file()
    {
        using var dir = new TempDir();
        FakeModels(dir);
        File.Delete(Path.Combine(dir.Path, "sherpa", "silero_vad.onnx"));
        Assert.Null(SpeechModelPaths.Locate(new AppSettings(), dir.Path, out var problem));
        Assert.Contains("silero_vad.onnx", problem);

        Put(Path.Combine(dir.Path, "sherpa", "silero_vad.onnx"));
        Assert.Null(SpeechModelPaths.Locate(new AppSettings { VoskModel = "vosk-model-small-ru-0.22" }, dir.Path, out problem));
        Assert.Contains("vosk-model-small-ru-0.22", problem);
    }

    [Theory]
    [InlineData(@"..\vosk-model-small-uk-v3-nano")]
    [InlineData(@"C:\x")]
    [InlineData("..")]
    [InlineData(" ")]
    public void The_speech_model_must_be_a_folder_name_under_models_vosk(string name)
    {
        using var dir = new TempDir();
        Assert.Null(SpeechModelPaths.Locate(new AppSettings { VoskModel = name }, FakeModels(dir), out var problem));
        Assert.StartsWith("Speech model must be a folder name under models\\vosk", problem);
    }

    [Fact]
    public void A_keyword_token_missing_from_the_model_is_caught_before_sherpa_sees_it()
    {
        using var dir = new TempDir();
        FakeModels(dir);
        File.WriteAllText(Path.Combine(dir.Path, "sherpa", SpeechModelPaths.KwsModelName, "tokens.txt"), "▁PA 1\nT 2\n");
        Assert.Null(SpeechModelPaths.Locate(new AppSettings(), dir.Path, out var problem));
        Assert.Contains("RI", problem);
    }
}

/// <summary>
/// The real pipeline on synthetic audio. Needs the models in %LOCALAPPDATA%\ClaudePetryk\models (docs/KWS_BENCHMARK.md 4.1);
/// without them these tests return early. Recognition itself is checked by --kws-file on the benchmark corpus.
/// </summary>
public class SpeechPipelineTests
{
    private static SpeechModelPaths? Models() => SpeechModelPaths.Locate(new AppSettings(), out _);

    [Fact]
    public void One_model_gives_a_stream_per_threshold_whatever_the_culture()
    {
        if (Models() is not { } models)
            return;
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("pl-PL"); // a decimal comma would make "#0,30" an unknown token
        try
        {
            using var engine = new KeywordEngine(models);
            Assert.NotEqual(0, engine.Native); // the reflection still finds the native spotter: allocation-free results
            Assert.StartsWith("▁PA T RI CK @PATRICK #0.30/▁PA T RI C @PATRICK #0.30/", engine.KeywordsAt(0.3));
            Assert.Equal(11, engine.KeywordsAt(0.05).Split('/').Length);
            Assert.EndsWith("/▁BA TH RO P :0.5 @PETRIK #0.30", engine.KeywordsAt(0.3)); // the boost stays, the threshold follows
            foreach (var threshold in new[] { 0.05, 0.2, 0.3, 0.4, 0.5 })
            {
                using var spotter = engine.NewSpotter(threshold); // throws when sherpa-onnx refuses the list
                spotter.NewStream();
                Assert.Null(spotter.Feed(new float[SpeechPipeline.SampleRate]));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void Steady_state_allocates_nothing_per_block()
    {
        if (Models() is not { } models)
            return;
        using var pipeline = new SpeechPipeline(models, 5, TimeProvider.System, startThread: false);
        var raised = 0;
        pipeline.WordDetected += _ => raised++;
        var block = new float[SpeechPipeline.Block];
        var noise = new Random(7);
        void Feed(int blocks)
        {
            for (var b = 0; b < blocks; b++)
            {
                for (var i = 0; i < block.Length; i++)
                    block[i] = (float)(noise.NextDouble() - 0.5) * 2e-3f; // quiet room noise, below the VAD
                pipeline.ProcessDirect(block, block.Length);
            }
        }

        Feed(250); // warm-up: the first decode steps size their buffers
        var before = GC.GetAllocatedBytesForCurrentThread();
        Feed(500); // 10 s
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Pushed_audio_runs_on_the_pipeline_thread_with_calibration_telemetry()
    {
        if (Models() is not { } models)
            return;
        using var pipeline = new SpeechPipeline(models, 5, TimeProvider.System);
        var telemetry = new List<SpeechTelemetry>();
        var threads = new HashSet<int>();
        pipeline.Telemetry += t =>
        {
            lock (telemetry)
            {
                telemetry.Add(t);
                threads.Add(Environment.CurrentManagedThreadId);
            }
        };
        pipeline.Calibration = true;
        pipeline.SetSensitivity(9);
        var second = new float[SpeechPipeline.SampleRate];
        for (var i = 0; i < 3; i++)
            pipeline.Push(second); // faster than real time: the ring holds 10 s
        var wait = Stopwatch.StartNew();
        while (pipeline.SamplesProcessed < 3 * SpeechPipeline.SampleRate && wait.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(10);

        Assert.Equal(3 * SpeechPipeline.SampleRate, pipeline.SamplesProcessed);
        lock (telemetry)
        {
            Assert.Equal(30, telemetry.Count); // every 100 ms of audio
            Assert.All(telemetry, t => Assert.Equal((-100.0, -100.0, false), (t.LevelDbfs, t.PeakDbfs, t.Speech)));
            Assert.DoesNotContain(Environment.CurrentManagedThreadId, threads);
        }
        Assert.Equal(0, pipeline.Dropped);
    }
}
