using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using ClaudePetryk.Usage;
using static ClaudePetryk.Tests.TestUtil;

namespace ClaudePetryk.Tests;

/// <summary>Answers from a queue and records what was sent. An unexpected request throws (empty queue).</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _replies = new();

    public List<(string? Auth, string? Beta, string Accept, string UserAgent, Uri? Uri)> Sent { get; } = [];

    /// <summary>Runs inside the request, before the reply (to act as a second process while it is in flight).</summary>
    public Action? OnSend { get; set; }

    public FakeHandler Reply(HttpStatusCode code, string body = "", string? retryAfter = null, string? contentType = null)
    {
        _replies.Enqueue(() =>
        {
            var content = new StringContent(body);
            if (contentType is not null)
                content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            return new HttpResponseMessage(code)
            {
                Content = content,
                Headers = { RetryAfter = retryAfter is null ? null : RetryConditionHeaderValue.Parse(retryAfter) },
            };
        });
        return this;
    }

    public FakeHandler Throw(Exception e)
    {
        _replies.Enqueue(() => throw e);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent.Add((request.Headers.Authorization?.ToString(), request.Headers.TryGetValues("anthropic-beta", out var beta) ? beta.Single() : null,
            request.Headers.Accept.ToString(), request.Headers.UserAgent.ToString(), request.RequestUri));
        OnSend?.Invoke();
        return Task.FromResult(_replies.Dequeue()());
    }
}

/// <summary>A clock that moves only when told to; its timers never fire by themselves (see <see cref="ManualTimer"/>).</summary>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    /// <summary>Every timer created, in order.</summary>
    public List<ManualTimer> Timers { get; } = [];

    public override DateTimeOffset GetUtcNow() => Now;

    // Monotonic time follows Now too, so code that measures elapsed time (FINGER deadlines, backoff) sees the test's clock.
    public override long GetTimestamp() => Now.UtcTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(() => callback(state), dueTime);
        lock (Timers)
            Timers.Add(timer);
        return timer;
    }
}

/// <summary>Records the last Change(); a test reads <see cref="Due"/> and calls <see cref="Fire"/>.</summary>
internal sealed class ManualTimer(Action callback, TimeSpan due) : ITimer
{
    private TimeSpan _period = Timeout.InfiniteTimeSpan;

    public TimeSpan Due { get; private set; } = due;
    public bool Disposed { get; private set; }

    public bool Change(TimeSpan dueTime, TimeSpan period)
    {
        if (Disposed)
            return false;
        (Due, _period) = (dueTime, period);
        return true;
    }

    /// <summary>Runs the callback; a one-shot timer is idle (infinite) afterwards, as a real one would be.</summary>
    public void Fire()
    {
        if (_period == Timeout.InfiniteTimeSpan)
            Due = Timeout.InfiniteTimeSpan;
        callback();
    }

    public void Dispose() => Disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

public sealed class OAuthUsageSourceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = T("2026-12-05T12:00:00Z");
    private const string Token = "synthetic-test-token"; // never the real credentials file

    private const string NewShape = """
        {"five_hour":null,"limits":[
          {"kind":"session","group":"session","percent":48,"resets_at":"2026-12-05T14:59:59.966454+00:00","scope":null},
          {"kind":"weekly_all","group":"weekly","percent":64,"resets_at":"2026-12-11T20:59:59+00:00","scope":null},
          {"kind":"weekly_scoped","percent":12,"resets_at":"2026-12-11T20:59:59+00:00","scope":{"model":{"display_name":"Opus"}}}]}
        """;

    private const string OldShape = """
        {"five_hour":{"utilization":48.0,"resets_at":"2026-12-05T14:59:59.966454+00:00"},
         "seven_day":{"utilization":64.0,"resets_at":"2026-12-11T20:59:59+00:00"},
         "seven_day_opus":{"utilization":12.0,"resets_at":"2026-12-11T20:59:59+00:00"},"seven_day_sonnet":null}
        """;

    private readonly TempDir _dir = new();
    private readonly ManualClock _clock = new(T0);
    private readonly FakeHandler _http = new();

    public OAuthUsageSourceTests() => WriteCredentials(T0.AddHours(8));

    public void Dispose() => _dir.Dispose();

    private string CredentialsPath => _dir.File(".credentials.json");

