using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using SherpaOnnx;
using Whisper.net;
using static KwsBench.Program;

namespace KwsBench;

/// <summary>Holds the engines of one configuration and streams files through them chunk by chunk.</summary>
sealed class Bench : IDisposable
{
    const int Rate = 16000;
    readonly Opt o;
    readonly Regex match;
    readonly VadEngine? vad;
    readonly Kws? kws;
    readonly Asr? asr;
    readonly VoskEngine? vosk;
    readonly WhisperEngine? whisper;
    readonly History? hist;
    readonly VoskGate? gate;
    readonly Dictionary<(long, long), (Verify V, double Ms)> verifyCache = [];

    public int WhisperCalls => whisper?.Calls ?? 0;
    public double WhisperMs => whisper?.TotalMs ?? 0;

    public Bench(Opt o)
    {
        this.o = o;
        match = Matcher.Create(o.Match);
        if (o.Engine is "vad" or "whisper" || o.Vad) vad = new VadEngine(o);
        if (o.Engine == "kws") kws = new Kws(o);
        if (o.Engine == "asr") asr = new Asr(o);
        // kws + --vosk runs both in one process: the resource numbers of a combined pipeline.
        if (o.Engine is "vosk" or "vocab" || (o.Engine == "kws" && o.Vosk.Count > 0)) vosk = new VoskEngine(o, match);
        if (vosk != null && o.VoskVadGate) gate = new VoskGate(vosk, vad ?? throw new ArgumentException("--vosk-vad-gate needs --vad"));
        if (o.Engine is "kws" or "vosk" or "whisper" && o.Whisper != null) whisper = new WhisperEngine(o);
        if (o.Engine == "whisper" && whisper == null) throw new ArgumentException("engine whisper needs --whisper FILE.bin");
        // Verifier needs recent audio: the window around the anchor plus slack for late Vosk finals.
        if (whisper != null && o.Engine != "whisper") hist = new History(o.VerifyPre + o.VerifyPost + 6);
    }

    public void PrintVocab() => vosk!.PrintVocab();

    public async Task<FileResult> RunFile(string path)
    {
        using var wav = new WavReader(path);
        var r = new FileResult { File = path };
        int n = Rate * o.ChunkMs / 1000;
        var f = new float[n];
        var s = new short[n];
        var pending = new List<Det>();
        verifyCache.Clear();
        hist?.Reset();
        kws?.Begin(); vosk?.Begin(); vad?.Begin(o.LeadIn); asr?.Begin(); gate?.Reset();
        // --lead-in: silence before the file, so streaming models are warm at the first word like on a live
        // microphone. pos counts file samples, so it is negative during the lead-in and all times stay file-relative.
        long pos = -(long)(o.LeadIn * Rate);
        vosk?.Seek(pos / (double)Rate);
        var sw = Stopwatch.StartNew();
        int len, chunk = 0;
        while (true)
        {
            bool lead = pos < 0;
            if (lead) { len = (int)Math.Min(n, -pos); Array.Clear(f); Array.Clear(s); }
            else if ((len = wav.Read(f, s)) <= 0) break;
            if (o.Realtime) // pace the feed like a live microphone (Thread.Sleep, no spinning)
            {
                long wait = (long)chunk * o.ChunkMs - sw.ElapsedMilliseconds;
                if (wait > 0) Thread.Sleep((int)wait);
            }
            chunk++;
            var fc = len == n ? f : f[..len];
            var sc = len == n ? s : s[..len];
            pos += len;
            double t = (double)pos / Rate;
            if (!lead) hist?.Push(fc); // the verifier's sample indices are file-relative
            int before = r.Detections.Count;
            kws?.Feed(fc, t, r.Detections);
            asr?.Feed(fc);
            if (vad != null) foreach (var seg in vad.Feed(fc)) await OnSegment(seg, t, r);
            if (gate != null) gate.Step(sc, pos, t, r.Detections);
            else vosk?.Feed(sc, t, r.Detections);
            if (hist != null)
            {
                pending.AddRange(r.Detections.Skip(before));
                await VerifyDue(pending, pos, flush: false);
            }
        }
        r.Dur = R((double)pos / Rate);
        int beforeEnd = r.Detections.Count;
        kws?.End(r.Dur, r.Detections);
        if (asr != null) r.Asr = asr.End();
        vosk?.End(r.Dur, r.Detections);
        if (vad != null) foreach (var seg in vad.End()) await OnSegment(seg, r.Dur, r);
        if (hist != null)
        {
            pending.AddRange(r.Detections.Skip(beforeEnd));
            await VerifyDue(pending, pos, flush: true);
        }
        r.Detections.Sort((a, b) => a.T.CompareTo(b.T));
        return r;
    }

