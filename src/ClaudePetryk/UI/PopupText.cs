using System.Globalization;
using System.Windows;
using ClaudePetryk.Usage;

namespace ClaudePetryk.UI;

/// <summary>Microphone state for the details popup. Problem wins over Listening (e.g. "access is blocked in Windows privacy settings").</summary>
public sealed record MicStatus(string? DeviceName, bool Listening, string? Problem, DateTimeOffset? LastTriggerUtc);

/// <summary>One limit window in the popup. Percent is "42%" or "≈100%"; Countdown is "" when the reset time is unknown.</summary>
public sealed record PopupRow(string Heading, string Percent, int LeftPct, Severity Severity, string Reset, string Countdown)
{
    public GridLength Fill => new(LeftPct, GridUnitType.Star);
    public GridLength Rest => new(100 - LeftPct, GridUnitType.Star);
}

/// <summary>Everything the popup shows at one moment. Null texts are hidden.</summary>
public sealed record PopupModel(IReadOnlyList<PopupRow> Rows, string? NoWindowsText, string SourceText, string? StaleText,
    string? RefreshStatus, string MicText, string LastTriggerText);

/// <summary>Popup strings. Like <see cref="UsageFormatter"/>: English day names and a 24-hour clock in any culture.</summary>
public static class PopupText
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>The popup at <paramref name="nowUtc"/>: countdowns and "updated N min ago (14:03)" run on the live clock, not the view's.</summary>
    public static PopupModel Build(UsageView v, MicStatus mic, DateTimeOffset nowUtc, string? refreshStatus)
    {
        var rows = new[] { v.FiveHour, v.SevenDay }.OfType<WindowView>().Concat(v.Extra)
            .Select(w => new PopupRow(Heading(w), UsageFormatter.Percent(w), w.LeftPct, w.Severity, Reset(w, v, nowUtc),
                w.ResetsAtUtc is { } r ? (w.IsAssumedReset ? "≈ " : "") + Countdown(r - nowUtc) : ""))
            .ToList();
        return new PopupModel(
            rows,
            rows.Count == 0 && v.UpdatedAtUtc is not null ? "No usage windows reported." : null,
            v.UpdatedAtUtc is { } u
                ? $"{UsageFormatter.SourceName(v.Source)} · updated {UsageFormatter.Ago(nowUtc - u)} ({TimeZoneInfo.ConvertTime(u, v.TimeZone).ToString("HH:mm", Inv)})"
                : "No usage data yet",
            v.IsStale ? "Stale: " + v.StaleDetail : null,
            string.IsNullOrWhiteSpace(refreshStatus) ? null : refreshStatus,
            Mic(mic),
            LastTrigger(mic.LastTriggerUtc, nowUtc, v.TimeZone));
    }

    /// <summary>"5-hour window", "7-day window", "7-day · Opus" (per-model weekly limits), else the label ("Extra usage").</summary>
    public static string Heading(WindowView w) => w.Key switch
    {
        "five_hour" => "5-hour window",
        "seven_day" => "7-day window",
        _ when w.Key.StartsWith("model:", StringComparison.Ordinal) || w.Key.StartsWith("seven_day_", StringComparison.Ordinal) => "7-day · " + w.Label,
        _ => w.Label,
    };

    /// <summary>
    /// Exact reset: "Resets Thu 11 Dec 18:40"; "Assumed reset · next ≈Thu 18 Dec 09:00" when the last reset passed with no
    /// newer data. A row older than the view's update time says so: " · as of 9 h 0 min ago".
    /// </summary>
    public static string Reset(WindowView w, UsageView v, DateTimeOffset nowUtc)
    {
        var at = w.ResetsAtUtc is { } r ? UsageFormatter.LocalReset(r, v.TimeZone).ToString("ddd d MMM HH:mm", Inv) : null;
        var text = (w.IsAssumedReset, at) switch
        {
            (false, null) => "Reset time unknown",
            (false, _) => "Resets " + at,
            (true, null) => "Assumed reset · next reset time unknown",
            (true, _) => "Assumed reset · next ≈" + at,
        };
        return v.UpdatedAtUtc - w.AsOfUtc >= TimeSpan.FromMinutes(1) ? $"{text} · as of {UsageFormatter.Ago(nowUtc - w.AsOfUtc!.Value)}" : text;
    }

    /// <summary>Live countdown, rounded up to the second: "in 3 d 4 h 12 min", "in 2 h 5 min 09 s", "in 4 min 09 s", "in 9 s", "now".</summary>
    public static string Countdown(TimeSpan t)
    {
        var s = (long)Math.Ceiling(t.TotalSeconds);
        if (s <= 0)
            return "now";
        var (d, h, m, sec) = (s / 86400, s / 3600 % 24, s / 60 % 60, s % 60);
        return d > 0 ? $"in {d} d {h} h {m} min"
            : h > 0 ? $"in {h} h {m} min {sec:00} s"
            : m > 0 ? $"in {m} min {sec:00} s"
            : $"in {sec} s";
    }

    /// <summary>
    /// Status under "Refresh now" after <see cref="UsageService.RefreshNowAsync"/>: "Refreshed at 14:03:22", "Refresh failed: HTTP 503",
    /// "Refresh scheduled for 14:04:10" (held back by the 60 s floor or a 429 wait), else "Not refreshed: &lt;reason&gt;".
    /// </summary>
    public static string RefreshResult(PollResult r, DateTimeOffset? scheduledUtc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        string Time(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, tz).ToString("HH:mm:ss", Inv);
        return r switch
        {
            { Requested: true, Status: SourceStatus.Ok } => "Refreshed at " + Time(nowUtc),
            { Requested: true } => "Refresh failed: " + r.Note,
            _ when scheduledUtc > nowUtc => "Refresh scheduled for " + Time(scheduledUtc.Value),
            _ => "Not refreshed: " + r.Note,
        };
    }

    /// <summary>"Microphone: Microphone Array — listening", "Microphone: Microphone Array — &lt;problem&gt;", "Microphone: not started yet".</summary>
    public static string Mic(MicStatus mic) =>
        mic.Problem is { Length: > 0 } p ? "Microphone: " + (mic.DeviceName is { Length: > 0 } d ? $"{d} — {p}" : p)
        : mic.Listening ? $"Microphone: {mic.DeviceName ?? "built-in"} — listening"
        : "Microphone: not started yet";

    /// <summary>"Last “Petryk”: 14:03:22" today, "Last “Petryk”: Thu 14:03:22" on an earlier day, or "never".</summary>
    public static string LastTrigger(DateTimeOffset? lastUtc, DateTimeOffset nowUtc, TimeZoneInfo tz)
    {
        if (lastUtc is not { } t)
            return "Last “Petryk”: never";
        var local = TimeZoneInfo.ConvertTime(t, tz);
        var today = local.Date == TimeZoneInfo.ConvertTime(nowUtc, tz).Date;
        return "Last “Petryk”: " + local.ToString(today ? "HH:mm:ss" : "ddd HH:mm:ss", Inv);
    }
}
