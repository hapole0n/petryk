using System.Globalization;

namespace ClaudePetryk.Usage;

/// <summary>Display strings. Culture-independent on purpose: English day names and a 24-hour clock everywhere.</summary>
public static class UsageFormatter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>"42%", or "≈100%" for an assumed reset.</summary>
    public static string Percent(WindowView w) => $"{(w.IsAssumedReset ? "≈" : "")}{w.LeftPct}%";

    /// <summary>Taskbar reset time: "18:40" for 5h, "Thu 09:00" otherwise, "≈" prefix when assumed, "" when unknown.</summary>
    public static string ResetShort(WindowView w, TimeZoneInfo tz) =>
        w.ResetsAtUtc is { } r
            ? (w.IsAssumedReset ? "≈" : "") + LocalReset(r, tz).ToString(w.Key == "five_hour" ? "HH:mm" : "ddd HH:mm", Inv)
            : "";

    /// <summary>A reset time for display: local, rounded to the nearest minute (the API sends 04:59:59.65 for a 05:00 reset).</summary>
    public static DateTimeOffset LocalReset(DateTimeOffset resetUtc, TimeZoneInfo tz) => TimeZoneInfo.ConvertTime(resetUtc.AddSeconds(30), tz);

    /// <summary>"in 2 h 13 min", "in 3 d 4 h", "in &lt;1 min".</summary>
    public static string Countdown(TimeSpan t) => t < TimeSpan.FromMinutes(1) ? "in <1 min" : "in " + Duration(t);

    /// <summary>"just now", "3 min ago", "2 h 5 min ago".</summary>
    public static string Ago(TimeSpan t) => t < TimeSpan.FromMinutes(1) ? "just now" : Duration(t) + " ago";

    public static string SourceName(UsageSource? source) => source switch
    {
        UsageSource.StatusLine => "Claude Code status line",
        UsageSource.OAuth => "Claude usage API",
        UsageSource.Demo => "demo data",
        _ => "no source",
    };

    /// <summary>Narrow taskbar mode: "5h 42% · 7d 69%".</summary>
    public static string Compact(UsageView v)
    {
        var parts = Main(v).Select(w => $"{w.Label} {Percent(w)}").ToList();
        return parts.Count > 0 ? string.Join(" · ", parts) : "no data";
    }

    /// <summary>Panel line for one window: "42% left · resets Thu 11 Dec 18:40 (in 2 h 13 min)".</summary>
    public static string Describe(WindowView w, UsageView v)
    {
        var left = $"{Percent(w)} left";
        if (w.ResetsAtUtc is not { } r)
            return w.IsAssumedReset ? left + " · window has reset, next reset time unknown" : left;
        var local = LocalReset(r, v.TimeZone).ToString("ddd d MMM HH:mm", Inv);
        return $"{left} · resets {(w.IsAssumedReset ? "≈" : "")}{local} ({Countdown(r - v.NowUtc)})";
    }

    /// <summary>Hover text: a line per taskbar window, then "... · updated N min ago", then the stale reason.</summary>
    public static string Tooltip(UsageView v)
    {
        var lines = new List<string> { "Claude usage left" };
        foreach (var w in Main(v))
        {
            var reset = ResetShort(w, v.TimeZone);
            lines.Add($"{w.Label}: {Percent(w)} left" + (reset.Length > 0 ? $", resets {reset}" : ""));
        }
        lines.Add(v.UpdatedAtUtc is { } u ? $"{SourceName(v.Source)} · updated {Ago(v.NowUtc - u)}" : "No usage data yet");
        if (v.IsStale)
            lines.Add("Stale: " + v.StaleDetail);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Details panel as text: every window with exact reset time and countdown, source, update time, stale reason.
    /// A row from an older snapshot than the "updated" line says how old it is: "(as of 9 h 0 min ago)".
    /// </summary>
    public static string Panel(UsageView v)
    {
        string AsOf(WindowView w) => v.UpdatedAtUtc - w.AsOfUtc >= TimeSpan.FromMinutes(1) ? $" (as of {Ago(v.NowUtc - w.AsOfUtc!.Value)})" : "";
        var lines = Main(v).Concat(v.Extra).Select(w => $"{w.Label}: {Describe(w, v)}{AsOf(w)}").ToList();
        if (lines.Count == 0)
            lines.Add("No usage windows reported.");
        lines.Add(v.UpdatedAtUtc is { } u
            ? $"Source: {SourceName(v.Source)}, updated {Ago(v.NowUtc - u)} ({TimeZoneInfo.ConvertTime(u, v.TimeZone).ToString("ddd d MMM HH:mm", Inv)})"
            : "Source: none yet");
        if (v.IsStale)
            lines.Add("Stale: " + v.StaleDetail);
        return string.Join('\n', lines);
    }

    private static IEnumerable<WindowView> Main(UsageView v) => new[] { v.FiveHour, v.SevenDay }.OfType<WindowView>();

    private static string Duration(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays} d {t.Hours} h"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : $"{t.Minutes} min";
}
