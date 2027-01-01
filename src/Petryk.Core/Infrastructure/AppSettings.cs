using System.Text.Json;
using System.Text.Json.Serialization;

namespace Petryk.Infrastructure;

/// <summary>User settings (%APPDATA%\Petryk\settings.json, camelCase keys).</summary>
public sealed class AppSettings
{
    private int _kwsSensitivity = 5;

    /// <summary>The switch in the menu. Off: the microphone is closed and the speech models are not in memory, also after a restart.</summary>
    public bool MicrophoneOn { get; set; } = true;

    /// <summary>MMDevice ID of the capture device; null = auto-detect the built-in microphone.</summary>
    public string? MicrophoneDeviceId { get; set; }

    /// <summary>Wake-word sensitivity 1..10 (KWS threshold 0.55 - 0.05 x s); values outside are clamped.</summary>
    [JsonConverter(typeof(SensitivityConverter))]
    public int KwsSensitivity { get => _kwsSensitivity; set => _kwsSensitivity = Math.Clamp(value, 1, 10); }

    /// <summary>Folder under models\vosk with the Vosk recognizer: Ukrainian by default, vosk-model-small-ru-0.22 for a home that
    /// speaks Russian, "none" for the keyword spotter alone (English and Polish, about 190 MB less memory).</summary>
    public string VoskModel { get; set; } = "vosk-model-small-uk-v3-nano-beam10";

    public double FingerHoldSeconds { get; set; } = 3;
    public double FingerMaxSeconds { get; set; } = 60;
    public double FingerCooldownSeconds { get; set; } = 1;
    /// <summary>Debug only: keep the audio of the last trigger on disk. Off by default.</summary>
    public bool DebugSaveLastTrigger { get; set; }
    public int UsagePollSeconds { get; set; } = 150;
    public int StatuslineFreshSeconds { get; set; } = 180;
    public int StaleAfterMinutes { get; set; } = 15;
    public bool ShowLeftWord { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>
    /// Never throws. Missing file or keys give defaults, unknown keys are ignored. A corrupt file gives
    /// defaults and is copied to settings.json.corrupt first, so a later Save cannot destroy the user's edits.
    /// </summary>
    public static AppSettings Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? new AppSettings();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.Warn($"Settings file {path} is unreadable, using defaults: {e.Message}");
            if (e is JsonException)
                TryCopy(path, path + ".corrupt");
            return new AppSettings();
        }
    }

    /// <summary>Atomic: writes a temp file, flushes it to disk, then renames it over the old file.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, this, Json);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryCopy(string from, string to)
    {
        try { File.Copy(from, to, overwrite: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn($"Could not back up {from}: {e.Message}"); }
    }

    /// <summary>
    /// Phase 2 files stored the sensitivity as a fraction 0..1 (default 0.5): a fraction below 1 reads as round(1 + 9 v).
    /// A whole number is the 1..10 scale, so 1 stays the lowest setting. Like the other numbers (web defaults) it may be a
    /// numeric string; anything else makes the file corrupt.
    /// </summary>
    private sealed class SensitivityConverter : JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            double v = 0;
            if (reader.TokenType == JsonTokenType.Number)
                v = reader.GetDouble();
            else if (reader.TokenType != JsonTokenType.String || !double.TryParse(reader.GetString(), System.Globalization.NumberStyles.Float,
                         System.Globalization.CultureInfo.InvariantCulture, out v) || !double.IsFinite(v))
                throw new JsonException("kwsSensitivity must be a number");
            return (int)Math.Clamp(Math.Round(v < 1 ? 1 + 9 * v : v, MidpointRounding.AwayFromZero), 1, 10);
        }

        public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
}