    async Task OnSegment(VadEngine.Segment seg, double t, FileResult r)
    {
        var rec = new Seg { S = R(seg.Start), E = R(seg.End) };
        (r.Vad ??= []).Add(rec);
        if (o.Engine != "whisper") return;
        // Silero sometimes returns segments far longer than --vad-max-speech (27 s seen); Whisper ignores audio past
        // its audio context, so long segments go in windows of max-speech seconds with 1 s overlap.
        int win = (int)(o.VadMaxSpeech * Rate), hop = win - Rate;
        var texts = new List<string>();
        double total = 0;
        for (int off = 0; off < seg.Samples.Length; off += hop)
        {
            var piece = seg.Samples.AsSpan(off, Math.Min(win, seg.Samples.Length - off)).ToArray();
            var (segs, ms) = await whisper!.Run(piece);
            total += ms;
            texts.Add(string.Concat(segs.Select(x => x.Text)).Trim());
            rec.Lang ??= segs.FirstOrDefault()?.Language;
            double s0 = seg.Start + (double)off / Rate;
            foreach (var x in segs)
                foreach (Match m in match.Matches(x.Text))
                    r.Detections.Add(new Det
                    {
                        Src = "whisper", Kw = m.Value, T = R(t + total / 1000), Text = x.Text.Trim(), Score = R(x.Probability),
                        Start = R(s0 + x.Start.TotalSeconds), End = R(s0 + x.End.TotalSeconds),
                    });
            if (off + win >= seg.Samples.Length) break;
        }
        rec.Text = string.Join(" | ", texts);
        rec.Ms = R(total, 0);
    }

    /// <summary>Runs Whisper on [anchor - pre, anchor + post] once the stream has reached the window end.</summary>
    async Task VerifyDue(List<Det> pending, long pos, bool flush)
    {
        for (int k = 0; k < pending.Count; k++)
        {
            var d = pending[k];
            double anchor = d.End ?? d.T;
            long to = (long)((anchor + o.VerifyPost) * Rate), from = (long)((anchor - o.VerifyPre) * Rate);
            if (!flush && pos < to) continue;
            var key = (from / 160, to / 160);
            if (!verifyCache.TryGetValue(key, out var hit))
            {
                var (segs, ms) = await whisper!.Run(hist!.Get(from, to));
                var text = string.Concat(segs.Select(x => x.Text)).Trim();
                var matched = segs.Where(x => match.IsMatch(x.Text)).ToList();
                hit = (new Verify
                {
                    Ok = matched.Count > 0, Text = text, Lang = segs.FirstOrDefault()?.Language,
                    Prob = matched.Count > 0 ? R(matched.Max(x => x.Probability)) : null, Ms = R(ms, 0),
                }, ms);
                verifyCache[key] = hit;
            }
            d.Verify = new Verify
            {
                Ok = hit.V.Ok, Text = hit.V.Text, Lang = hit.V.Lang, Prob = hit.V.Prob, Ms = hit.V.Ms,
                DecisionT = R((double)pos / Rate + hit.Ms / 1000),
            };
            pending.RemoveAt(k--);
        }
    }

    public void Dispose()
    {
        vad?.Dispose(); kws?.Dispose(); vosk?.Dispose(); whisper?.Dispose(); asr?.Dispose();
    }
}

static class Paths
{
    public static string Model(string models, string engine, string name)
    {
        var p = Directory.Exists(name) || File.Exists(name) ? name : Path.Combine(models, engine, name);
        return Directory.Exists(p) || File.Exists(p) ? p : throw new ArgumentException($"model not found: {p}");
    }
}

/// <summary>Last few seconds of audio, so the verifier can cut a window without keeping the whole file.</summary>
sealed class History(double seconds)
{
    readonly float[] buf = new float[(int)(seconds * 16000)];
    long end;

    public void Reset() => end = 0;
    public void Push(float[] x) { foreach (var v in x) buf[end++ % buf.Length] = v; }

