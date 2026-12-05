using System.Text.Json;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Usage;

/// <summary>
/// Source A: %LOCALAPPDATA%\ClaudePetryk\statusline_rate_limits.json written by the status line tap.
/// Format: {"schema":1, "writer":"tap", "written_at":"ISO-8601", "rate_limits":{"five_hour":{"used_percentage":23.5,
/// "resets_at":1738425600}, "seven_day":{...}, "spend_limit":{...}}}: rate_limits is Claude Code's object, copied verbatim.
/// resets_at is Unix epoch seconds; every window is optional. Windows other than 5h/7d (spend_limit, future ones)
/// become extras for the details panel.
/// </summary>
public static class StatusLineCacheParser
{
    /// <summary>Never throws. Null for garbage, an unknown schema, or no usable timestamp.</summary>
    /// <param name="fileTimeUtc">Used as the fetch time when written_at is missing or invalid.</param>
    public static UsageSnapshot? Parse(string json, DateTimeOffset? fileTimeUtc = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            if (root.TryGetProperty("schema", out var schema) && !(schema.ValueKind == JsonValueKind.Number && schema.TryGetInt32(out var v) && v == 1))
                return null;

            var writtenAt = JsonRead.IsoDate(root, "written_at") ?? fileTimeUtc;
            if (writtenAt is null)
                return null;

            var limits = JsonRead.Prop(root, "rate_limits");
            var extra = new List<NamedUsageWindow>();
            if (limits.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in limits.EnumerateObject())
                {
                    if (p.Name is not ("five_hour" or "seven_day") && Window(p.Value) is { } w)
                        extra.Add(new NamedUsageWindow(p.Name, OAuthUsageParser.Humanize(p.Name), w));
                }
            }

            return new UsageSnapshot(Window(JsonRead.Prop(limits, "five_hour")), Window(JsonRead.Prop(limits, "seven_day")),
                extra, writtenAt.Value, UsageSource.StatusLine);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the cache file without blocking the tap's atomic rename. Status: Ok when written within
    /// <paramref name="freshFor"/>, ClaudeCodeNotSeen when missing or older, Error when unreadable.
    /// </summary>
    public static (UsageSnapshot? Snapshot, SourceStatus Status) ReadFile(string path, DateTimeOffset nowUtc, TimeSpan freshFor)
    {
        string json;
        DateTimeOffset fileTime;
        try
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs))
                json = reader.ReadToEnd();
            fileTime = new DateTimeOffset(File.GetLastWriteTimeUtc(path));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, SourceStatus.ClaudeCodeNotSeen);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Cannot read {path}: {e.Message}");
            return (null, SourceStatus.Error);
        }

        if (Parse(json, fileTime) is not { } snapshot)
        {
            Log.Warn($"Ignoring invalid status line cache {path}");
            return (null, SourceStatus.Error);
        }
        if (snapshot.FetchedAtUtc > nowUtc) // written while the clock was ahead: a future time would look fresh for ever
            snapshot = snapshot with { FetchedAtUtc = nowUtc };
        return (snapshot, nowUtc - snapshot.FetchedAtUtc <= freshFor ? SourceStatus.Ok : SourceStatus.ClaudeCodeNotSeen);
    }

    private static UsageWindow? Window(JsonElement e) =>
        JsonRead.Number(e, "used_percentage") is { } used ? new UsageWindow(used, EpochSeconds(e, "resets_at")) : null;

    private static DateTimeOffset? EpochSeconds(JsonElement e, string name) =>
        JsonRead.Number(e, name) is { } s && s is >= 0 and <= 253402300799 // DateTimeOffset.MaxValue
            ? DateTimeOffset.FromUnixTimeSeconds((long)s)
            : null;
}
