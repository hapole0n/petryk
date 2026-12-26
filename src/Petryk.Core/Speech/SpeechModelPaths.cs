using System.Text;
using Petryk.Infrastructure;

namespace Petryk.Speech;

/// <summary>The speech model files the pipeline loads (docs/WAKE_WORD.md), all under <see cref="AppPaths.ModelsDir"/>.</summary>
/// <param name="VoskModelDir">Null = the keyword spotter works alone (<see cref="NoVosk"/>).</param>
public sealed record SpeechModelPaths(string KwsDir, string KeywordsFile, string VadModel, string? VoskModelDir)
{
    /// <summary>
    /// <see cref="AppSettings.VoskModel"/> for the spotter without Vosk: English and most of Polish, about 60 MB instead of 250,
    /// hardly any Ukrainian or Russian.
    /// </summary>
    public const string NoVosk = "none";

    public const string KwsModelName = "sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01";
    private const string Beam10 = "-beam10", NoKeywordsName = "petryk-no-keywords.txt";

    /// <summary>An empty keyword list for the spotter itself: each stream brings the keywords with its threshold (<see cref="KeywordEngine"/>).</summary>
    internal string NoKeywordsFile => Path.Combine(Path.GetDirectoryName(KeywordsFile)!, NoKeywordsName);

    /// <summary>
    /// Checks the default model folders and <see cref="AppSettings.VoskModel"/>; null with a problem text when something is
    /// missing or <see cref="AppSettings.VoskModel"/> is not a plain folder name. Writes the embedded keyword list to
    /// models\sherpa\petryk-keywords.txt when it is missing or different (UTF-8 without BOM: the native side wants a
    /// path) and the empty <see cref="NoKeywordsFile"/>, and creates the beam-10 copy of uk-v3-nano once (about 130 MB) when
    /// only the original is there, so call it off the UI thread.
    /// </summary>
    public static SpeechModelPaths? Locate(AppSettings settings, out string? problem) => Locate(settings, AppPaths.ModelsDir, out problem);

    internal static SpeechModelPaths? Locate(AppSettings settings, string modelsDir, out string? problem)
    {
        // A hand-edited settings.json must not point the loader, the beam-10 copy or its clean-up outside models\vosk.
        if (string.IsNullOrWhiteSpace(settings.VoskModel) || settings.VoskModel is "." or ".."
            || settings.VoskModel.AsSpan().IndexOfAny('/', '\\', ':') >= 0) // both separators and drives, on every system
        {
            problem = $"Speech model must be a folder name under models\\vosk: {settings.VoskModel}";
            return null;
        }
        try
        {
            var sherpa = Path.Combine(modelsDir, "sherpa");
            var kwsDir = Path.Combine(sherpa, KwsModelName);
            var tokens = Path.Combine(kwsDir, "tokens.txt");
            var vad = Path.Combine(sherpa, "silero_vad.onnx");
            var vosk = settings.VoskModel == NoVosk ? null : Path.Combine(modelsDir, "vosk", settings.VoskModel);
            if (vosk is not null && !Directory.Exists(vosk) && vosk.EndsWith(Beam10, StringComparison.Ordinal)
                && Directory.Exists(vosk[..^Beam10.Length]))
                CreateBeam10Copy(vosk[..^Beam10.Length], vosk);
            List<string> required = [KwsFile(kwsDir, "encoder") ?? Path.Combine(kwsDir, "encoder-*-chunk-16-*.onnx"),
                KwsFile(kwsDir, "decoder") ?? Path.Combine(kwsDir, "decoder-*-chunk-16-*.onnx"),
                KwsFile(kwsDir, "joiner") ?? Path.Combine(kwsDir, "joiner-*-chunk-16-*.onnx"),
                tokens, vad];
            if (vosk is not null)
                required.AddRange([Path.Combine(vosk, "am", "final.mdl"), Path.Combine(vosk, "conf", "model.conf")]);
            if (required.FirstOrDefault(f => !File.Exists(f)) is { } missing)
            {
                problem = $"Speech model missing: {missing}";
                return null;
            }
            var keywords = Path.Combine(sherpa, "petryk-keywords.txt");
            var text = WriteKeywords(keywords);
            var none = Path.Combine(sherpa, NoKeywordsName); // must exist and be empty: not even a line break (an empty keyword)
            if (!File.Exists(none) || new FileInfo(none).Length > 0)
                File.WriteAllBytes(none, []);
            if (UnknownTokens(text, tokens) is { } bad)
            {
                // The native side exits the process on an unknown token, so this must be caught here.
                problem = $"Keyword tokens not in {tokens}: {bad}";
                return null;
            }
            problem = null;
            return new SpeechModelPaths(kwsDir, keywords, vad, vosk);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problem = $"Speech models unreadable: {e.Message}";
            return null;
        }
    }

    /// <summary>The fp32 encoder, decoder or joiner for 16-frame chunks (0.32 s decode step), as the benchmark picked it.</summary>
    internal string KwsFile(string part) => KwsFile(KwsDir, part)!;

    private static string? KwsFile(string dir, string part) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, $"{part}-*-chunk-16-*.onnx").Order(StringComparer.Ordinal)
            .FirstOrDefault(f => !f.EndsWith(".int8.onnx", StringComparison.OrdinalIgnoreCase)) : null;

    /// <summary>Writes the embedded list (LF line ends, UTF-8 without BOM) unless the file already has exactly that; returns it.</summary>
    private static string WriteKeywords(string path)
    {
        using var stream = typeof(SpeechModelPaths).Assembly.GetManifestResourceStream("Petryk.Speech.keywords.txt")!;
        var text = new StreamReader(stream, Encoding.UTF8).ReadToEnd().Replace("\r\n", "\n");
        var bytes = new UTF8Encoding(false).GetBytes(text);
        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            var tmp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        return text;
    }

    /// <summary>Keyword tokens missing from tokens.txt (the benchmark's CheckTokens), or null when all are known.</summary>
    private static string? UnknownTokens(string keywords, string tokensFile)
    {
        var known = File.ReadLines(tokensFile).Select(l => l.Split(' ')[0]).ToHashSet(StringComparer.Ordinal);
        var bad = keywords.Split('\n').SelectMany(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(w => w[0] is not (':' or '#' or '@') && !known.Contains(w)).ToList();
        return bad.Count > 0 ? string.Join(' ', bad) : null;
    }

    /// <summary>The original model with --beam=10 in conf/model.conf: same recall, about half the CPU in speech (docs/WAKE_WORD.md).</summary>
    private static void CreateBeam10Copy(string source, string target)
    {
        Log.Info($"Creating {target} (beam 10) from {source}");
        var tmp = $"{target}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(tmp);
            foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(tmp, Path.GetRelativePath(source, dir)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(tmp, Path.GetRelativePath(source, file)));
            var conf = Path.Combine(tmp, "conf", "model.conf");
            var lines = File.ReadAllLines(conf).Select(l => l.StartsWith("--beam=", StringComparison.Ordinal) ? "--beam=10.0" : l);
            File.WriteAllText(conf, string.Join('\n', lines) + "\n"); // LF, like the shipped file
            Directory.Move(tmp, target);
        }
        catch
        {
            try { Directory.Delete(tmp, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