    public float[] Get(long from, long to)
    {
        from = Math.Max(from, Math.Max(0, end - buf.Length));
        to = Math.Min(to, end);
        var r = new float[Math.Max(0, to - from)];
        for (long i = from; i < to; i++) r[i - from] = buf[i % buf.Length];
        return r;
    }
}

/// <summary>Silero VAD from sherpa-onnx; yields finished speech segments.</summary>
sealed class VadEngine : IDisposable
{
    public readonly record struct Segment(double Start, double End, float[] Samples);
    readonly VoiceActivityDetector vad;

    public VadEngine(Opt o)
    {
        var c = new VadModelConfig();
        c.SileroVad.Model = Paths.Model(o.Models, "sherpa", "silero_vad.onnx");
        c.SileroVad.Threshold = o.VadThreshold;
        c.SileroVad.MinSilenceDuration = o.VadMinSilence;
        c.SileroVad.MinSpeechDuration = o.VadMinSpeech;
        c.SileroVad.MaxSpeechDuration = o.VadMaxSpeech;
        c.SileroVad.WindowSize = 512;
        c.SampleRate = 16000;
        c.NumThreads = 1;
        c.Provider = "cpu";
        c.Debug = 0;
        vad = new VoiceActivityDetector(c, 60);
    }

    double lead; // seconds of lead-in silence before the file: segment times are shifted back by it

    public void Begin(double leadIn) // Reset also restarts segment start times at 0 (checked in the smoke test)
    {
        vad.Reset();
        lead = leadIn;
    }

    public bool Speech => vad.IsSpeechDetected();

    public List<Segment> Feed(float[] chunk)
    {
        vad.AcceptWaveform(chunk);
        return Drain();
    }

    public List<Segment> End()
    {
        vad.Flush();
        return Drain();
    }

    List<Segment> Drain()
    {
        var r = new List<Segment>();
        while (!vad.IsEmpty())
        {
            var s = vad.Front();
            var x = s.Samples;
            double start = s.Start / 16000.0 - lead;
            r.Add(new Segment(start, start + x.Length / 16000.0, x));
            vad.Pop();
        }
        return r;
    }

    public void Dispose() => vad.Dispose();
}

/// <summary>sherpa-onnx streaming keyword spotter; one spotter per threshold with --kws-sweep.</summary>
sealed class Kws : IDisposable
{
    readonly List<(KeywordSpotter Spotter, float? Thr)> spotters = [];
    readonly List<OnlineStream> streams = [];
    readonly List<string> temp = [];

    public Kws(Opt o)
    {
        var dir = Paths.Model(o.Models, "sherpa", o.KwsModel);
        var tokens = Path.Combine(dir, "tokens.txt");
        var lines = File.ReadAllLines(o.Keywords);
        CheckTokens(lines, tokens, o.Keywords);
        var passes = o.KwsSweep.Count > 0 ? o.KwsSweep.Select(x => (float?)x).ToList() : [null];
        foreach (var thr in passes)
        {
            var c = new KeywordSpotterConfig();
            c.FeatConfig.SampleRate = 16000;
            c.FeatConfig.FeatureDim = 80;
            c.ModelConfig.Transducer.Encoder = Pick(dir, "encoder", o);
            c.ModelConfig.Transducer.Decoder = Pick(dir, "decoder", o);
            c.ModelConfig.Transducer.Joiner = Pick(dir, "joiner", o);
            c.ModelConfig.Tokens = tokens;
            c.ModelConfig.Provider = "cpu";
            c.ModelConfig.NumThreads = o.KwsThreads;
            c.ModelConfig.Debug = 0;
            c.MaxActivePaths = o.KwsMaxPaths;
            c.NumTrailingBlanks = o.KwsTrailingBlanks;
            c.KeywordsScore = o.KwsScore;
            c.KeywordsThreshold = thr ?? o.KwsThreshold;
            c.KeywordsFile = o.Keywords;
            if (thr is float v)
            {
                // KeywordsBuf is marshalled as ANSI on Windows and would break the BPE '▁' tokens; use a UTF-8 file.
                c.KeywordsFile = Path.Combine(Path.GetTempPath(), $"kwsbench-{Environment.ProcessId}-{v:0.###}.txt");
                File.WriteAllLines(c.KeywordsFile, lines.Where(l => l.Trim().Length > 0).Select(l => WithThreshold(l, v)));
                temp.Add(c.KeywordsFile);
            }
            spotters.Add((new KeywordSpotter(c), thr));
        }
        Console.Error.WriteLine($"kws: {Path.GetFileName(Pick(dir, "encoder", o))}, {Path.GetFileName(Pick(dir, "decoder", o))}, {Path.GetFileName(Pick(dir, "joiner", o))}, {o.Keywords}");
    }

