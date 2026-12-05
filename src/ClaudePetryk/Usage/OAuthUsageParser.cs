using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudePetryk.Usage;

/// <summary>
/// Source B: body of GET https://api.anthropic.com/api/oauth/usage (undocumented). Reads both shapes:
/// new "limits":[{"kind":"session"|"weekly_all"|"weekly_scoped", "percent", "resets_at", "scope":{"model":{"display_name"}}}]
/// and old top-level windows {"utilization", "resets_at"} (five_hour, seven_day, seven_day_opus, extra_usage, ...).
/// limits[] wins for 5h/7d, old keys fill gaps. A null window is absent, never 0 %.
/// </summary>
public static partial class OAuthUsageParser
{
    /// <summary>
    /// Never throws. Null for garbage, an error body, or an unknown shape (none of five_hour, seven_day, limits: an empty
    /// snapshot would replace good data); a key that is present but null is fine. Invalid rows are skipped.
    /// </summary>
    public static UsageSnapshot? Parse(string json, DateTimeOffset fetchedAtUtc)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || JsonRead.Prop(root, "error").ValueKind == JsonValueKind.Object
                || !(root.TryGetProperty("five_hour", out _) || root.TryGetProperty("seven_day", out _) || root.TryGetProperty("limits", out _)))
                return null;

            UsageWindow? five = null, seven = null;
            var extra = new List<NamedUsageWindow>();
            var scopedModels = new List<string>(); // slugs of weekly_scoped models, to skip their old-shape twins

            if (JsonRead.Prop(root, "limits") is { ValueKind: JsonValueKind.Array } limits)
            {
                foreach (var row in limits.EnumerateArray())
                {
                    if (JsonRead.Number(row, "percent") is not { } pct || JsonRead.Str(row, "kind") is not { Length: > 0 } kind)
                        continue;
                    var window = new UsageWindow(pct, JsonRead.IsoDate(row, "resets_at"));
                    var model = JsonRead.Str(JsonRead.Prop(JsonRead.Prop(row, "scope"), "model"), "display_name");
                    switch (kind)
                    {
                        case "session":
                            five ??= window;
                            break;
                        case "weekly_all":
                            seven ??= window;
                            break;
                        case "weekly_scoped" when model is { Length: > 0 }:
                            extra.Add(new NamedUsageWindow("model:" + model, model, window));
                            scopedModels.Add(Slug(model));
                            break;
                        default: // future kinds are shown generically
                            extra.Add(new NamedUsageWindow(model is null ? $"limit:{kind}" : $"limit:{kind}:{model}", model ?? Humanize(kind), window));
                            break;
                    }
                }
            }

            foreach (var p in root.EnumerateObject())
            {
                // Old shape: any object with a numeric "utilization" is a window (extra_usage included).
                if (JsonRead.Number(p.Value, "utilization") is not { } used)
                    continue;
                var window = new UsageWindow(used, JsonRead.IsoDate(p.Value, "resets_at"));
                if (p.Name == "five_hour")
                    five ??= window;
                else if (p.Name == "seven_day")
                    seven ??= window;
                else if (!IsCoveredByScoped(p.Name, scopedModels))
                    extra.Add(new NamedUsageWindow(p.Name, Humanize(p.Name), window));
            }

            return new UsageSnapshot(five, seven, extra, fetchedAtUtc, UsageSource.OAuth);
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            return null;
        }
    }

    // "seven_day_opus" is the old twin of weekly_scoped "Opus" (also of "Claude Opus 4").
    private static bool IsCoveredByScoped(string key, List<string> scopedModels) =>
        key.StartsWith("seven_day_", StringComparison.Ordinal)
        && scopedModels.Any(m => $"_{m}_".Contains($"_{key["seven_day_".Length..]}_", StringComparison.Ordinal));

    private static string Slug(string s) => NonAlphanumeric().Replace(s.ToLowerInvariant(), "_").Trim('_');

    // "seven_day_oauth_apps" -> "Oauth apps", "extra_usage" -> "Extra usage", "spend_limit" -> "Spend limit"
    internal static string Humanize(string key)
    {
        var s = (key.StartsWith("seven_day_", StringComparison.Ordinal) ? key["seven_day_".Length..] : key).Replace('_', ' ').Trim();
        return s.Length == 0 ? key : char.ToUpperInvariant(s[0]) + s[1..];
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlphanumeric();
}
