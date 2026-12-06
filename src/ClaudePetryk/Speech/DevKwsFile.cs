using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Speech;

/// <summary>
/// Developer tool: --kws-file &lt;wav-or-folder&gt;... [--sensitivity 1-10] [--json] [--realtime]. Runs <see cref="SpeechPipeline"/>
/// on 16 kHz mono WAV files (PCM16 or float32) and prints every detection (source, keyword, time in the file), the merged
/// events and the <see cref="FingerController"/> timeline. Each file is a fresh stream, as in tools/kws-bench, so
/// tools/kws-bench/app_eval.py scores the output like bench_eval.py. By default the files run on this thread as fast as the
/// CPU allows; --realtime plays one file through Push and the pipeline thread at 1x speed and measures CPU and memory.
/// Prints keyword tokens only, never what else was recognized.
/// </summary>
internal static partial class DevKwsFile
{
    private const string Usage = "usage: ClaudePetryk --kws-file <wav-or-folder>... [--sensitivity 1-10] [--json] [--realtime]";
    private const int Rate = SpeechPipeline.SampleRate;

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, // a FINGER that never ended prints NaN
    };

    public static int Run(string[] args, TextWriter output)
    {
        var inputs = new List<string>();
        int? sensitivity = null;
        bool json = false, realtime = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == "--json")
                json = true;
            else if (a == "--realtime")
                realtime = true;
            else if (a == "--sensitivity" && i + 1 < args.Length && int.TryParse(args[++i], CultureInfo.InvariantCulture, out var s) && s is >= 1 and <= 10)
                sensitivity = s;
            else if (!a.StartsWith("--", StringComparison.Ordinal))
                inputs.Add(a);
            else
            {
                output.WriteLine(Usage);
                return 2;
            }
        }
        var files = inputs.SelectMany(p => Directory.Exists(p)
            ? Directory.GetFiles(p, "*.wav", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : (IEnumerable<string>)[p]).Select(Path.GetFullPath).ToList();
        if (files.Count == 0 || (realtime && files.Count != 1)) // shortcut: --realtime takes one file, enough for resource runs
        {
            output.WriteLine(Usage);
            return 2;
        }

        var settings = AppSettings.Load(AppPaths.SettingsFile);
        var models = SpeechModelPaths.Locate(settings, out var problem);
        if (models is null)
        {
            output.WriteLine(problem);
            return 1;
        }
        var level = sensitivity ?? settings.KwsSensitivity;
        var finger = new FingerOptions(TimeSpan.FromSeconds(settings.FingerHoldSeconds), TimeSpan.FromSeconds(settings.FingerMaxSeconds),
            TimeSpan.FromSeconds(settings.FingerCooldownSeconds));

        var cpu0 = Cpu();
        var wall = Stopwatch.StartNew();
        var clock = new StreamClock();
        using var pipeline = new SpeechPipeline(models, level, clock, startThread: realtime);
        var load = (Wall: wall.Elapsed.TotalSeconds, Cpu: Cpu() - cpu0);
        var wsAfterLoad = PrivateWorkingSetMb();
        var wsMax = wsAfterLoad;
        var vosk = Path.GetFileName(models.VoskModelDir);
        var run = new FileRun(pipeline, clock, finger, vosk, SpeechPipeline.ThresholdFor(level));
        double audio = 0;
        long allocated = 0;
        foreach (var file in files)
        {
            using var wav = new WavFile(file);
            run.Begin();
            // Memory every 60 s of audio: a Vosk recognizer grows while it decodes, so the end of a file says little.
            void Trace(long samples)
            {
                var mb = PrivateWorkingSetMb();
                wsMax = Math.Max(wsMax, mb);
                output.WriteLine(json ? JsonSerializer.Serialize(new { type = "mem", file, t = samples / Rate, privateWsMb = R(mb) }, Json)
                    : FormattableString.Invariant($"  {samples / Rate} s: private working set {mb:0.0} MB"));
            }
            if (realtime)
                allocated += Realtime(pipeline, wav, ref wsMax, Trace);
            else
            {
                pipeline.BeginStream();
                var block = new float[SpeechPipeline.Block];
                int n;
                while ((n = wav.Read(block)) > 0)
                {
                    var before = GC.GetAllocatedBytesForCurrentThread();
                    pipeline.ProcessDirect(block, n);
                    allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                    if (pipeline.SamplesProcessed % (60 * Rate) == 0)
                        Trace(pipeline.SamplesProcessed);
                }
                pipeline.EndStream();
            }
            var dur = (double)wav.Samples / Rate;
            audio += dur;
            run.End(dur);
            run.Print(output, file, dur, json);
            wsMax = Math.Max(wsMax, PrivateWorkingSetMb());
        }

        var proc = (Wall: wall.Elapsed.TotalSeconds - load.Wall, Cpu: Cpu() - cpu0 - load.Cpu);
        var p = Process.GetCurrentProcess();
        var summary = new Dictionary<string, object?>
        {
            ["type"] = "summary", ["files"] = files.Count, ["sensitivity"] = level, ["kwsThreshold"] = SpeechPipeline.ThresholdFor(level),
            ["vosk"] = vosk, ["realtime"] = realtime, ["audioS"] = R(audio), ["loadWallS"] = R(load.Wall), ["loadCpuS"] = R(load.Cpu),
            ["procWallS"] = R(proc.Wall), ["procCpuS"] = R(proc.Cpu), ["cpuMsPerAudioS"] = R(proc.Cpu * 1000 / audio),
            ["cpuPctMachine"] = R(proc.Cpu / audio / Environment.ProcessorCount * 100), ["rtf"] = R(proc.Wall / audio),
            ["privateWsAfterLoadMb"] = R(wsAfterLoad), ["privateWsMaxMb"] = R(wsMax), ["privateWsEndMb"] = R(PrivateWorkingSetMb()),
            ["peakWorkingSetMb"] = R(p.PeakWorkingSet64 / 1048576.0), ["peakPrivateMb"] = R(p.PeakPagedMemorySize64 / 1048576.0),
            // Bytes allocated while processing (direct: this thread inside ProcessDirect; realtime: the pipeline thread),
            // event handlers included; 0-ish means no per-block allocations.
            ["allocBytesPerAudioS"] = R(allocated / audio), ["droppedSamples"] = pipeline.Dropped,
            ["detections"] = run.TotalDetections, ["events"] = run.TotalEvents,
        };
        output.WriteLine(json ? JsonSerializer.Serialize(summary, Json)
            : string.Join(", ", summary.Where(kv => kv.Key != "type").Select(kv => FormattableString.Invariant($"{kv.Key} {kv.Value}"))));
        return 0;
    }

    /// <summary>Plays the file through Push in 20 ms blocks at 1x speed, then 0.5 s of silence, and waits until the pipeline
    /// thread has processed it all. Returns the bytes the pipeline thread allocated meanwhile.</summary>
    private static long Realtime(SpeechPipeline pipeline, WavFile wav, ref double wsMax, Action<long> trace)
    {
        var block = new float[SpeechPipeline.Block];
        var clock = Stopwatch.StartNew();
        var allocated0 = pipeline.AllocatedBytes;
        long pushed = 0, blocks = 0;
        int n;
        while ((n = wav.Read(block)) > 0)
        {
            var wait = blocks * 20 - clock.ElapsedMilliseconds;
            if (wait > 0)
                Thread.Sleep((int)wait);
            pipeline.Push(block.AsSpan(0, n));
            pushed += n;
            if (++blocks % 50 == 0)
                wsMax = Math.Max(wsMax, PrivateWorkingSetMb());
            if (blocks % 3000 == 0)
                trace(pushed);
        }
        pipeline.Push(new float[Rate / 2]);
        pushed += Rate / 2;
        var deadline = Stopwatch.StartNew();
        while (pipeline.SamplesProcessed < pushed / SpeechPipeline.Block * SpeechPipeline.Block && deadline.Elapsed < TimeSpan.FromSeconds(30))
            Thread.Sleep(20);
        return pipeline.AllocatedBytes - allocated0;
    }

    /// <summary>Collects one file's detections, merged events and FINGER timeline (event handlers, pipeline thread).</summary>
    private sealed class FileRun
    {
        private readonly StreamClock _clock;
        private readonly FingerOptions _options;
        private readonly string _vosk;
        private readonly double _threshold;
        private readonly SpeechPipeline _pipeline;
        private readonly List<object> _detections = [], _events = [];
        private readonly List<double[]> _timeline = [];
        private FingerController _finger = null!;
        private long _position;

        public FileRun(SpeechPipeline pipeline, StreamClock clock, FingerOptions options, string vosk, double threshold)
        {
            (_pipeline, _clock, _options, _vosk, _threshold) = (pipeline, clock, options, vosk, threshold);
            pipeline.Detected += d =>
            {
                _position = d.Position;
                AdvanceTo(d.Position);
                _detections.Add(new
                {
                    src = d.Source switch
                    {
                        SpeechPipeline.VoskFinalSource => "vosk:" + _vosk,
                        SpeechPipeline.VoskPartialSource => "vosk-partial:" + _vosk,
                        _ => d.Source,
                    },
                    kw = d.Keyword, t = R((double)d.Position / Rate), end = d.EndSeconds is { } e ? R(e) : (double?)null,
                    score = d.Confidence is { } c ? R(c) : (double?)null, thr = d.Source == SpeechPipeline.KwsSource ? _threshold : (double?)null,
                });
            };
            pipeline.WordDetected += e =>
            {
                _events.Add(new { t = R((double)_position / Rate), src = e.Source, kw = e.Keyword });
                _finger.OnWord();
            };
            pipeline.SpeechChanged += speaking =>
            {
                AdvanceTo(_pipeline.SamplesProcessed);
                _finger.OnSpeech(speaking);
            };
        }

        public int TotalDetections { get; private set; }
        public int TotalEvents { get; private set; }

        /// <summary>A new file: time 0 and a fresh FINGER controller.</summary>
        public void Begin()
        {
            _detections.Clear();
            _events.Clear();
            _timeline.Clear();
            _clock.Now = DateTimeOffset.UnixEpoch;
            _position = 0;
            _finger = new FingerController(_clock, () => _options);
            _finger.FingerChanged += on =>
            {
                var t = Seconds(_clock.Now);
                if (on)
                    _timeline.Add([t, double.NaN]);
                else
                    _timeline[^1][1] = t;
            };
        }

        /// <summary>Lets a FINGER that is still up run out after the end of the file.</summary>
        public void End(double dur)
        {
            AdvanceTo((long)(dur * Rate));
            AdvanceTo(_clock.Now + TimeSpan.FromHours(1));
            TotalDetections += _detections.Count;
            TotalEvents += _events.Count;
        }

        public void Print(TextWriter output, string file, double dur, bool json)
        {
            if (json)
            {
                output.WriteLine(JsonSerializer.Serialize(new { type = "file", file, dur = R(dur), detections = _detections, events = _events,
                    finger = _timeline.Select(x => x.Select(R)) }, Json));
                return;
            }
            output.WriteLine(FormattableString.Invariant($"{file} ({dur:0.00} s)"));
            foreach (var d in _detections)
                output.WriteLine($"  {JsonSerializer.Serialize(d, Json)}");
            foreach (var e in _events)
                output.WriteLine($"  event {JsonSerializer.Serialize(e, Json)}");
            foreach (var f in _timeline)
                output.WriteLine(FormattableString.Invariant($"  FINGER {f[0]:0.00} - {f[1]:0.00} s"));
        }

        private void AdvanceTo(long position) => AdvanceTo(DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds((double)position / Rate));

        // Steps the fake clock through every FINGER deadline before the target, so the timeline shows when FINGER really ended.
        private void AdvanceTo(DateTimeOffset target)
        {
            while (_finger.Tick() is { } delay && _clock.Now + delay <= target)
                _clock.Now += delay;
            if (target > _clock.Now)
                _clock.Now = target;
        }

        private static double Seconds(DateTimeOffset t) => R((t - DateTimeOffset.UnixEpoch).TotalSeconds);
    }

    /// <summary>File time as the pipeline's and the FINGER controller's clock.</summary>
    private sealed class StreamClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>16 kHz mono PCM16 or float32 WAV, read in blocks (tools/kws-bench/KwsBench/Wav.cs).</summary>
    private sealed class WavFile : IDisposable
    {
        private readonly BinaryReader _reader;
        private readonly long _dataEnd;
        private readonly bool _float;

        public WavFile(string path)
        {
            _reader = new BinaryReader(File.OpenRead(path));
            try
            {
                var s = _reader.BaseStream;
                var riff = Id();
                _reader.ReadInt32();
                if (riff != "RIFF" || Id() != "WAVE")
                    throw new InvalidDataException($"{path}: not a WAVE file");
                int format = 0, channels = 0, rate = 0, bits = 0;
                while (s.Position + 8 <= s.Length)
                {
                    var id = Id();
                    long size = _reader.ReadUInt32();
                    var next = s.Position + size + (size & 1);
                    if (id == "fmt ")
                    {
                        format = _reader.ReadUInt16();
                        channels = _reader.ReadUInt16();
                        rate = _reader.ReadInt32();
                        _reader.ReadInt32();
                        _reader.ReadUInt16();
                        bits = _reader.ReadUInt16();
                    }
                    else if (id == "data")
                    {
                        _dataEnd = size == 0 || s.Position + size > s.Length ? s.Length : s.Position + size; // streamed writers
                        if (format == 0xFFFE)
                            format = bits == 32 ? 3 : 1; // WAVE_FORMAT_EXTENSIBLE
                        _float = format == 3 && bits == 32;
                        if (!(_float || (format == 1 && bits == 16)) || channels != 1 || rate != Rate)
                            throw new InvalidDataException($"{path}: need 16 kHz mono PCM16 or float32, got format {format}, {channels} ch, {rate} Hz, {bits} bit");
                        Samples = (_dataEnd - s.Position) / (_float ? 4 : 2);
                        return;
                    }
                    s.Position = next;
                }
                throw new InvalidDataException($"{path}: no data chunk");
            }
            catch
            {
                _reader.Dispose();
                throw;
            }
        }

        public long Samples { get; }

        private string Id() => Encoding.ASCII.GetString(_reader.ReadBytes(4));

        /// <summary>Fills the block with samples in -1..1; returns how many, 0 at the end.</summary>
        public int Read(float[] block)
        {
            var n = (int)Math.Min(block.Length, (_dataEnd - _reader.BaseStream.Position) / (_float ? 4 : 2));
            for (var i = 0; i < n; i++)
                block[i] = _float ? Math.Clamp(_reader.ReadSingle(), -1f, 1f) : _reader.ReadInt16() / 32768f;
            return n;
        }

        public void Dispose() => _reader.Dispose();
    }

    private static double R(double v) => Math.Round(v, 3);
    private static double Cpu() => Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters // PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint Cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [LibraryImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint cb);

    /// <summary>Task Manager's "Memory" column for this process.</summary>
    private static double PrivateWorkingSetMb()
    {
        var c = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(-1, ref c, c.Cb) ? c.PrivateWorkingSetSize / 1048576.0 : 0;
    }
}