    /// <summary>Drops any per-keyword '#threshold' and appends the sweep value.</summary>
    public static string WithThreshold(string line, float thr) =>
        string.Join(' ', line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !w.StartsWith('#'))
            .Append(FormattableString.Invariant($"#{thr:0.###}")));

    static void CheckTokens(string[] lines, string tokensFile, string keywordsFile)
    {
        // Unknown tokens make the native side fail without a useful message, so check them here.
        var known = File.ReadLines(tokensFile).Select(l => l.Split(' ')[0]).ToHashSet();
        var bad = lines.Select((l, i) => (i, l.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w[0] is not (':' or '#' or '@') && !known.Contains(w)).ToList()))
            .Where(x => x.Item2.Count > 0).Select(x => $"line {x.i + 1}: {string.Join(' ', x.Item2)}").ToList();
        if (bad.Count > 0) throw new ArgumentException($"{keywordsFile}: tokens not in {tokensFile}: {string.Join("; ", bad)}");
    }

    internal static string Pick(string dir, string part, Opt o)
    {
        var all = Directory.GetFiles(dir, $"{part}-*-chunk-{o.KwsChunk}-*.onnx");
        var i8 = all.FirstOrDefault(f => f.EndsWith(".int8.onnx"));
        var fp = all.FirstOrDefault(f => !f.EndsWith(".int8.onnx"));
        return (o.KwsInt8 ? i8 ?? fp : fp ?? i8) ?? throw new ArgumentException($"no {part} for chunk {o.KwsChunk} in {dir}");
    }

    public void Begin()
    {
        foreach (var (k, _) in spotters) streams.Add(k.CreateStream());
    }

    public void Feed(float[] chunk, double t, List<Det> dets)
    {
        for (int i = 0; i < spotters.Count; i++)
        {
            streams[i].AcceptWaveform(16000, chunk);
            Drain(i, t, dets);
        }
    }

    public void End(double t, List<Det> dets)
    {
        var tail = new float[8000]; // 0.5 s of silence pushes the last frames through the encoder
        for (int i = 0; i < spotters.Count; i++)
        {
            streams[i].AcceptWaveform(16000, tail);
            streams[i].InputFinished();
            Drain(i, t + 0.5, dets);
            streams[i].Dispose();
        }
        streams.Clear();
    }

    void Drain(int i, double t, List<Det> dets)
    {
        var (k, thr) = spotters[i];
        var s = streams[i];
        while (k.IsReady(s))
        {
            k.Decode(s);
            var kw = k.GetResult(s).Keyword;
            if (string.IsNullOrEmpty(kw)) continue;
            k.Reset(s); // required right after every detection
            dets.Add(new Det { Src = "kws", Kw = kw, T = R(t), Thr = thr is float v ? R(v) : null });
        }
    }

    public void Dispose()
    {
        foreach (var s in streams) s.Dispose();
        foreach (var (k, _) in spotters) k.Dispose();
        foreach (var f in temp) File.Delete(f);
    }
}

/// <summary>The KWS transducer as a plain streaming recognizer (beam search, no keyword list): shows which tokens
/// the model hears for a name, to pick keyword spellings from data instead of guessing.</summary>
sealed class Asr : IDisposable
{
    readonly OnlineRecognizer rec;
    OnlineStream? s;

    public Asr(Opt o)
    {
        var dir = Paths.Model(o.Models, "sherpa", o.KwsModel);
        var c = new OnlineRecognizerConfig();
        c.FeatConfig.SampleRate = 16000;
        c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Transducer.Encoder = Kws.Pick(dir, "encoder", o);
        c.ModelConfig.Transducer.Decoder = Kws.Pick(dir, "decoder", o);
        c.ModelConfig.Transducer.Joiner = Kws.Pick(dir, "joiner", o);
        c.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
        c.ModelConfig.Provider = "cpu";
        c.ModelConfig.NumThreads = 1;
        c.DecodingMethod = "modified_beam_search";
        c.MaxActivePaths = o.KwsMaxPaths;
        c.EnableEndpoint = 0;
        rec = new OnlineRecognizer(c);
    }

