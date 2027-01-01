using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Petryk.Audio;
using Petryk.Infrastructure;
using Petryk.Listen;
using Petryk.Speech;

// Runs the wake word detector of the widget on WAV files and prints what it hears: the word, never the rest of the speech.
// Every file is a stream of its own. Files run as fast as the CPU allows, --realtime plays one at its own speed.

Console.OutputEncoding = new UTF8Encoding(false);
if (Options.Parse(args, out var error) is not { } options)
{
    Console.Error.WriteLine(error);
    Console.Error.WriteLine(Options.Usage);
    return 2;
}

var output = Console.Out;
var modelsDir = options.Models is { } dir ? Path.GetFullPath(dir) : AppPaths.ModelsDir;
var settings = new AppSettings();
settings.VoskModel = options.Vosk ?? settings.VoskModel;
if (SpeechModelPaths.Locate(settings, modelsDir, out var problem) is not { } models)
{
    // Without --vosk a missing Vosk model is no error: the spotter alone hears English and Polish.
    var first = problem;
    settings.VoskModel = SpeechModelPaths.NoVosk;
    if (options.Vosk is not null || SpeechModelPaths.Locate(settings, modelsDir, out problem) is not { } alone)
    {
        Console.Error.WriteLine($"{(options.Vosk is null ? problem : first)}\nRun tools/get-models.sh first, or name the folder with --models.");
        return 1;
    }
    Console.Error.WriteLine("no Vosk model: the keyword spotter works alone");
    models = alone;
}

var finger = new FingerOptions(TimeSpan.FromSeconds(settings.FingerHoldSeconds), TimeSpan.FromSeconds(settings.FingerMaxSeconds),
    TimeSpan.FromSeconds(settings.FingerCooldownSeconds));
double[]? scale = options.Scores ? [.. Enumerable.Range(1, 49).Select(i => i * 0.02)] : null;
var clock = new StreamClock();
var cpuAtStart = Cpu();
var wall = Stopwatch.StartNew();
using var pipeline = new SpeechPipeline(models, options.Sensitivity, clock, startThread: options.Realtime, scale) { Calibration = options.Scores };
var load = (Wall: wall.Elapsed.TotalSeconds, Cpu: Cpu() - cpuAtStart);
var memoryAfterLoad = ProcessMemory.PrivateWorkingSetMb();
var memoryMax = memoryAfterLoad;
var vosk = Path.GetFileName(models.VoskModelDir) ?? SpeechModelPaths.NoVosk;
var run = new FileRun(pipeline, clock, finger, vosk, SpeechPipeline.ThresholdFor(options.Sensitivity));
double audio = 0;
foreach (var file in options.Files)
{
    using var wav = new WavFile(file);
    run.Begin();
    if (options.Realtime)
        Realtime(wav);
    else
    {
        pipeline.BeginStream();
        var block = new float[SpeechPipeline.Block];
        for (int n; (n = wav.Read(block)) > 0;)
        {
            run.AdvanceTo(pipeline.SamplesProcessed + n);
            pipeline.ProcessDirect(block, n);
        }
        pipeline.EndStream();
    }
    var duration = (double)wav.Samples / SpeechPipeline.SampleRate;
    audio += duration;
    run.End(duration);
    run.Print(output, file, duration, options);
    memoryMax = Math.Max(memoryMax, ProcessMemory.PrivateWorkingSetMb());
}

var (seconds, cpu) = (wall.Elapsed.TotalSeconds - load.Wall, Cpu() - cpuAtStart - load.Cpu);
if (options.Json)
    output.WriteLine(JsonSerializer.Serialize(new
    {
        type = "summary", version = AppInfo.Version, files = options.Files.Count, sensitivity = options.Sensitivity,
        threshold = SpeechPipeline.ThresholdFor(options.Sensitivity), vosk, realtime = options.Realtime, audioS = FileRun.Round(audio),
        loadS = FileRun.Round(load.Wall), wallS = FileRun.Round(seconds), cpuS = FileRun.Round(cpu),
        cpuMsPerAudioS = FileRun.Round(cpu * 1000 / audio), memoryAfterLoadMb = FileRun.Round(memoryAfterLoad),
        memoryMaxMb = FileRun.Round(memoryMax), droppedSamples = pipeline.Dropped, detections = run.TotalDetections, events = run.TotalEvents,
    }, FileRun.Json));
else
    output.WriteLine(FormattableString.Invariant(
        $"{options.Files.Count} files, {audio:0.0} s of audio, {run.TotalEvents} events; {cpu * 1000 / audio:0} ms CPU per second of audio, {memoryMax:0} MB"));
return 0;

// Plays the file through Push in 20 ms blocks at 1x speed, then half a second of silence, and waits until all of it is heard.
void Realtime(WavFile wav)
{
    var block = new float[SpeechPipeline.Block];
    var time = Stopwatch.StartNew();
    long pushed = 0, blocks = 0;
    for (int n; (n = wav.Read(block)) > 0; blocks++)
    {
        if (blocks * 20 - time.ElapsedMilliseconds is > 0 and var wait)
            Thread.Sleep((int)wait);
        pipeline.Push(block.AsSpan(0, n));
        pushed += n;
        if (blocks % 50 == 0)
            memoryMax = Math.Max(memoryMax, ProcessMemory.PrivateWorkingSetMb());
    }
    pipeline.Push(new float[SpeechPipeline.SampleRate / 2]);
    pushed += SpeechPipeline.SampleRate / 2;
    var patience = Stopwatch.StartNew();
    while (pipeline.SamplesProcessed < pushed / SpeechPipeline.Block * SpeechPipeline.Block && patience.Elapsed < TimeSpan.FromSeconds(30))
        Thread.Sleep(20);
}

static double Cpu() => Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;
