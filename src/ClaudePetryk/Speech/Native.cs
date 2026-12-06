using System.Runtime.InteropServices;

namespace ClaudePetryk.Speech;

/// <summary>
/// libvosk called directly (vosk_api.h of Vosk 0.3.38): the package's C# wrapper marshals strings as ANSI, which turns
/// Cyrillic into '?' on Windows (tools/kws-bench/ENGINES.md). Returned JSON pointers belong to the recognizer and stay valid
/// until its next call.
/// </summary>
internal static partial class VoskNative
{
    private const string Lib = "libvosk";

    [LibraryImport(Lib)] public static partial void vosk_set_log_level(int level);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint vosk_model_new(string path);
    [LibraryImport(Lib)] public static partial void vosk_model_free(nint model);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_new(nint model, float sampleRate);
    [LibraryImport(Lib)] public static partial void vosk_recognizer_free(nint recognizer);
    [LibraryImport(Lib)] public static partial void vosk_recognizer_set_words(nint recognizer, int words);

    /// <returns>1 = an utterance ended (read vosk_recognizer_result), 0 = decoding continues, -1 = error.</returns>
    [LibraryImport(Lib)] public static partial int vosk_recognizer_accept_waveform_s(nint recognizer, ReadOnlySpan<short> data, int length);

    [LibraryImport(Lib)] public static partial nint vosk_recognizer_result(nint recognizer);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_partial_result(nint recognizer);
    [LibraryImport(Lib)] public static partial nint vosk_recognizer_final_result(nint recognizer);
}

/// <summary>
/// The two sherpa-onnx C functions behind KeywordSpotter.GetResult: the C# wrapper copies the result into a new object on
/// every decode step (about 3 per second per spotter); reading the C struct's first field (const char *keyword) does not.
/// </summary>
internal static partial class SherpaNative
{
    private const string Lib = "sherpa-onnx-c-api";

    [LibraryImport(Lib)] public static partial nint SherpaOnnxGetKeywordResult(nint spotter, nint stream);
    [LibraryImport(Lib)] public static partial void SherpaOnnxDestroyKeywordResult(nint result);
}