    public void Begin() => s = rec.CreateStream();

    public void Feed(float[] chunk)
    {
        s!.AcceptWaveform(16000, chunk);
        while (rec.IsReady(s)) rec.Decode(s);
    }

    public AsrOut End()
    {
        s!.AcceptWaveform(16000, new float[8000]);
        s.InputFinished();
        while (rec.IsReady(s)) rec.Decode(s);
        var r = rec.GetResult(s);
        s.Dispose();
        s = null;
        return new AsrOut { Text = r.Text, Tokens = r.Tokens, Timestamps = r.Timestamps.Select(x => (float)R(x, 2)).ToArray() };
    }

    public void Dispose() { s?.Dispose(); rec.Dispose(); }
}

/// <summary>libvosk called directly: the Vosk 0.3.38 C# wrapper marshals strings as ANSI, which turns Cyrillic
/// grammar words into '?' (and best-fits Polish letters) on Windows. The NuGet package still ships the DLLs.</summary>
static partial class VoskNative
{
    const string Lib = "libvosk";
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint vosk_model_new(string path);
    [LibraryImport(Lib)] public static partial void vosk_model_free(nint model);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial int vosk_model_find_word(nint model, string word);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_new(nint model, float rate);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint vosk_recognizer_new_grm(nint model, float rate, string grammar);
    [LibraryImport(Lib)] public static partial void vosk_recognizer_free(nint rec);
    [LibraryImport(Lib)] public static partial void vosk_recognizer_set_words(nint rec, int words);
    [LibraryImport(Lib)] public static partial int vosk_recognizer_accept_waveform_s(nint rec, short[] data, int len);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_result(nint rec);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_partial_result(nint rec);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_final_result(nint rec);
    [LibraryImport(Lib)] public static partial void vosk_set_log_level(int level);

    public static string Str(nint p) => Marshal.PtrToStringUTF8(p) ?? "";
}

/// <summary>Vosk recognizers (one per model) with a keyword grammar; text is matched with the keyword regex.</summary>
sealed class VoskEngine : IDisposable
{
    sealed class M
    {
        public required string Name;
        public required nint Model;
        public string? Grammar;
        public List<string> Kw = [], KwMissing = [], Decoy = [], DecoyMissing = [];
        public nint Rec;
        public int PartialHits;
    }

    readonly List<M> models = [];
    readonly Regex match;
    readonly int partialEvery;
    int chunks;
    long fed;       // samples given to the recognizers in this file
    double offset;  // file time - recognizer time; changes only when a VAD gate skips audio

    public VoskEngine(Opt o, Regex match)
    {
        this.match = match;
        partialEvery = o.VoskPartialMs > 0 ? Math.Max(1, o.VoskPartialMs / o.ChunkMs) : 0;
        VoskNative.vosk_set_log_level(-1);
        var names = o.Vosk.Count > 0 ? o.Vosk
            : o.Engine == "vocab" ? Directory.GetDirectories(Path.Combine(o.Models, "vosk")).ToList()
            : throw new ArgumentException("engine vosk needs --vosk MODEL");
        var words = ReadList(o.VoskWords);
        var decoys = o.VoskDecoys || o.Engine == "vocab" ? ReadList(o.VoskDecoysFile) : [];
        foreach (var name in names)
        {
            var dir = Paths.Model(o.Models, "vosk", name);
            var handle = VoskNative.vosk_model_new(dir);
            if (handle == 0) throw new ArgumentException($"vosk could not load {dir}");
            var m = new M { Name = Path.GetFileName(dir.TrimEnd('\\', '/')), Model = handle };
            models.Add(m);
            foreach (var w in words) (VoskNative.vosk_model_find_word(handle, w) >= 0 ? m.Kw : m.KwMissing).Add(w);
            foreach (var w in decoys) (VoskNative.vosk_model_find_word(handle, w) >= 0 ? m.Decoy : m.DecoyMissing).Add(w);
            if (m.Kw.Count == 0 && o.Engine == "vosk") throw new ArgumentException($"{m.Name}: no keyword form is in the vocabulary");
            // The garbage word is "[unk]" in most models but "<UNK>" in the Ukrainian v3 ones.
            var unk = (o.VoskUnk == "auto" ? ["[unk]", "<UNK>", "<unk>"] : new[] { o.VoskUnk }).FirstOrDefault(w => VoskNative.vosk_model_find_word(handle, w) >= 0);
            if (unk is null) Console.Error.WriteLine($"{m.Name}: no unknown-word symbol, the grammar has no garbage entry");
            if (!o.VoskNoGrammar)
                m.Grammar = JsonSerializer.Serialize(m.Kw.Concat(o.VoskDecoys ? m.Decoy : []).Concat(unk is null ? [] : [unk]), Json);
            if (o.Engine == "vosk" && m.KwMissing.Count > 0)
                Console.Error.WriteLine($"{m.Name}: not in vocabulary, left out of the grammar: {string.Join(", ", m.KwMissing)}");
        }
    }

