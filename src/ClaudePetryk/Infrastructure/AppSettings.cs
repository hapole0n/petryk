using System.Text.Json;

namespace ClaudePetryk.Infrastructure;

/// <summary>User settings (%APPDATA%\ClaudePetryk\settings.json, camelCase keys).</summary>
public sealed partial class AppSettings
{
    /// <summary>MMDevice ID of the capture device; null = auto-detect the built-in microphone.</summary>
    public string? MicrophoneDeviceId { get; set; }
    public double KwsSensitivity { get; set; } = 0.5;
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
}