    private void WriteCredentials(DateTimeOffset expires, string token = Token) => File.WriteAllText(CredentialsPath,
        $$$"""{"claudeAiOauth":{"accessToken":"{{{token}}}","expiresAt":{{{expires.ToUnixTimeMilliseconds()}}},"subscriptionType":"pro"},"mcpOAuth":{}}""");

    private OAuthUsageSource Source(FakeHandler? http = null, Func<DateTimeOffset>? freshUntil = null) =>
        new(new CredentialsReader(CredentialsPath), _dir.File("state.json"), _dir.File("cache.json"), TimeSpan.FromSeconds(150),
            freshUntil, http ?? _http, _clock, new Random(7));

    [Theory]
    [InlineData(NewShape)]
    [InlineData(OldShape)]
    public async Task Ok_response_in_either_shape_is_parsed_cached_and_persisted(string body)
    {
        using (var source = Source(_http.Reply(HttpStatusCode.OK, body)))
        {
            var r = await source.PollAsync();
            Assert.True(r.Requested);
            Assert.Equal(SourceStatus.Ok, r.Status);
            Assert.Equal(200, r.HttpStatus);
            var s = source.Snapshot!;
            Assert.Equal((48.0, 64.0, T0), (s.FiveHour!.UsedPct, s.SevenDay!.UsedPct, s.FetchedAtUtc));
            Assert.Equal(12, Assert.Single(s.Extra).Window.UsedPct);
            Assert.InRange((source.State.NextPollAtUtc!.Value - T0).TotalSeconds, 135, 165);
        }

        var sent = Assert.Single(_http.Sent);
        Assert.Equal($"Bearer {Token}", sent.Auth);
        Assert.Equal("oauth-2025-04-20", sent.Beta);
        Assert.Equal("application/json", sent.Accept);
        Assert.Matches(@"^ClaudePetryk/\d+\.\d+\.\d+$", sent.UserAgent); // own name, not Claude Code's
        Assert.Equal(OAuthUsageSource.UsageUri, sent.Uri);

        Assert.Contains("\"usedPct\": 48", File.ReadAllText(_dir.File("cache.json")));
        Assert.Contains("\"lastStatus\": \"Ok\"", File.ReadAllText(_dir.File("state.json")));
        foreach (var file in Directory.GetFiles(_dir.Path).Where(f => f != CredentialsPath))
            Assert.DoesNotContain(Token, File.ReadAllText(file));
    }

    [Theory]
    [InlineData(null, 150)] // no header: own backoff
    [InlineData("0", 150)] // "no information"
    [InlineData("3600", 3600)] // longer than the 15 min cap still wins
    public async Task Rate_limit_waits_for_retry_after_or_backoff_also_after_a_restart(string? retryAfter, int seconds)
    {
        using (var source = Source(_http.Reply(HttpStatusCode.TooManyRequests, """{"error":{"type":"rate_limit_error"}}""", retryAfter)))
        {
            var r = await source.PollAsync();
            Assert.True(r.Requested);
            Assert.Equal(SourceStatus.RateLimited, r.Status);
            Assert.Equal(429, r.HttpStatus);
            Assert.Equal(T0.AddSeconds(seconds), source.State.NextPollAtUtc);
            Assert.Equal(T0.AddSeconds(seconds), source.State.ManualRefreshAtUtc);
        }

        _clock.Now = T0.AddSeconds(seconds - 1);
        using (var restarted = Source())
        {
            Assert.Equal(SourceStatus.RateLimited, restarted.Status);
            Assert.Equal(retryAfter, restarted.State.LastRetryAfter);
            Assert.False((await restarted.PollAsync()).Requested);
            Assert.False((await restarted.RefreshNowAsync()).Requested); // manual refresh honors Retry-After too
        }
        Assert.Single(_http.Sent);
    }

    [Fact]
    public async Task A_restart_keeps_the_snapshot_and_the_schedule()
    {
        using (var first = Source(_http.Reply(HttpStatusCode.OK, NewShape)))
            await first.PollAsync();

        _clock.Now = T0.AddSeconds(100);
        using var second = Source();
        Assert.Equal(48, second.Snapshot!.FiveHour!.UsedPct);
        Assert.Equal(SourceStatus.Ok, second.Status);
        Assert.False((await second.PollAsync()).Requested); // 150 s +/- 15 s not over yet
        Assert.Single(_http.Sent);
    }