    static List<string> ReadList(string path) =>
        File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();

    public void PrintVocab()
    {
        foreach (var m in models)
        {
            Console.WriteLine($"{m.Name}");
            Console.WriteLine($"  keywords present: {string.Join(", ", m.Kw)}");
            Console.WriteLine($"  keywords missing: {string.Join(", ", m.KwMissing)}");
            Console.WriteLine($"  decoys present:   {string.Join(", ", m.Decoy)}");
            Console.WriteLine($"  decoys missing:   {string.Join(", ", m.DecoyMissing)}");
        }
    }

    public void Begin()
    {
        chunks = 0;
        fed = 0;
        offset = 0;
        foreach (var m in models)
        {
            m.Rec = m.Grammar is null ? VoskNative.vosk_recognizer_new(m.Model, 16000f) : VoskNative.vosk_recognizer_new_grm(m.Model, 16000f, m.Grammar);
            if (m.Rec == 0) throw new InvalidOperationException($"{m.Name}: vosk could not create a recognizer");
            VoskNative.vosk_recognizer_set_words(m.Rec, 1);
            m.PartialHits = 0;
        }
    }

    /// <summary>The next audio fed starts at file time <paramref name="fileT"/> (VAD gate opening).</summary>
    public void Seek(double fileT) => offset = fileT - fed / 16000.0;

    /// <summary>Ends the current utterance without freeing the recognizers (VAD gate closing).</summary>
    public void Flush(double t, List<Det> dets)
    {
        foreach (var m in models) Final(m, VoskNative.Str(VoskNative.vosk_recognizer_final_result(m.Rec)), t, dets);
    }

    public void Feed(short[] chunk, double t, List<Det> dets)
    {
        fed += chunk.Length;
        bool partial = partialEvery > 0 && ++chunks % partialEvery == 0;
        foreach (var m in models)
        {
            int r = VoskNative.vosk_recognizer_accept_waveform_s(m.Rec, chunk, chunk.Length);
            if (r < 0) throw new InvalidOperationException($"{m.Name}: vosk failed to decode");
            if (r > 0) Final(m, VoskNative.Str(VoskNative.vosk_recognizer_result(m.Rec)), t, dets);
            else if (partial) Partial(m, VoskNative.Str(VoskNative.vosk_recognizer_partial_result(m.Rec)), t, dets);
        }
    }

    public void End(double t, List<Det> dets)
    {
        foreach (var m in models)
        {
            Final(m, VoskNative.Str(VoskNative.vosk_recognizer_final_result(m.Rec)), t, dets);
            VoskNative.vosk_recognizer_free(m.Rec);
            m.Rec = 0;
        }
    }

    void Final(M m, string json, double t, List<Det> dets)
    {
        m.PartialHits = 0;
        using var d = JsonDocument.Parse(json);
        if (!d.RootElement.TryGetProperty("result", out var words)) return;
        foreach (var w in words.EnumerateArray())
        {
            var word = w.GetProperty("word").GetString() ?? "";
            if (!match.IsMatch(word)) continue;
            dets.Add(new Det
            {
                Src = "vosk:" + m.Name, Kw = word, T = R(t), Score = R(w.GetProperty("conf").GetDouble()),
                Start = R(w.GetProperty("start").GetDouble() + offset), End = R(w.GetProperty("end").GetDouble() + offset),
            });
        }
    }

    // Partial results arrive long before the utterance-final result; report the first time each hit shows up.
    void Partial(M m, string json, double t, List<Det> dets)
    {
        using var d = JsonDocument.Parse(json);
        var text = d.RootElement.TryGetProperty("partial", out var p) ? p.GetString() ?? "" : "";
        var hits = match.Matches(text);
        for (int i = m.PartialHits; i < hits.Count; i++)
            dets.Add(new Det { Src = "vosk-partial:" + m.Name, Kw = hits[i].Value, T = R(t), Text = text });
        m.PartialHits = Math.Max(m.PartialHits, hits.Count);
    }

