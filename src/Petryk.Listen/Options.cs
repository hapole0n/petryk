using System.Globalization;
using Petryk.Speech;

namespace Petryk.Listen;

/// <summary>The command line. <see cref="Parse"/> gives null and a message when it is wrong.</summary>
internal sealed record Options(IReadOnlyList<string> Files, string? Models, string? Vosk, int Sensitivity, bool Scores, bool Json, bool Realtime)
{
    public const string Usage = """
        usage: petryk-listen <wav or folder>... [options]
          --models DIR         speech models (default: $PETRYK_MODELS or the data folder of the widget)
          --vosk NAME|none     folder under models/vosk, or none for the keyword spotter alone
          --sensitivity 1-10   threshold of the spotter = 0.55 - 0.05 x sensitivity (default 5)
          --scores             highest threshold every word still passes, in steps of 0.02 (slow: 49 spotters)
          --json               JSON lines
          --realtime           one file at 1x speed through the pipeline thread, to measure CPU and memory
        WAV files are 16 kHz mono, 16-bit or float. tools/get-models.sh downloads the models.
        """;

    public static Options? Parse(string[] args, out string? error)
    {
        var inputs = new List<string>();
        string? models = null, vosk = null;
        var sensitivity = 5;
        bool scores = false, json = false, realtime = false;
        error = null;
        for (var i = 0; i < args.Length && error is null; i++)
        {
            var value = i + 1 < args.Length ? args[i + 1] : null;
            switch (args[i])
            {
                case "--json": json = true; break;
                case "--scores": scores = true; break;
                case "--realtime": realtime = true; break;
                case "--models" when value is not null: (models, i) = (value, i + 1); break;
                case "--vosk" when value is not null: (vosk, i) = (value, i + 1); break;
                case "--sensitivity" when int.TryParse(value, CultureInfo.InvariantCulture, out var s) && s is >= 1 and <= 10:
                    (sensitivity, i) = (s, i + 1);
                    break;
                case var a when a.StartsWith('-'): error = $"unknown or incomplete option {a}"; break;
                case var a: inputs.Add(a); break;
            }
        }
        error ??= inputs.Count == 0 ? "no files given" : inputs.FirstOrDefault(p => !Directory.Exists(p) && !File.Exists(p)) is { } missing ? $"not found: {missing}" : null;
        if (error is not null)
            return null;
        var files = inputs.SelectMany(p => Directory.Exists(p)
            ? Directory.GetFiles(p, "*.wav", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : (IEnumerable<string>)[p]).ToList();
        error = files.Count == 0 ? "no WAV files in the given folders" : realtime && files.Count != 1 ? "--realtime takes one file" : null;
        return error is null ? new Options(files, models, vosk, sensitivity, scores, json, realtime) : null;
    }
}