    [Fact]
    public async Task Another_process_respects_a_request_in_flight()
    {
        PollResult? other = null;
        _http.Reply(HttpStatusCode.OK, NewShape).OnSend = () =>
        {
            using var second = Source(new FakeHandler()); // would throw if it sent anything
            other = second.RefreshNowAsync().GetAwaiter().GetResult();
        };
        using var source = Source();
        Assert.True((await source.PollAsync()).Requested);
        Assert.False(other!.Requested);
    }

    [Fact]
    public async Task Unauthorized_stops_polling_until_the_credentials_file_changes()
    {
        using var source = Source(_http.Reply(HttpStatusCode.Unauthorized).Reply(HttpStatusCode.OK, NewShape));
        var r = await source.PollAsync();
        Assert.Equal(SourceStatus.TokenExpired, r.Status);
        Assert.Equal(401, r.HttpStatus);
        Assert.Null(source.State.NextPollAtUtc);

        _clock.Now = T0.AddHours(3);
        Assert.False((await source.PollAsync()).Requested);
        Assert.False((await source.RefreshNowAsync()).Requested);
        Assert.Single(_http.Sent);

        WriteCredentials(T0.AddHours(11), "refreshed-token"); // Claude Code refreshed the sign-in
        r = await source.PollAsync();
        Assert.True(r.Requested);
        Assert.Equal(SourceStatus.Ok, r.Status);
        Assert.Equal("Bearer refreshed-token", _http.Sent[1].Auth);
    }

    [Fact]
    public async Task Expired_or_missing_token_sends_nothing()
    {
        WriteCredentials(T0.AddMinutes(-1));
        using var source = Source();
        var r = await source.PollAsync();
        Assert.False(r.Requested);
        Assert.Equal(SourceStatus.TokenExpired, r.Status);
        Assert.False((await source.RefreshNowAsync()).Requested);

        File.Delete(CredentialsPath);
        Assert.Equal(SourceStatus.TokenMissing, (await source.PollAsync()).Status);
        Assert.Empty(_http.Sent);
    }

    [Fact]
    public async Task Server_and_network_errors_back_off_from_60s()
    {
        using var source = Source(_http.Reply(HttpStatusCode.ServiceUnavailable)
            .Throw(new HttpRequestException(HttpRequestError.ConnectionError, "refused"))
            .Throw(new HttpRequestException(HttpRequestError.NameResolutionError, "no DNS"))
            .Reply(HttpStatusCode.OK, "not json"));

        var r = await source.PollAsync();
        Assert.Equal(SourceStatus.Error, r.Status);
        Assert.Equal(503, r.HttpStatus);
        Assert.Equal(T0.AddSeconds(60), source.State.NextPollAtUtc);

        _clock.Now = T0.AddSeconds(59);
        Assert.False((await source.PollAsync()).Requested);

        _clock.Now = T0.AddSeconds(60);
        r = await source.PollAsync();
        Assert.True(r.Requested);
        // A refused connection is the server's doing; it counts as offline only when no network interface is up.
        Assert.Equal(NetworkInterface.GetIsNetworkAvailable() ? SourceStatus.Error : SourceStatus.NoNetwork, r.Status);
        Assert.Null(r.HttpStatus);
        Assert.Equal(_clock.Now.AddSeconds(120), source.State.NextPollAtUtc);

        _clock.Now = _clock.Now.AddSeconds(120);
        r = await source.PollAsync();
        Assert.Equal(SourceStatus.NoNetwork, r.Status); // DNS failed
        Assert.Equal(_clock.Now.AddSeconds(240), source.State.NextPollAtUtc);

        _clock.Now = _clock.Now.AddSeconds(240);
        r = await source.PollAsync();
        Assert.Equal(SourceStatus.Error, r.Status); // 200 with a malformed body
        Assert.Equal(_clock.Now.AddSeconds(480), source.State.NextPollAtUtc);
        Assert.Null(source.Snapshot);
    }

