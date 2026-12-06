// KwsBench: streams 16 kHz mono WAV files through the wake-word engine candidates and
// prints detections per file plus CPU time and peak private bytes per engine configuration.
// One engine configuration per process run, so the resource numbers belong to that configuration only.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KwsBench;

static class Program
{
    const string Usage = """
        KwsBench <engine> [options] <file.wav | dir | @list.txt>...
          engines: vad | kws | vosk | whisper | asr | vocab | selftest   (see ../ENGINES.md)
          common:  --models DIR  --chunk-ms 20  --realtime  --out FILE.jsonl  --vad  --match REGEX  --lead-in 0
          vad:     --vad-threshold 0.5  --vad-min-silence 0.3  --vad-min-speech 0.25  --vad-max-speech 8
          kws:     --kws-model DIR  --keywords FILE  --kws-score 1.0  --kws-threshold 0.25  --kws-chunk 16
                   --kws-int8  --kws-threads 1  --kws-trailing-blanks 1  --kws-max-paths 4  --kws-sweep 0.1,0.2
          vosk:    --vosk MODEL (repeat)  --vosk-words FILE  --vosk-decoys  --vosk-decoys-file FILE
                   --vosk-no-grammar  --vosk-unk auto|none|WORD  --vosk-partial-ms 100  --vosk-vad-gate
          whisper: --whisper FILE.bin (engine whisper, or verifier of kws/vosk candidates)  --whisper-lang auto
                   --whisper-threads 4  --whisper-prompt TEXT  --whisper-actx 0  --whisper-max-tokens 0
                   --verify-pre 1.5  --verify-post 1.5
        """;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        IncludeFields = true,
    };

    static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        Opt o;
        try { o = Opt.Parse(args); }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (o.Engine == "selftest") return SelfTest();

        double cpu0 = Cpu();
        var wall = Stopwatch.StartNew();
        Bench bench;
        try { bench = new Bench(o); }
        catch (ArgumentException e) { Console.Error.WriteLine(e.Message); return 2; }
        using var _ = bench;
        double loadCpu = Cpu() - cpu0, loadWall = wall.Elapsed.TotalSeconds;
        double privAfterLoad = Mb(Process.GetCurrentProcess().PrivateMemorySize64);
        double? privateWs = PrivateWorkingSetMb(), privateWsMax = privateWs;
        if (o.Engine == "vocab") { bench.PrintVocab(); return 0; }

        var files = Inputs(o.Inputs);
        if (files.Count == 0) { Console.Error.WriteLine("no input files"); return 2; }
        using var file = o.Out is null ? null : new StreamWriter(o.Out, false, new UTF8Encoding(false));
        var output = file ?? Console.Out;
        double audio = 0;
        int detections = 0;
        foreach (var f in files)
        {
            var r = await bench.RunFile(f);
            audio += r.Dur;
            detections += r.Detections.Count;
            output.WriteLine(JsonSerializer.Serialize(r, Json));
            if (PrivateWorkingSetMb() is double ws && ws > (privateWsMax ?? 0)) privateWsMax = ws;
        }

        double procCpu = Cpu() - cpu0 - loadCpu, procWall = wall.Elapsed.TotalSeconds - loadWall;
        var p = Process.GetCurrentProcess();
        var summary = new Dictionary<string, object?>
        {
            ["type"] = "summary",
            ["engine"] = o.Engine,
            ["config"] = o,
            ["files"] = files.Count,
            ["audioS"] = R(audio),
            ["loadWallS"] = R(loadWall),
            ["loadCpuS"] = R(loadCpu),
            ["procWallS"] = R(procWall),
            ["procCpuS"] = R(procCpu),
            // CPU per second of audio = average load if the same work ran at real time.
            ["cpuMsPerAudioS"] = R(procCpu * 1000 / audio),
            ["cpuPctMachine"] = R(procCpu / audio / Environment.ProcessorCount * 100),
            ["rtf"] = R(procWall / audio),
            ["privateAfterLoadMb"] = R(privAfterLoad),
            ["peakPrivateMb"] = R(Mb(p.PeakPagedMemorySize64)), // PeakPagefileUsage = peak private (commit) bytes
            ["peakWorkingSetMb"] = R(Mb(p.PeakWorkingSet64)),
            // Private working set = Task Manager's "Memory" column; sampled after load and after each file.
            ["privateWsAfterLoadMb"] = privateWs is double a ? R(a) : null,
            ["privateWsMaxMb"] = privateWsMax is double b ? R(b) : null,
            ["detections"] = detections,
            ["whisperCalls"] = bench.WhisperCalls,
            ["whisperMsAvg"] = bench.WhisperCalls > 0 ? R(bench.WhisperMs / bench.WhisperCalls) : null,
            ["logicalCpus"] = Environment.ProcessorCount,
        };
        var line = JsonSerializer.Serialize(summary, Json);
        output.WriteLine(line);
        if (file != null) Console.Error.WriteLine(line);
        return 0;
    }

    static double Cpu() => Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds;
    static double Mb(long bytes) => bytes / 1048576.0;

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryCounters // PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint Cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage,
            PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [DllImport("psapi.dll")]
    static extern bool GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint cb);

    static double? PrivateWorkingSetMb()
    {
        var c = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        return GetProcessMemoryInfo(-1, ref c, c.Cb) ? c.PrivateWorkingSetSize / 1048576.0 : null; // -1 = this process
    }
    internal static double R(double v, int digits = 3) => Math.Round(v, digits);

    static List<string> Inputs(IEnumerable<string> args)
    {
        var files = new List<string>();
        foreach (var a in args)
        {
            if (a.StartsWith('@'))
                files.AddRange(File.ReadAllLines(a[1..]).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')));
            else if (Directory.Exists(a))
                files.AddRange(Directory.GetFiles(a, "*.wav", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
            else files.Add(a);
        }
        return files;
    }

    /// <summary>Checks the default keyword regex against the word lists and the sweep rewrite.</summary>
    static int SelfTest()
    {
        var re = Matcher.Create(null);
        string[] yes = ["Patrick", "Patric", "Patrik", "Patryk", "Patryku", "Patryka", "Patrykiem", "Petrik", "Petryk",
            "Petrick's", "Hey Patrick.", "— Patryk, chodź!", "Петрик", "Петрику", "Петрика", "Петриком", "Патрик",
            "Патрік", "Пэтрык", "петрик", "Верная шпетрик.", "Петрики и здесь", "Patręku kod!"];
        string[] no = ["patrz", "patrzy", "pattern", "patriot", "petrol", "Petra", "Peter", "Петро", "Петя", "метрика",
            "петрушка", "патрон", "Patricia", "patriotic", "Piotr", "патриот", "Петра", "metric", "repatriate",
            "Patrz ten patrę do patriota i petrol.", "Петро і потягу пиле петрушку аметриканита."];
        int bad = 0;
        foreach (var w in yes) if (!re.IsMatch(w)) { Console.WriteLine($"FAIL should match: {w}"); bad++; }
        foreach (var w in no) if (re.IsMatch(w)) { Console.WriteLine($"FAIL should not match: {w}"); bad++; }
        var swept = Kws.WithThreshold("▁PA T RI CK :2.0 #0.3 @PATRICK", 0.15f);
        if (swept != "▁PA T RI CK :2.0 @PATRICK #0.15") { Console.WriteLine($"FAIL sweep rewrite: {swept}"); bad++; }
        Console.WriteLine(bad == 0 ? $"selftest OK ({yes.Length} positives, {no.Length} negatives)" : $"selftest: {bad} failure(s)");
        return bad == 0 ? 0 : 1;
    }
}

/// <summary>Command line options. Public fields are echoed into the summary line.</summary>
sealed class Opt
{
    public string Engine = "";
    [JsonIgnore] public List<string> Inputs = [];
    public string Models = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudePetryk", "models");
    public int ChunkMs = 20;
    public bool Realtime;
    public float LeadIn; // seconds of silence fed before each file (warm streaming state)
    [JsonIgnore] public string? Out;
    public string? Match;
    public bool Vad;
    public float VadThreshold = 0.5f, VadMinSilence = 0.3f, VadMinSpeech = 0.25f, VadMaxSpeech = 8f;
    public string KwsModel = "sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01";
    public string Keywords = "keywords/gigaspeech.txt";
    public float KwsScore = 1.0f, KwsThreshold = 0.25f;
    public int KwsChunk = 16, KwsThreads = 1, KwsTrailingBlanks = 1, KwsMaxPaths = 4;
    public bool KwsInt8;
    public List<float> KwsSweep = [];
    public List<string> Vosk = [];
    public string VoskWords = "grammars/keywords.txt", VoskDecoysFile = "grammars/decoys.txt";
    public bool VoskDecoys, VoskNoGrammar, VoskVadGate;
    public int VoskPartialMs = 100;
    public string VoskUnk = "auto"; // garbage word of the grammar: auto-detect, none, or an explicit word
    public string? Whisper;
    public string WhisperLang = "auto";
    public int WhisperThreads = 4, WhisperActx, WhisperMaxTokens;
    public string? WhisperPrompt;
    public float VerifyPre = 1.5f, VerifyPost = 1.5f;

    public static Opt Parse(string[] a)
    {
        if (a.Length == 0) throw new ArgumentException("missing engine");
        var o = new Opt { Engine = a[0] };
        if (o.Engine is not ("vad" or "kws" or "vosk" or "whisper" or "asr" or "vocab" or "selftest"))
            throw new ArgumentException($"unknown engine '{a[0]}'");
        for (int i = 1; i < a.Length; i++)
        {
            string V() => ++i < a.Length ? a[i] : throw new ArgumentException($"{a[i - 1]} needs a value");
            float F() => float.Parse(V(), CultureInfo.InvariantCulture);
            int I() => int.Parse(V(), CultureInfo.InvariantCulture);
            switch (a[i])
            {
                case "--models": o.Models = V(); break;
                case "--chunk-ms": o.ChunkMs = I(); break;
                case "--realtime": o.Realtime = true; break;
                case "--lead-in": o.LeadIn = F(); break;
                case "--out": o.Out = V(); break;
                case "--match": o.Match = V(); break;
                case "--vad": o.Vad = true; break;
                case "--vad-threshold": o.VadThreshold = F(); break;
                case "--vad-min-silence": o.VadMinSilence = F(); break;
                case "--vad-min-speech": o.VadMinSpeech = F(); break;
                case "--vad-max-speech": o.VadMaxSpeech = F(); break;
                case "--kws-model": o.KwsModel = V(); break;
                case "--keywords": o.Keywords = V(); break;
                case "--kws-score": o.KwsScore = F(); break;
                case "--kws-threshold": o.KwsThreshold = F(); break;
                case "--kws-chunk": o.KwsChunk = I(); break;
                case "--kws-int8": o.KwsInt8 = true; break;
                case "--kws-threads": o.KwsThreads = I(); break;
                case "--kws-trailing-blanks": o.KwsTrailingBlanks = I(); break;
                case "--kws-max-paths": o.KwsMaxPaths = I(); break;
                case "--kws-sweep": o.KwsSweep = V().Split(',').Select(x => float.Parse(x, CultureInfo.InvariantCulture)).ToList(); break;
                case "--vosk": o.Vosk.Add(V()); break;
                case "--vosk-words": o.VoskWords = V(); break;
                case "--vosk-decoys": o.VoskDecoys = true; break;
                case "--vosk-decoys-file": o.VoskDecoysFile = V(); break;
                case "--vosk-no-grammar": o.VoskNoGrammar = true; break;
                case "--vosk-vad-gate": o.VoskVadGate = o.Vad = true; break;
                case "--vosk-partial-ms": o.VoskPartialMs = I(); break;
                case "--vosk-unk": o.VoskUnk = V(); break;
                case "--whisper": o.Whisper = V(); break;
                case "--whisper-lang": o.WhisperLang = V(); break;
                case "--whisper-threads": o.WhisperThreads = I(); break;
                case "--whisper-prompt": o.WhisperPrompt = V(); break;
                case "--whisper-actx": o.WhisperActx = I(); break;
                case "--whisper-max-tokens": o.WhisperMaxTokens = I(); break;
                case "--verify-pre": o.VerifyPre = F(); break;
                case "--verify-post": o.VerifyPost = F(); break;
                default:
                    if (a[i].StartsWith("--")) throw new ArgumentException($"unknown option {a[i]}");
                    o.Inputs.Add(a[i]);
                    break;
            }
        }
        if (o.ChunkMs <= 0) throw new ArgumentException("--chunk-ms must be positive");
        if (o.LeadIn < 0) throw new ArgumentException("--lead-in must not be negative");
        return o;
    }
}

static class Matcher
{
    // Latin: Patrick/Patric/Patrik/Patryk/Petrik/Petryk (+ Polish/Ukrainian endings);
    // Cyrillic: Петрик/Патрик/Патрік (+ endings). Rejects patrz, pattern, patriot, Petra, Петро, метрика...
    // No \b in front: Whisper sometimes glues the name to the previous word (tiny heard one clip as "Жена шпетрик.").
    public const string Default =
        @"p[ae]h?tt?r[iyíeę]{1,2}(?:ck|k|c)(?:a|u|iem|om|em|owi|ie|i)?\b" + "|" +
        @"п[еэаєі]тр[иіыїе]{1,2}к(?:а|у|ом|ові|е|и|ів)?\b";

    public static Regex Create(string? pattern) =>
        new(pattern ?? Default, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
}

sealed class FileResult
{
    public string Type => "file";
    public string File { get; init; } = "";
    public double Dur { get; set; }
    public List<Det> Detections { get; } = [];
    public List<Seg>? Vad { get; set; }
    public AsrOut? Asr { get; set; }        // engine asr: what the KWS transducer decodes without a keyword list
}

sealed class AsrOut
{
    public string Text { get; set; } = "";
    public string[] Tokens { get; set; } = [];
    public float[] Timestamps { get; set; } = [];
}

sealed class Det
{
    public string Src { get; set; } = "";   // kws | vosk:<model> | vosk-partial:<model> | whisper
    public string Kw { get; set; } = "";
    public double T { get; set; }            // audio time (s) at which the engine reported it
    public double? Start { get; set; }       // word span when the engine gives one
    public double? End { get; set; }
    public double? Score { get; set; }       // Vosk word confidence or Whisper segment probability; KWS has none
    public double? Thr { get; set; }         // KWS threshold of this pass (--kws-sweep only)
    public string? Text { get; set; }
    public Verify? Verify { get; set; }
}

sealed class Verify
{
    public bool Ok { get; set; }             // keyword regex matched the Whisper transcript of the window
    public string Text { get; set; } = "";
    public double? Prob { get; set; }
    public string? Lang { get; set; }
    public double DecisionT { get; set; }    // audio time when the verdict is ready: window end + compute
    public double Ms { get; set; }
}

sealed class Seg
{
    public double S { get; set; }
    public double E { get; set; }
    public string? Text { get; set; }
    public string? Lang { get; set; }
    public double? Ms { get; set; }
}
