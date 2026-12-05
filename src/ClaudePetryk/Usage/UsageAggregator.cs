namespace ClaudePetryk.Usage;

public enum Severity { Normal, Amber, Red }

/// <summary>
/// A window ready to show. LeftPct is the whole percent left: 100 - round(used), clamped to 0..100.
/// IsAssumedReset ("≈"): resets_at has passed with no newer data, so the window is shown as 100 % left.
/// AsOfUtc: when the snapshot this row came from was fetched; rows can be older than the view's UpdatedAtUtc.
/// </summary>
public sealed record WindowView(string Key, string Label, int LeftPct, DateTimeOffset? ResetsAtUtc, bool IsAssumedReset,
    DateTimeOffset? AsOfUtc = null)
{
    public Severity Severity => LeftPct <= 5 ? Severity.Red : LeftPct <= 20 ? Severity.Amber : Severity.Normal;
}

/// <summary>What the widget, tooltip and panel show at <see cref="NowUtc"/>. Rebuild it on every UI tick.</summary>
public sealed record UsageView(
    WindowView? FiveHour,
    WindowView? SevenDay,
    IReadOnlyList<WindowView> Extra,
    DateTimeOffset? UpdatedAtUtc,
    UsageSource? Source,
    bool IsStale,
    SourceStatus StaleReason,
    string? StaleDetail,
    DateTimeOffset NowUtc,
    TimeZoneInfo TimeZone)
{
    public bool HasData => FiveHour is not null || SevenDay is not null || Extra.Count > 0;
}

public static class UsageAggregator
{
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    /// <summary>
    /// Merges source A (status line) and B (OAuth). Each of 5h/7d comes from the newest snapshot that has it;
    /// extras from both, deduped by key (newest wins). Stale when the newest data is older than
    /// <paramref name="staleAfter"/> (default 15 min) or there is none; the reason prefers B's failure, then A's.
    /// </summary>
    public static UsageView Compose(UsageSnapshot? a, UsageSnapshot? b, SourceStatus statusA, SourceStatus statusB,
        DateTimeOffset nowUtc, TimeZoneInfo timeZone, TimeSpan? staleAfter = null)
    {
        var snapshots = new[] { a, b }.OfType<UsageSnapshot>().OrderByDescending(s => s.FetchedAtUtc).ToList();
        var newest = snapshots.FirstOrDefault();

        WindowView? Main(string key, string label, Func<UsageSnapshot, UsageWindow?> get, bool weekly) =>
            snapshots.FirstOrDefault(s => get(s) is not null) is { } s ? View(key, label, get(s)!, s.FetchedAtUtc, nowUtc, weekly) : null;

        // Per-model weekly limits ("model:Opus" from limits[], "seven_day_opus" from old keys) repeat every 7 days, like 7d.
        var extra = snapshots.SelectMany(s => s.Extra.Select(e => (e, s.FetchedAtUtc)))
            .DistinctBy(x => x.e.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => View(x.e.Key, x.e.DisplayName, x.e.Window, x.FetchedAtUtc, nowUtc,
                weekly: x.e.Key.StartsWith("model:", StringComparison.Ordinal) || x.e.Key.StartsWith("seven_day_", StringComparison.Ordinal)))
            .ToList();

        var stale = newest is null || nowUtc - newest.FetchedAtUtc > (staleAfter ?? DefaultStaleAfter);
        var reason = !stale ? SourceStatus.Ok
            : statusB is SourceStatus.NoNetwork or SourceStatus.RateLimited or SourceStatus.TokenExpired
                or SourceStatus.TokenMissing or SourceStatus.Error ? statusB
            : statusA is not SourceStatus.Ok ? statusA
            : SourceStatus.NoData;

        return new UsageView(
            Main("five_hour", "5h", s => s.FiveHour, weekly: false),
            Main("seven_day", "7d", s => s.SevenDay, weekly: true),
            extra, newest?.FetchedAtUtc, newest?.Source, stale, reason, stale ? Detail(reason) : null, nowUtc, timeZone);
    }

    private static WindowView View(string key, string label, UsageWindow w, DateTimeOffset asOf, DateTimeOffset now, bool weekly)
    {
        if (w.ResetsAtUtc is { } reset && now >= reset)
        {
            // Weekly windows repeat every 7 days, so the next reset is still known (approximately); others are not.
            DateTimeOffset? next = weekly ? reset + Week * (Math.Floor((now - reset) / Week) + 1) : null;
            return new WindowView(key, label, 100, next, IsAssumedReset: true, asOf);
        }
        var used = (int)Math.Round(Math.Clamp(w.UsedPct, 0, 100), MidpointRounding.AwayFromZero);
        return new WindowView(key, label, 100 - used, w.ResetsAtUtc, IsAssumedReset: false, asOf);
    }

    private static string Detail(SourceStatus reason) => reason switch
    {
        SourceStatus.NoNetwork => "No network connection to api.anthropic.com.",
        SourceStatus.RateLimited => "The usage endpoint is rate limiting requests; retrying later.",
        SourceStatus.TokenExpired => "The Claude Code sign-in token has expired; open Claude Code to refresh it.",
        SourceStatus.TokenMissing => "No Claude Code credentials found; sign in to Claude Code.",
        SourceStatus.ClaudeCodeNotSeen => "Claude Code has not run recently (no status line data).",
        SourceStatus.Error => "Reading usage data failed; see the log.",
        _ => "No usage data received yet.",
    };
}