    [Fact]
    public async Task A_200_in_an_unknown_shape_keeps_the_last_good_data()
    {
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape).Reply(HttpStatusCode.OK, """{"usage":{"session":{"pct":10}}}"""));
        await source.PollAsync();
        var good = File.ReadAllText(_dir.File("cache.json"));

        _clock.Now = T0.AddSeconds(200);
        var r = await source.PollAsync();
        Assert.True(r.Requested);
        Assert.Equal(SourceStatus.Error, r.Status); // not Ok with "no data"
        Assert.Equal(48, source.Snapshot!.FiveHour!.UsedPct);
        Assert.Equal(good, File.ReadAllText(_dir.File("cache.json")));
        Assert.Equal(_clock.Now.AddSeconds(60), source.State.NextPollAtUtc); // backoff, as for any failure
    }

    [Fact]
    public async Task An_exception_while_reading_the_reply_still_backs_off()
    {
        // ReadAsStringAsync throws InvalidOperationException for an unknown charset; it used to skip the backoff.
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape, contentType: "application/json; charset=no-such-charset"));
        var r = await source.PollAsync();
        Assert.True(r.Requested);
        Assert.Equal(SourceStatus.Error, r.Status);
        Assert.Equal("request failed (InvalidOperationException)", r.Note);
        Assert.Equal(T0.AddSeconds(60), source.State.NextPollAtUtc);
    }

    [Fact]
    public async Task Retry_after_is_capped_and_a_503_retry_after_is_honored()
    {
        using var source = Source(_http.Reply(HttpStatusCode.TooManyRequests, "", "2147483647").Reply(HttpStatusCode.ServiceUnavailable, "", "600"));
        await source.PollAsync();
        Assert.Equal(T0.AddHours(24), source.State.NextPollAtUtc); // not 68 years

        _clock.Now = T0.AddHours(24);
        WriteCredentials(_clock.Now.AddHours(8)); // the first token has expired by now
        Assert.True((await source.PollAsync()).Requested);
        Assert.Equal(_clock.Now.AddSeconds(600), source.State.NextPollAtUtc); // longer than the 60 s error backoff
    }

    [Fact]
    public async Task Waits_count_from_the_reply_not_from_the_request_start()
    {
        _http.Reply(HttpStatusCode.TooManyRequests, "", "600").OnSend = () => _clock.Now = T0.AddSeconds(30); // a slow reply
        using var source = Source();
        await source.PollAsync();
        Assert.Equal(T0.AddSeconds(630), source.State.NextPollAtUtc); // Retry-After is relative to the response
    }

    [Fact]
    public void A_state_file_with_absurd_times_is_clamped_and_does_not_crash_start()
    {
        File.WriteAllText(_dir.File("state.json"), """
            {"policy":{"lastRequestUtc":"9999-12-31T23:59:30+00:00","nextUtc":"9999-12-31T23:59:59+00:00",
             "rateLimitedUntilUtc":"9999-12-31T23:59:59+00:00","consecutiveRateLimits":1,"consecutiveErrors":0,
             "waitingForCredentials":false},"lastStatus":"RateLimited"}
            """);
        using var source = Source();
        source.Start(); // arming the timer used to throw ArgumentOutOfRangeException (MaxValue + 60 s)
        Assert.Equal(T0.AddHours(24), source.State.NextPollAtUtc);
        Assert.Equal(T0, source.State.Policy.LastRequestUtc);
        Assert.Equal(TimeSpan.FromHours(1), _clock.Timers.Single().Due);
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_poll_state_cannot_be_saved()
    {
        Directory.CreateDirectory(_dir.File("state.json")); // a folder in the way: every write fails
        using var source = Source(new FakeHandler()); // would throw if anything were sent
        var r = await source.PollAsync();
        Assert.False(r.Requested);
        Assert.Equal(SourceStatus.Error, r.Status);
        Assert.Equal("cannot save the poll state", r.Note);
        Assert.Equal(T0.AddSeconds(60), source.State.NextPollAtUtc); // normal backoff, in memory
    }

    [Fact]
    public async Task Nothing_is_sent_while_another_process_holds_the_state_lock()
    {
        using var source = Source(new FakeHandler());
        using (new FileStream(_dir.File("state.json.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            var r = await source.PollAsync();
            Assert.False(r.Requested);
            Assert.Equal("the poll state is locked by another process", r.Note);
        }
    }

    [Fact]
    public async Task Another_process_write_is_seen_even_with_the_same_file_time()
    {
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape));
        await source.PollAsync();
        var stamp = File.GetLastWriteTimeUtc(_dir.File("state.json"));

        _clock.Now = T0.AddSeconds(200); // due again for this process...
        using (var other = Source(new FakeHandler().Reply(HttpStatusCode.TooManyRequests, "", "3600")))
            Assert.True((await other.PollAsync()).Requested); // ...but another process asked first and got a 429
        File.SetLastWriteTimeUtc(_dir.File("state.json"), stamp); // a coarse file time hides that write

        Assert.False((await source.PollAsync()).Requested);
        Assert.Equal(SourceStatus.RateLimited, source.Status);
        Assert.Single(_http.Sent);
    }

    [Fact]
    public async Task An_expired_token_does_not_record_a_request()
    {
        WriteCredentials(T0.AddMinutes(-1));
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape));
        await source.PollAsync();
        Assert.Null(source.State.Policy.LastRequestUtc);

        _clock.Now = T0.AddSeconds(10);
        WriteCredentials(T0.AddHours(8)); // Claude Code refreshed it: no 60 s floor from a request that never happened
        Assert.True((await source.PollAsync()).Requested);
    }

    [Fact]
    public async Task Invalid_utf8_in_the_credentials_file_does_not_throw()
    {
        var json = File.ReadAllBytes(CredentialsPath); // ASCII, so char and byte offsets match
        json[File.ReadAllText(CredentialsPath).IndexOf("\"pro\"", StringComparison.Ordinal) + 1] = 0xFF; // inside the subscription type
        File.WriteAllBytes(CredentialsPath, json);
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape));
        Assert.Null(source.Credentials.ReadStatus().SubscriptionType);
        Assert.True((await source.PollAsync()).Requested);
    }

    [Fact]
    public async Task Timer_waits_5s_at_start_at_most_1h_and_5_min_for_new_credentials()
    {
        using var source = Source(_http.Reply(HttpStatusCode.TooManyRequests, "", "7200").Reply(HttpStatusCode.Unauthorized));
        source.Start();
        var timer = _clock.Timers.Single();
        Assert.Equal(TimeSpan.FromSeconds(5), timer.Due);

        await source.PollAsync(); // 429 with a 2 h Retry-After
        Assert.Equal(TimeSpan.FromHours(1), timer.Due); // re-checked hourly in case the clock jumps

        source.OnResumedFromSleep();
        Assert.Equal(TimeSpan.FromSeconds(10), timer.Due);

        _clock.Now = T0.AddHours(2);
        await source.PollAsync(); // 401
        Assert.Equal(TimeSpan.FromMinutes(5), timer.Due); // the credentials watcher usually fires first

        source.Dispose();
        Assert.True(timer.Disposed);
    }

    [Fact]
    public async Task An_unexpected_exception_rearms_after_60s_not_1s()
    {
        using var source = Source(new FakeHandler());
        source.Start();
        // Another process got a 429 a moment ago; this one will be due in 2 s.
        using (var other = Source(new FakeHandler().Reply(HttpStatusCode.TooManyRequests)))
            await other.PollAsync();
        _clock.Now = T0.AddSeconds(148);
        source.Changed += () => throw new InvalidOperationException("a broken subscriber");

        await Assert.ThrowsAsync<InvalidOperationException>(source.PollAsync);
        Assert.Equal(PollPolicy.ErrorBackoffStart, _clock.Timers[0].Due); // was 1 s: a retry loop every second
    }

    [Fact]
    public async Task Manual_refresh_inside_the_60s_floor_is_scheduled_for_the_floor()
    {
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape).Reply(HttpStatusCode.OK, NewShape));
        await source.PollAsync();

        _clock.Now = T0.AddSeconds(10);
        Assert.False((await source.RefreshNowAsync()).Requested);
        Assert.Equal(T0.AddSeconds(60), source.State.ManualRefreshAtUtc);

        _clock.Now = T0.AddSeconds(60); // the timer fires: the pending manual refresh skips the 150 s base interval
        Assert.True((await source.PollAsync()).Requested);
        Assert.Equal(2, _http.Sent.Count);
    }

    [Fact]
    public async Task Fresh_status_line_data_holds_back_automatic_polls_only()
    {
        using var source = Source(_http.Reply(HttpStatusCode.OK, NewShape), freshUntil: () => T0.AddSeconds(100));
        Assert.False((await source.PollAsync()).Requested);
        Assert.Equal(T0.AddSeconds(100), source.State.NextPollAtUtc);
        Assert.True((await source.RefreshNowAsync()).Requested);
    }
}

