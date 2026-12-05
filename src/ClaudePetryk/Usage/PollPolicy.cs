using System.Net.Http.Headers;

namespace ClaudePetryk.Usage;

/// <summary>
/// When source B may be asked. Base interval 150 s +/- 15 s jitter; never two requests within 60 s (manual
/// refresh included); 429 waits max(Retry-After, 150 s * 2^(n-1) capped at 15 min) so a longer server
/// Retry-After still wins (up to <see cref="MaxWait"/>); 5xx/network back off 60 s * 2^(n-1) up to 15 min, longer if a
/// 503 says so; 401 or an expired token stops polling until <see cref="OnCredentialsChanged"/>. Success resets the
/// counters. Not thread-safe. Report every request outcome with its time; the time is the clock injection point.
/// </summary>
public sealed class PollPolicy(Random random, TimeSpan? baseInterval = null)
{
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Jitter = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ErrorBackoffStart = TimeSpan.FromSeconds(60);

    /// <summary>Longest wait anything can cause: a server Retry-After (one of 68 years parses fine) or a time read from disk.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(24);

    // Clamped to 60 s..15 min; this also keeps the backoff shift below from overflowing.
    private readonly TimeSpan _base = TimeSpan.FromTicks(Math.Clamp((baseInterval ?? TimeSpan.FromSeconds(150)).Ticks, MinGap.Ticks, MaxBackoff.Ticks));
    private DateTimeOffset? _lastRequest;
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private DateTimeOffset _rateLimitedUntil = DateTimeOffset.MinValue;
    private int _rateLimits, _errors;

    public bool WaitingForCredentials { get; private set; }

    /// <summary>Next automatic poll; MinValue = due now; null while waiting for new credentials.</summary>
    public DateTimeOffset? NextPollAt => WaitingForCredentials ? null : Max(Max(_next, _rateLimitedUntil), Floor);

    /// <summary>Earliest manual refresh: after the 60 s floor and any 429 wait; null while waiting for credentials.</summary>
    public DateTimeOffset? ManualRefreshAt => WaitingForCredentials ? null : Max(_rateLimitedUntil, Floor);

    private DateTimeOffset Floor => _lastRequest + MinGap ?? DateTimeOffset.MinValue;

    /// <summary>Everything the policy knows, for usage_poll_state.json. Times are UTC.</summary>
    public sealed record State(DateTimeOffset? LastRequestUtc, DateTimeOffset NextUtc, DateTimeOffset RateLimitedUntilUtc,
        int ConsecutiveRateLimits, int ConsecutiveErrors, bool WaitingForCredentials);

    public State Export() => new(_lastRequest, _next, _rateLimitedUntil, _rateLimits, _errors, WaitingForCredentials);

    /// <summary>
    /// Restores an exported state (e.g. from disk). Clamped, so a hand-edited file or a clock that was set forward and
    /// back cannot break the policy: counters to 0..30, waits to at most <see cref="MaxWait"/> after
    /// <paramref name="now"/>, and a request "in the future" counts as made now.
    /// </summary>
    public void Import(State s, DateTimeOffset now)
    {
        var latest = now + MaxWait;
        _lastRequest = s.LastRequestUtc > now ? now : s.LastRequestUtc;
        (_next, _rateLimitedUntil) = (Min(s.NextUtc, latest), Min(s.RateLimitedUntilUtc, latest));
        (_rateLimits, _errors) = (Math.Clamp(s.ConsecutiveRateLimits, 0, 30), Math.Clamp(s.ConsecutiveErrors, 0, 30));
        WaitingForCredentials = s.WaitingForCredentials;
    }

    /// <summary>A request goes out now: the 60 s floor starts here, so a persisted state also holds back other processes.</summary>
    public void OnRequestStarted(DateTimeOffset now) => _lastRequest = now;

    public void OnSuccess(DateTimeOffset now)
    {
        _lastRequest = now;
        _rateLimits = _errors = 0;
        _rateLimitedUntil = DateTimeOffset.MinValue;
        _next = now + _base + Jitter * (random.NextDouble() * 2 - 1);
    }

    /// <param name="now">When the response arrived: a Retry-After in seconds counts from there.</param>
    /// <param name="retryAfter">The response's Retry-After header (seconds or HTTP-date); 0, absent or past means none.</param>
    public void OnRateLimited(DateTimeOffset now, RetryConditionHeaderValue? retryAfter)
    {
        _lastRequest = now;
        _rateLimitedUntil = _next = now + Longer(Exponential(_base, ++_rateLimits), retryAfter, now);
    }

    /// <summary>5xx, timeout or no network. A longer Retry-After (sent with 503) wins over the backoff.</summary>
    public void OnTransientError(DateTimeOffset now, RetryConditionHeaderValue? retryAfter = null)
    {
        _lastRequest = now;
        _next = now + Longer(Exponential(ErrorBackoffStart, ++_errors), retryAfter, now);
    }

    /// <summary>
    /// HTTP 401 for the request sent at <paramref name="sentAt"/>, or null when nothing was sent because the token is
    /// missing or its expiresAt has passed (then the 60 s floor does not start).
    /// </summary>
    public void OnUnauthorized(DateTimeOffset? sentAt)
    {
        _lastRequest = sentAt ?? _lastRequest;
        WaitingForCredentials = true;
    }

    /// <summary>The credentials file changed (Claude Code refreshed the token): poll again as soon as the floor allows.</summary>
    public void OnCredentialsChanged()
    {
        WaitingForCredentials = false;
        _next = DateTimeOffset.MinValue;
    }

    private static TimeSpan Exponential(TimeSpan start, int attempt) =>
        TimeSpan.FromTicks(Math.Min(start.Ticks << Math.Min(attempt - 1, 20), MaxBackoff.Ticks));

    // The server's wait (seconds or HTTP-date) when it is longer than ours, capped at MaxWait.
    private static TimeSpan Longer(TimeSpan backoff, RetryConditionHeaderValue? retryAfter, DateTimeOffset now) =>
        (retryAfter?.Delta ?? retryAfter?.Date - now) is { } server && server > backoff ? Min(server, MaxWait) : backoff;

    private static T Max<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) >= 0 ? a : b;

    private static T Min<T>(T a, T b) where T : IComparable<T> => a.CompareTo(b) <= 0 ? a : b;
}
