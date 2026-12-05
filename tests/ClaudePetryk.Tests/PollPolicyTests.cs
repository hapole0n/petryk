using System.Net.Http.Headers;
using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

public class PollPolicyTests
{
    private static readonly DateTimeOffset T0 = T("2026-12-05T12:00:00Z");

    private static PollPolicy New() => new(new Random(42));

    private static RetryConditionHeaderValue RetryAfter(string value) => RetryConditionHeaderValue.Parse(value);

    private static double Wait(PollPolicy p) => (p.NextPollAt!.Value - T0).TotalSeconds;

    [Fact]
    public void First_poll_is_due_immediately()
    {
        var p = New();
        Assert.True(p.NextPollAt <= T0);
        Assert.True(p.ManualRefreshAt <= T0);
        Assert.False(p.WaitingForCredentials);
    }

    [Fact]
    public void Success_schedules_150s_plus_minus_15s_jitter()
    {
        var p = New();
        var waits = Enumerable.Range(0, 2000).Select(_ => { p.OnSuccess(T0); return Wait(p); }).ToList();
        Assert.All(waits, w => Assert.InRange(w, 135, 165));
        Assert.True(waits.Max() - waits.Min() > 25, "jitter should cover most of the +/-15 s range");
    }

    [Fact]
    public void Floor_of_60s_holds_for_manual_refresh_backoff_and_new_credentials()
    {
        var p = New();
        p.OnSuccess(T0);
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt);
        p.OnTransientError(T0);
        Assert.Equal(T0.AddSeconds(60), p.NextPollAt);
        p.OnCredentialsChanged(); // wants to poll at once, the floor still applies
        Assert.Equal(T0.AddSeconds(60), p.NextPollAt);
    }

    [Theory]
    [InlineData(null, 150)] // header absent
    [InlineData("0", 150)] // "no information"
    [InlineData("120", 150)] // shorter than our own backoff
    [InlineData("600", 600)]
    [InlineData("3600", 3600)] // longer than the 15 min cap is still respected
    public void First_429_waits_for_the_longer_of_retry_after_and_backoff(string? retryAfter, int seconds)
    {
        var p = New();
        p.OnRateLimited(T0, retryAfter is null ? null : RetryAfter(retryAfter));
        Assert.Equal(T0.AddSeconds(seconds), p.NextPollAt);
        Assert.Equal(T0.AddSeconds(seconds), p.ManualRefreshAt); // manual refresh waits too
    }

    [Fact]
    public void Retry_after_as_http_date()
    {
        var p = New();
        p.OnRateLimited(T0, RetryAfter(T0.AddMinutes(10).ToString("R")));
        Assert.Equal(T0.AddMinutes(10), p.NextPollAt);

        p.OnRateLimited(T0, RetryAfter(T0.AddMinutes(-10).ToString("R"))); // past date = no information
        Assert.Equal(T0.AddSeconds(300), p.NextPollAt); // second 429 in a row
    }

    [Fact]
    public void Repeated_429_doubles_from_150s_up_to_15_min()
    {
        var p = New();
        var waits = Enumerable.Range(0, 6).Select(_ => { p.OnRateLimited(T0, null); return Wait(p); });
        Assert.Equal(new double[] { 150, 300, 600, 900, 900, 900 }, waits);

        p.OnRateLimited(T0, RetryAfter("120"));
        Assert.Equal(900, Wait(p));
    }

    [Fact]
    public void Server_or_network_errors_double_from_60s_up_to_15_min()
    {
        var p = New();
        var waits = Enumerable.Range(0, 7).Select(_ => { p.OnTransientError(T0); return Wait(p); });
        Assert.Equal(new double[] { 60, 120, 240, 480, 900, 900, 900 }, waits);
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt); // the network may be back: only the floor applies
    }

    [Fact]
    public void Success_resets_the_counters()
    {
        var p = New();
        for (var i = 0; i < 3; i++)
        {
            p.OnRateLimited(T0, null);
            p.OnTransientError(T0);
        }
        p.OnSuccess(T0);
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt); // 429 wait cleared

        p.OnRateLimited(T0, null);
        Assert.Equal(150, Wait(p));
        p.OnSuccess(T0);
        p.OnTransientError(T0);
        Assert.Equal(60, Wait(p));
    }

    [Fact]
    public void Unauthorized_stops_polling_until_credentials_change()
    {
        var p = New();
        p.OnUnauthorized(T0);
        Assert.True(p.WaitingForCredentials);
        Assert.Null(p.NextPollAt);
        Assert.Null(p.ManualRefreshAt);

        p.OnCredentialsChanged();
        Assert.False(p.WaitingForCredentials);
        Assert.Equal(T0.AddSeconds(60), p.NextPollAt);
    }

    [Fact]
    public void New_credentials_do_not_cut_a_server_retry_after_short()
    {
        var p = New();
        p.OnRateLimited(T0, RetryAfter("3600"));
        p.OnUnauthorized(T0); // e.g. the token expired meanwhile
        p.OnCredentialsChanged();
        Assert.Equal(T0.AddSeconds(3600), p.NextPollAt);
        Assert.Equal(T0.AddSeconds(3600), p.ManualRefreshAt);
    }

    [Fact]
    public void Export_and_import_carry_the_whole_state()
    {
        var p = New();
        p.OnRateLimited(T0, RetryAfter("600"));
        p.OnTransientError(T0);
        var copy = New();
        copy.Import(p.Export(), T0);
        Assert.Equal(p.NextPollAt, copy.NextPollAt);
        Assert.Equal(T0.AddSeconds(600), copy.ManualRefreshAt);
        copy.OnRateLimited(T0, null); // the counter came along: second 429 in a row
        Assert.Equal(300, Wait(copy));

        var waiting = New();
        waiting.OnUnauthorized(T0);
        copy.Import(waiting.Export(), T0);
        Assert.True(copy.WaitingForCredentials);

        copy.Import(new PollPolicy.State(null, T0, T0, -5, int.MaxValue, false), T0); // hand-edited file
        copy.OnRateLimited(T0, null); // negative counter reads as 0: a first 429
        Assert.Equal(150, Wait(copy));
        copy.OnTransientError(T0); // huge counter is clamped: no overflow, capped at 15 min
        Assert.Equal(900, Wait(copy));
    }

    [Fact]
    public void Import_clamps_times_from_a_broken_file_or_a_clock_that_jumped()
    {
        var p = New();
        var max = DateTimeOffset.MaxValue;
        p.Import(new PollPolicy.State(max, max, max, 0, 0, false), T0); // used to throw in Floor (MaxValue + 60 s)
        Assert.Equal(T0.AddHours(24), p.NextPollAt);
        Assert.Equal(T0.AddHours(24), p.ManualRefreshAt);

        // Saved while the clock was 3 h ahead: the request counts as made now, so only the 60 s floor holds.
        p.Import(new PollPolicy.State(T0.AddHours(3), DateTimeOffset.MinValue, DateTimeOffset.MinValue, 0, 0, false), T0);
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt);
        Assert.Equal(T0, p.Export().LastRequestUtc);
    }

    [Theory]
    [InlineData("2147483647")] // 68 years parse fine
    [InlineData("Fri, 31 Dec 9999 23:59:59 GMT")]
    public void Server_retry_after_is_capped_at_24_hours(string retryAfter)
    {
        var p = New();
        p.OnRateLimited(T0, RetryAfter(retryAfter));
        Assert.Equal(T0.AddHours(24), p.NextPollAt);
        Assert.Equal(T0.AddHours(24), p.ManualRefreshAt);
    }

    [Fact]
    public void A_503_retry_after_wins_when_longer_than_the_error_backoff()
    {
        var p = New();
        p.OnTransientError(T0, RetryAfter("600"));
        Assert.Equal(600, Wait(p));
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt); // a 5xx does not block manual refresh beyond the floor
        p.OnTransientError(T0, RetryAfter("30")); // shorter than the second backoff step
        Assert.Equal(120, Wait(p));
    }

    [Fact]
    public void A_token_that_was_never_sent_does_not_start_the_floor()
    {
        var p = New();
        p.OnUnauthorized(sentAt: null); // expired before any request
        Assert.True(p.WaitingForCredentials);
        Assert.Null(p.Export().LastRequestUtc);
        p.OnCredentialsChanged();
        Assert.True(p.NextPollAt <= T0);
    }

    [Fact]
    public void A_request_in_flight_already_holds_the_floor()
    {
        var p = New();
        p.OnRequestStarted(T0);
        Assert.Equal(T0.AddSeconds(60), p.NextPollAt);
        Assert.Equal(T0.AddSeconds(60), p.ManualRefreshAt);
    }

    [Fact]
    public void Base_interval_setting_is_clamped_to_60s_and_15_min()
    {
        var fast = new PollPolicy(new Random(1), TimeSpan.FromSeconds(10));
        fast.OnRateLimited(T0, null); // backoff starts at the base interval
        Assert.Equal(60, Wait(fast));

        var absurd = new PollPolicy(new Random(1), TimeSpan.FromDays(3650));
        for (var i = 0; i < 30; i++)
            absurd.OnRateLimited(T0, null); // no overflow
        Assert.Equal(900, Wait(absurd));
    }
}