/// <summary>Source A across tap writes: Claude Code drops windows after their reset, and idle sessions re-send old numbers.</summary>
public sealed class StatusLineMergeTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow; // the source checks file times against the real clock
    private readonly TempDir _dir = new();
    private readonly StatusLineCacheSource _source;

    public StatusLineMergeTests() => _source = new StatusLineCacheSource(_dir.File("statusline_rate_limits.json"), TimeSpan.FromMinutes(3));

    public void Dispose() => _dir.Dispose();

    private static string W(double used, DateTimeOffset reset) =>
        $$"""{"used_percentage":{{used.ToString(CultureInfo.InvariantCulture)}},"resets_at":{{reset.ToUnixTimeSeconds()}}}""";

    // What the tap writes, then the app's reload.
    private SourceStatus Write(DateTimeOffset writtenAt, string rateLimits)
    {
        File.WriteAllText(_dir.File("statusline_rate_limits.json"), $$"""{"schema":1,"writer":"tap","written_at":"{{writtenAt:O}}","rate_limits":{{rateLimits}}}""");
        return _source.Reload();
    }

    private string Compact() =>
        UsageFormatter.Compact(UsageAggregator.Compose(_source.Snapshot, null, SourceStatus.Ok, SourceStatus.NoData, DateTimeOffset.UtcNow, Warsaw));

    [Fact]
    public void A_window_dropped_after_its_reset_shows_as_assumed_full()
    {
        Write(Now.AddHours(-2), $$"""{"five_hour":{{W(97, Now.AddHours(-1))}},"seven_day":{{W(40, Now.AddDays(3))}}}""");
        Write(Now.AddMinutes(-30), $$"""{"seven_day":{{W(40, Now.AddDays(3))}}}"""); // Claude Code dropped five_hour at its reset
        Assert.Equal("5h ≈100% · 7d 60%", Compact()); // the 5h row used to vanish

        Write(Now.AddMinutes(-20), $$"""{"five_hour":{{W(10, Now.AddHours(4))}},"seven_day":{{W(41, Now.AddDays(3))}}}""");
        Write(Now.AddMinutes(-10), $$"""{"seven_day":{{W(41, Now.AddDays(3))}}}"""); // dropped before its reset: not kept
        Assert.Equal("7d 59%", Compact());
    }

    [Fact]
    public void Older_numbers_from_another_session_never_lower_the_usage()
    {
        var reset = Now.AddHours(2);
        Write(Now.AddMinutes(-3), $$"""{"five_hour":{{W(40, reset)}}}""");
        Write(Now.AddMinutes(-2), $$"""{"five_hour":{{W(20, reset)}}}"""); // an idle session re-renders its last response
        Assert.Equal("5h 60%", Compact());

        Write(Now.AddMinutes(-1), $$"""{"five_hour":{{W(90, reset.AddHours(-5))}}}"""); // numbers from the previous window
        Assert.Equal("5h 60%", Compact());

        Write(Now, $$"""{"five_hour":{{W(5, reset.AddHours(5))}}}"""); // the next window really starts
        Assert.Equal("5h 95%", Compact());
    }

    [Fact]
    public void A_corrupt_file_keeps_the_last_good_snapshot()
    {
        Write(Now.AddMinutes(-1), $$"""{"five_hour":{{W(40, Now.AddHours(2))}}}""");
        File.WriteAllText(_dir.File("statusline_rate_limits.json"), "{ broken");
        Assert.Equal(SourceStatus.Error, _source.Reload());
        Assert.Equal(SourceStatus.Error, _source.StatusAt(DateTimeOffset.UtcNow));
        Assert.Equal("5h 60%", Compact());
    }
}

