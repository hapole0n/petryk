namespace ClaudePetryk.Usage;

/// <summary>One rate-limit window as reported by a source. UsedPct is raw (normally 0..100, not clamped here).</summary>
public sealed record UsageWindow(double UsedPct, DateTimeOffset? ResetsAtUtc);

/// <summary>A window shown only in the details panel (per-model weekly limits, extra usage, unknown future windows).</summary>
public sealed record NamedUsageWindow(string Key, string DisplayName, UsageWindow Window);

public enum UsageSource { StatusLine, OAuth, Demo }

/// <summary>Everything one source knew at <see cref="FetchedAtUtc"/>. A null window means the source did not report it.</summary>
public sealed record UsageSnapshot(
    UsageWindow? FiveHour,
    UsageWindow? SevenDay,
    IReadOnlyList<NamedUsageWindow> Extra,
    DateTimeOffset FetchedAtUtc,
    UsageSource Source);

/// <summary>
/// Health of a source. Status line (A): Ok = cache fresh, ClaudeCodeNotSeen = no cache or an old one, Error = unreadable.
/// OAuth endpoint (B): Ok = last request succeeded, NoData = not polled yet, otherwise why the last attempt failed.
/// Also used as the stale reason of a <see cref="UsageView"/>.
/// </summary>
public enum SourceStatus { Ok, NoData, ClaudeCodeNotSeen, NoNetwork, RateLimited, TokenExpired, TokenMissing, Error }