    public void Dispose()
    {
        foreach (var m in models)
        {
            if (m.Rec != 0) VoskNative.vosk_recognizer_free(m.Rec);
            VoskNative.vosk_model_free(m.Model);
        }
    }
}

/// <summary>Feeds Vosk only while Silero VAD hears speech, the way the app would run a costly recognizer:
/// 0.5 s of pre-roll when speech starts, 0.3 s of hangover after VAD reports silence, then the utterance is flushed.</summary>
sealed class VoskGate(VoskEngine vosk, VadEngine vad)
{
    const int PreRoll = 8000, Hangover = 4800;
    readonly Queue<short[]> pre = new();
    int preLen, quiet;
    bool open;

    public void Reset() { pre.Clear(); preLen = 0; quiet = 0; open = false; }

    public void Step(short[] chunk, long pos, double t, List<Det> dets)
    {
        bool speech = vad.Speech;
        if (!open && speech)
        {
            open = true;
            quiet = 0;
            vosk.Seek((double)(pos - chunk.Length - preLen) / 16000);
            foreach (var c in pre) vosk.Feed(c, t, dets);
            pre.Clear();
            preLen = 0;
        }
        if (open)
        {
            vosk.Feed(chunk, t, dets);
            quiet = speech ? 0 : quiet + chunk.Length;
            if (quiet >= Hangover) { vosk.Flush(t, dets); open = false; }
            return;
        }
        pre.Enqueue(chunk.ToArray()); // the caller reuses its buffer
        preLen += chunk.Length;
        while (preLen - pre.Peek().Length >= PreRoll) preLen -= pre.Dequeue().Length;
    }
}

/// <summary>whisper.cpp through Whisper.net, CPU only.</summary>
sealed class WhisperEngine : IDisposable
{
    const int MinSamples = 16000 + 1600; // whisper.cpp returns nothing for input shorter than 1 s
    readonly WhisperFactory factory;
    readonly WhisperProcessor proc;
    readonly string[]? candidates; // --whisper-lang pl,uk,ru,en: detect among these only
    public int Calls;
    public double TotalMs;

    public WhisperEngine(Opt o)
    {
        var path = Paths.Model(o.Models, "whisper", o.Whisper!);
        factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = false });
        var b = factory.CreateBuilder().WithThreads(o.WhisperThreads).WithNoContext().WithProbabilities();
        if (o.WhisperLang.Contains(',')) candidates = o.WhisperLang.Split(',', StringSplitOptions.TrimEntries);
        b = o.WhisperLang == "auto" ? b.WithLanguageDetection() : b.WithLanguage(candidates?[0] ?? o.WhisperLang);
        if (!string.IsNullOrEmpty(o.WhisperPrompt)) b = b.WithPrompt(o.WhisperPrompt);
        if (o.WhisperActx > 0) b = b.WithAudioContextSize(o.WhisperActx);
        // One segment with a token cap stops the repetition loops Whisper falls into on short noisy windows.
        if (o.WhisperMaxTokens > 0) b = b.WithSingleSegment().WithMaxTokensPerSegment(o.WhisperMaxTokens);
        proc = b.Build();
        Console.Error.WriteLine($"whisper: {Path.GetFileName(path)}, {WhisperFactory.GetRuntimeInfo()?.Trim()}");
    }

    public async Task<(List<SegmentData> Segs, double Ms)> Run(float[] samples)
    {
        if (samples.Length < MinSamples) Array.Resize(ref samples, MinSamples);
        var sw = Stopwatch.StartNew();
        // Free auto-detection on short clips sometimes picks Korean or Japanese; a candidate list avoids that.
        if (candidates != null) proc.ChangeLanguage(proc.DetectLanguageWithProbability(samples, candidates).Item1 ?? candidates[0]);
        var segs = new List<SegmentData>();
        await foreach (var s in proc.ProcessAsync(samples)) segs.Add(s);
        double ms = sw.Elapsed.TotalMilliseconds;
        Calls++;
        TotalMs += ms;
        return (segs, ms);
    }

    public void Dispose()
    {
        proc.Dispose();
        factory.Dispose();
    }
}