public class UsageWatcherTests
{
    private static string StatusLineJson(DateTimeOffset writtenAt, double used) =>
        $$$"""{"schema":1,"written_at":"{{{writtenAt:O}}}","rate_limits":{"five_hour":{"used_percentage":{{{used.ToString(CultureInfo.InvariantCulture)}}},"resets_at":{{{writtenAt.AddHours(2).ToUnixTimeSeconds()}}} } } }""";

    [Fact]
    public async Task Service_picks_up_an_atomic_replace_of_the_status_line_cache()
    {
        using var dir = new TempDir();
        var path = dir.File("statusline_rate_limits.json");
        File.WriteAllText(path, StatusLineJson(DateTimeOffset.UtcNow.AddMinutes(-30), 90));
        var statusLine = new StatusLineCacheSource(path, TimeSpan.FromMinutes(3));
        var oauth = new OAuthUsageSource(new CredentialsReader(dir.File("missing.json")), dir.File("state.json"), dir.File("cache.json"),
            TimeSpan.FromSeconds(150), () => statusLine.FreshUntil, new FakeHandler());
        using var service = new UsageService(statusLine, oauth, TimeSpan.FromMinutes(15));
        var fresh = new TaskCompletionSource<UsageView>();
        service.ViewChanged += () => { if (service.Current is { FiveHour.LeftPct: 76 } v) fresh.TrySetResult(v); };
        service.Start();
        Assert.Equal(10, service.Current.FiveHour!.LeftPct);
        Assert.True(service.Current.IsStale);

        // What the tap does: write a temp file, then rename it over the old one.
        File.WriteAllText(path + ".4242.tmp", StatusLineJson(DateTimeOffset.UtcNow, 23.5));
        File.Move(path + ".4242.tmp", path, overwrite: true);

        var view = await fresh.Task.WaitAsync(TimeSpan.FromSeconds(5)); // the fallback check only runs every 15 s
        Assert.False(view.IsStale);
        Assert.Equal(UsageSource.StatusLine, view.Source);
        Assert.Equal(SourceStatus.Ok, statusLine.StatusAt(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void The_30s_tick_recomposes_without_a_source_event_at_most_once_per_second()
    {
        using var dir = new TempDir();
        var t0 = T("2026-12-05T12:00:00Z");
        var clock = new ManualClock(t0);
        File.WriteAllText(dir.File("statusline_rate_limits.json"), $$$"""
            {"schema":1,"written_at":"{{{t0.AddMinutes(-1):O}}}","rate_limits":{"five_hour":{"used_percentage":50,"resets_at":{{{t0.AddMinutes(10).ToUnixTimeSeconds()}}} } } }
            """);
        var statusLine = new StatusLineCacheSource(dir.File("statusline_rate_limits.json"), TimeSpan.FromMinutes(3));
        var oauth = new OAuthUsageSource(new CredentialsReader(dir.File("missing.json")), dir.File("state.json"), dir.File("cache.json"),
            TimeSpan.FromSeconds(150), () => statusLine.FreshUntil, new FakeHandler(), clock);
        using var service = new UsageService(statusLine, oauth, TimeSpan.FromMinutes(15), clock, Warsaw);
        var (compose, tick) = (clock.Timers[0], clock.Timers[1]); // the constructor creates them in this order
        var events = 0;
        service.ViewChanged += () => events++;
        service.Start();
        compose.Fire(); // the first read of the file asked for a compose too
        Assert.Equal(TimeSpan.FromSeconds(30), tick.Due);
        Assert.False(service.Current.FiveHour!.IsAssumedReset);
        Assert.Equal(Timeout.InfiniteTimeSpan, compose.Due);

        clock.Now = t0.AddMinutes(11); // the 5h reset passes; nothing on disk changes
        tick.Fire();
        Assert.Equal(TimeSpan.Zero, compose.Due);
        compose.Fire();
        Assert.True(service.Current.FiveHour!.IsAssumedReset);

        tick.Fire(); // a burst right after a compose waits for the 1 s gap, as one compose
        tick.Fire();
        Assert.Equal(TimeSpan.FromSeconds(1), compose.Due);
        Assert.Equal(3, events);
    }

    [Fact]
    public void Start_removes_temp_files_left_by_killed_writers()
    {
        using var dir = new TempDir();
        string Tmp(string name, int minutesOld)
        {
            File.WriteAllText(dir.File(name), "{}");
            File.SetLastWriteTimeUtc(dir.File(name), DateTime.UtcNow.AddMinutes(-minutesOld));
            return dir.File(name);
        }
        var stale = new[] { Tmp("statusline_rate_limits.json.4242.tmp", 5), Tmp("state.json.17.tmp", 5), Tmp("cache.json.9.tmp", 5) };
        var kept = new[] { Tmp("statusline_rate_limits.json.4343.tmp", 0), Tmp("other.json.1.tmp", 5) }; // in progress; not ours
        var statusLine = new StatusLineCacheSource(dir.File("statusline_rate_limits.json"), TimeSpan.FromMinutes(3));
        var oauth = new OAuthUsageSource(new CredentialsReader(dir.File("missing.json")), dir.File("state.json"), dir.File("cache.json"),
            TimeSpan.FromSeconds(150), () => statusLine.FreshUntil, new FakeHandler(), new ManualClock(DateTimeOffset.UtcNow));
        using var service = new UsageService(statusLine, oauth, TimeSpan.FromMinutes(15));
        service.Start();
        Assert.All(stale, f => Assert.False(File.Exists(f), f));
        Assert.All(kept, f => Assert.True(File.Exists(f), f));
    }

    [Fact]
    public async Task Credentials_watcher_fires_when_the_file_is_replaced()
    {
        using var dir = new TempDir();
        var path = dir.File(".credentials.json");
        File.WriteAllText(path, "{}");
        using var reader = new CredentialsReader(path);
        Assert.Equal(CredentialsStatus.Missing, reader.ReadStatus());
        var changed = new TaskCompletionSource();
        reader.Changed += () => changed.TrySetResult();
        reader.StartWatching();

        File.WriteAllText(path + ".tmp", """{"claudeAiOauth":{"accessToken":"abc","expiresAt":1765000000000,"subscriptionType":"max"}}""");
        File.Move(path + ".tmp", path, overwrite: true);

        await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new CredentialsStatus(true, DateTimeOffset.FromUnixTimeMilliseconds(1765000000000), "max"), reader.ReadStatus());
    }

    [Theory]
    [InlineData("""{"claudeAiOauth":{"accessToken":"has space","expiresAt":1}}""")] // never put into a header
    [InlineData("""{"claudeAiOauth":{"accessToken":"","expiresAt":1}}""")]
    [InlineData("""{"claudeAiOauth":{"expiresAt":1}}""")]
    [InlineData("""{"claudeAiOauth":""")] // caught mid-write
    public void Unusable_credentials_count_as_missing(string json)
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("c.json"), json);
        Assert.False(new CredentialsReader(dir.File("c.json")).ReadStatus().Present);
    }
}

public sealed class PrintUsageTests : IDisposable
{
    private const string Token = "synthetic-print-token";
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private UsageService Service(FakeHandler http)
    {
        File.WriteAllText(_dir.File(".credentials.json"),
            $$$"""{"claudeAiOauth":{"accessToken":"{{{Token}}}","expiresAt":32503680000000,"subscriptionType":"pro"}}""");
        var statusLine = new StatusLineCacheSource(_dir.File("statusline_rate_limits.json"), TimeSpan.FromMinutes(3));
        var oauth = new OAuthUsageSource(new CredentialsReader(_dir.File(".credentials.json")), _dir.File("state.json"), _dir.File("cache.json"),
            TimeSpan.FromSeconds(150), () => statusLine.FreshUntil, http);
        return new UsageService(statusLine, oauth, TimeSpan.FromMinutes(15), timeZone: Warsaw);
    }

    private static (int Exit, string Text) Print(UsageService usage, bool force = false)
    {
        var output = new StringWriter();
        var exit = ConsoleCommands.PrintUsage(output, usage, force, Warsaw);
        return (exit, output.ToString());
    }

    [Fact]
    public void Prints_sources_request_and_widget_strings_but_never_the_token()
    {
        var now = DateTimeOffset.UtcNow;
        using var usage = Service(new FakeHandler().Reply(HttpStatusCode.OK, $$"""
            {"limits":[{"kind":"session","percent":48,"resets_at":"{{now.AddHours(2):O}}"},
                       {"kind":"weekly_all","percent":64,"resets_at":"{{now.AddDays(3):O}}"}]}
            """));

        var (exit, text) = Print(usage);
        Assert.Equal(0, exit);
        Assert.Contains("status ClaudeCodeNotSeen, file missing", text);
        Assert.Contains("access token present (not shown), subscription pro", text);
        Assert.Contains("live request: HTTP 200, usage received", text);
        Assert.Contains("widget, narrow: 5h 52% - 7d 36%", text);
        Assert.Contains("widget row: 5h | 52% left | ", text);
        Assert.Contains("Source: Claude usage API, updated just now", text);
        Assert.DoesNotContain(Token, text);
        Assert.All(text, c => Assert.True(c < 128, $"non-ASCII '{c}'"));

        (exit, text) = Print(usage, force: true); // a second run right away: the 60 s floor holds even with --force
        Assert.Equal(0, exit); // the cached snapshot is still data
        Assert.Contains("no live request: the 60 s floor or the wait after a 429 holds it back; allowed ", text);
    }

    [Fact]
    public void A_rate_limit_without_any_data_exits_with_2()
    {
        using var usage = Service(new FakeHandler().Reply(HttpStatusCode.TooManyRequests, """{"error":{"type":"rate_limit_error"}}""", "0"));
        var (exit, text) = Print(usage);
        Assert.Equal(2, exit);
        Assert.Contains("live request: HTTP 429, rate limited (Retry-After: 0)", text);
        Assert.Contains("last status RateLimited (HTTP 429, Retry-After 0)", text);
        Assert.Contains("no OAuth usage data yet", text);
        Assert.Contains("widget, narrow: no data", text);
        Assert.DoesNotContain(Token, text);
    }
}
