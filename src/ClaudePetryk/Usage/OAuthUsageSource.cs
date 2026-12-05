using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Usage;

/// <summary>What one poll attempt did. Note is a short reason for the log and --print-usage; it never holds the token.</summary>
public sealed record PollResult(bool Requested, SourceStatus Status, int? HttpStatus, string Note);

/// <summary>
/// usage_poll_state.json: the policy plus the last outcome, so restarts and --print-usage keep every backoff. Times are UTC.
/// NextPollAtUtc and ManualRefreshAtUtc are written for people reading the file; loading ignores them.
/// </summary>
public sealed record UsagePollState(
    PollPolicy.State Policy,
    SourceStatus LastStatus,
    int? LastHttpStatus,
    string? LastRetryAfter,
    CredentialsStatus? CredentialsAtFailure,
    DateTimeOffset? NextPollAtUtc,
    DateTimeOffset? ManualRefreshAtUtc);

/// <summary>
/// Source B: GET https://api.anthropic.com/api/oauth/usage with Claude Code's OAuth token, read from disk at request time.
/// Automatic polls follow <see cref="PollPolicy"/> and wait while the status line data is fresh; one request at a time.
/// 401/403, a missing or an expired token stop polling until the credentials file changes. Every decision re-reads
/// usage_poll_state.json and saves it before sending, all under a lock file, so the app, --print-usage and a second
/// instance share one 60 s floor and backoff. Nothing is sent unless that save worked.
/// </summary>
public sealed class OAuthUsageSource : IDisposable
{
    public static readonly Uri UsageUri = new("https://api.anthropic.com/api/oauth/usage");
    private static readonly string UserAgent = $"ClaudePetryk/{typeof(OAuthUsageSource).Assembly.GetName().Version?.ToString(3)}";
    private static readonly TimeSpan CredentialsRecheck = TimeSpan.FromMinutes(5), MaxTimerDelay = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Lock _gate = new();
    private readonly PollPolicy _policy;
    private readonly HttpClient _http;
    private readonly string _stateFile, _cacheFile;
    private readonly TimeProvider _time;
    private readonly Func<DateTimeOffset> _statusLineFreshUntil;
    private readonly CancellationTokenSource _disposing = new();
    private ITimer? _timer;
    private bool _inFlight, _manualPending;
    private DateTime _stateStamp;
    private SourceStatus _status = SourceStatus.NoData;
    private int? _lastHttpStatus;
    private string? _lastRetryAfter;
    private CredentialsStatus? _credentialsAtFailure;
    private UsageSnapshot? _snapshot;

    /// <param name="statusLineFreshUntil">Automatic polls wait until this time: fresh status line data makes B unnecessary.</param>
    /// <param name="handler">Tests pass a fake. The default never follows redirects, so the token only reaches api.anthropic.com.</param>
    /// <param name="time">Clock and timers (tests drive both).</param>
    public OAuthUsageSource(CredentialsReader credentials, string stateFile, string cacheFile, TimeSpan pollInterval,
        Func<DateTimeOffset>? statusLineFreshUntil = null, HttpMessageHandler? handler = null, TimeProvider? time = null, Random? random = null)
    {
        Credentials = credentials;
        _stateFile = stateFile;
        _cacheFile = cacheFile;
        _statusLineFreshUntil = statusLineFreshUntil ?? (() => DateTimeOffset.MinValue);
        _time = time ?? TimeProvider.System;
        _policy = new PollPolicy(random ?? new Random(), pollInterval);
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 1 << 20,
        };
        LoadPersisted();
    }

    public CredentialsReader Credentials { get; }

    /// <summary>Path of usage_poll_state.json.</summary>
    public string StateFile => _stateFile;

    /// <summary>Path of the last good snapshot (oauth_usage_last.json).</summary>
    public string CacheFile => _cacheFile;

    /// <summary>Snapshot or status changed (thread-pool thread).</summary>
    public event Action? Changed;

    /// <summary>Last good snapshot, from this process or the cache file.</summary>
    public UsageSnapshot? Snapshot { get { lock (_gate) return _snapshot; } }

    public SourceStatus Status { get { lock (_gate) return _status; } }

    public UsagePollState State { get { lock (_gate) return CurrentState(); } }

    /// <summary>Starts automatic polling and the credentials and network watchers. One-shot use (--print-usage) skips this.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null)
                return;
            _timer = _time.CreateTimer(_ => _ = OnTimerAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            ArmTimerLocked(TimeSpan.FromSeconds(5)); // give the network a moment after log-on
        }
        Credentials.Changed += OnCredentialsChanged;
        Credentials.StartWatching();
        // Availability only: address changes (Wi-Fi roaming, VPN, Hyper-V adapters) are frequent and rarely mean "back online".
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    /// <summary>Automatic poll: sends a request only if the policy and the status line rule allow it now.</summary>
    public Task<PollResult> PollAsync() => RunAsync(manual: false);

    /// <summary>
    /// Manual refresh: requests now if the 60 s floor and any server Retry-After allow it. Otherwise the request is
    /// scheduled for State.ManualRefreshAtUtc (null while waiting for Claude Code to refresh the sign-in).
    /// </summary>
    public Task<PollResult> RefreshNowAsync() => RunAsync(manual: true);

    /// <summary>The UI calls this after resume from sleep: re-evaluate in a few seconds, once the network is back.</summary>
    public void OnResumedFromSleep() => Kick(TimeSpan.FromSeconds(10));

    public void Dispose()
    {
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        Credentials.Changed -= OnCredentialsChanged;
        Credentials.Dispose();
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
        _disposing.Cancel();
        _http.Dispose();
    }

    private async Task<PollResult> RunAsync(bool manual)
    {
        var before = Status;
        var rearmAfter = PollPolicy.ErrorBackoffStart; // something unexpected threw: retry after the backoff, not every second
        try
        {
            var result = await RunCoreAsync(manual);
            if (result.Requested || result.Status != before)
                Changed?.Invoke();
            rearmAfter = TimeSpan.FromSeconds(1);
            return result;
        }
        finally
        {
            lock (_gate)
                ArmTimerLocked(rearmAfter);
        }
    }

    private async Task<PollResult> RunCoreAsync(bool manual)
    {
        DateTimeOffset started;
        lock (_gate)
        {
            if (_inFlight)
                return new PollResult(false, _status, null, "a request is already in flight");
            using var stateLock = LockStateFile(); // load -> decide -> save never interleaves with another process
            var now = _time.GetUtcNow();
            if (stateLock is null)
                return HoldBackLocked(now, "the poll state is locked by another process");
            LoadPersisted();
            manual |= _manualPending;
            var credentials = Credentials.ReadStatus();
            if (_policy.WaitingForCredentials)
            {
                if (credentials == _credentialsAtFailure)
                {
                    _manualPending = manual;
                    return new PollResult(false, _status, null, "waiting for Claude Code to write new credentials");
                }
                _policy.OnCredentialsChanged();
                _credentialsAtFailure = null;
            }
            if (!credentials.Present || credentials.IsExpired(now))
            {
                _manualPending = manual;
                StopUntilCredentialsChangeLocked(null, credentials, credentials.Present ? SourceStatus.TokenExpired : SourceStatus.TokenMissing, null);
                var why = credentials.Present ? "the access token has expired" : "no Claude Code access token";
                Log.Info($"OAuth usage: no request, {why}");
                return new PollResult(false, _status, null, why);
            }
            var due = manual ? _policy.ManualRefreshAt!.Value : AutomaticDueLocked()!.Value;
            if (due > now)
            {
                _manualPending = manual;
                return new PollResult(false, _status, null, manual ? "the 60 s floor or the wait after a 429 holds it back" : "not due yet");
            }
            _manualPending = false;
            _policy.OnRequestStarted(now);
            if (!SaveStateLocked()) // other processes must see the 60 s floor before anything is sent
                return HoldBackLocked(now, "cannot save the poll state");
            _inFlight = true;
            started = now;
        }

        PollResult result;
        try
        {
            var (credentials, reply) = await Credentials.UseTokenAsync(started, SendAsync);
            lock (_gate)
                result = ApplyLocked(credentials, reply);
        }
        finally
        {
            lock (_gate)
                _inFlight = false;
        }
        Log.Info($"OAuth usage: {result.Note}; next poll {State.NextPollAtUtc:u}");
        return result;
    }

    // No request without a shared floor: counted as a transient error, so the normal backoff applies.
    private PollResult HoldBackLocked(DateTimeOffset now, string why)
    {
        _policy.OnTransientError(now);
        _status = SourceStatus.Error;
        Log.Warn($"OAuth usage: no request, {why}");
        return new PollResult(false, _status, null, why);
    }

    // The token exists only inside this call (and HttpClient's request headers until the request is disposed).
    private async Task<Reply> SendAsync(string token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UsageUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("anthropic-beta", "oauth-2025-04-20");
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await _http.SendAsync(request, _disposing.Token);
            var body = response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(_disposing.Token) : null;
            return new Reply((int)response.StatusCode, response.Headers.RetryAfter, body);
        }
        catch (HttpRequestException e)
        {
            // e.Message never holds request headers; still, only the error kind is kept. A refused or reset connection
            // is the server's doing; offline means a failed DNS lookup or no network interface at all.
            return new Reply(0, Offline: e.HttpRequestError is HttpRequestError.NameResolutionError || !NetworkInterface.GetIsNetworkAvailable(),
                Failure: $"request failed ({e.HttpRequestError})");
        }
        catch (OperationCanceledException) when (!_disposing.IsCancellationRequested)
        {
            return new Reply(0, Offline: !NetworkInterface.GetIsNetworkAvailable(), Failure: "request timed out after 20 s");
        }
        catch (Exception e) when (!_disposing.IsCancellationRequested)
        {
            // E.g. a 200 with an unknown charset: still a failed attempt, so the backoff applies (no retry every 60 s).
            return new Reply(0, Failure: $"request failed ({e.GetType().Name})");
        }
    }

    private PollResult ApplyLocked(CredentialsStatus credentials, Reply? reply)
    {
        if (reply is null) // the token vanished or expired since the decision; nothing was sent
        {
            StopUntilCredentialsChangeLocked(null, credentials, credentials.Present ? SourceStatus.TokenExpired : SourceStatus.TokenMissing, null);
            return new PollResult(false, _status, null, credentials.Present ? "the access token has expired" : "no Claude Code access token");
        }

        var now = _time.GetUtcNow(); // outcomes count from the response: a Retry-After in seconds starts there
        _lastHttpStatus = reply.Http > 0 ? reply.Http : null;
        _lastRetryAfter = reply.RetryAfter?.ToString();
        string note;
        switch (reply.Http)
        {
            case >= 200 and < 300 when OAuthUsageParser.Parse(reply.Body ?? "", now) is { } snapshot:
                _policy.OnSuccess(now);
                _status = SourceStatus.Ok;
                _snapshot = snapshot;
                WriteJson(_cacheFile, snapshot);
                note = $"HTTP {reply.Http}, usage received";
                break;
            case >= 200 and < 300:
                _policy.OnTransientError(now);
                _status = SourceStatus.Error;
                note = $"HTTP {reply.Http} with an unreadable or unknown body; the last good data is kept";
                Log.Warn("OAuth usage: the response is not JSON or has none of five_hour, seven_day, limits (did the endpoint change?)");
                break;
            case 401 or 403:
                StopUntilCredentialsChangeLocked(now, credentials, reply.Http == 401 ? SourceStatus.TokenExpired : SourceStatus.Error, reply.Http);
                note = $"HTTP {reply.Http}, token rejected; waiting for Claude Code to write new credentials";
                break;
            case 429:
                _policy.OnRateLimited(now, reply.RetryAfter); // a Retry-After over PollPolicy.MaxWait is capped; the log shows both
                _status = SourceStatus.RateLimited;
                note = $"HTTP 429, rate limited (Retry-After: {_lastRetryAfter ?? "absent"})";
                break;
            case 0:
                _policy.OnTransientError(now);
                _status = reply.Offline ? SourceStatus.NoNetwork : SourceStatus.Error;
                note = reply.Failure!;
                break;
            default: // 5xx (a 503 may say how long to wait), other 4xx, redirects (never followed)
                _policy.OnTransientError(now, reply.RetryAfter);
                _status = SourceStatus.Error;
                note = $"HTTP {reply.Http}";
                break;
        }
        SaveStateLocked();
        return new PollResult(true, _status, _lastHttpStatus, note);
    }

    // sentAt: when the rejected request went out; null when nothing was sent (token missing or expired).
    private void StopUntilCredentialsChangeLocked(DateTimeOffset? sentAt, CredentialsStatus credentials, SourceStatus status, int? http)
    {
        _policy.OnUnauthorized(sentAt);
        _credentialsAtFailure = credentials;
        _status = status;
        _lastHttpStatus = http;
        _lastRetryAfter = null;
        SaveStateLocked();
    }

    private DateTimeOffset? AutomaticDueLocked() =>
        _policy.NextPollAt is { } next ? Max(next, _statusLineFreshUntil()) : null;

    private UsagePollState CurrentState() => new(_policy.Export(), _status, _lastHttpStatus, _lastRetryAfter, _credentialsAtFailure,
        AutomaticDueLocked(), _policy.ManualRefreshAt);

    // One-shot timer for the next decision; at least minDelay (no busy loop), at most an hour (re-checks after clock jumps).
    private void ArmTimerLocked(TimeSpan minDelay)
    {
        if (_timer is null || _inFlight)
            return;
        var now = _time.GetUtcNow();
        var due = _policy.WaitingForCredentials ? now + CredentialsRecheck // the watcher usually fires long before
            : _manualPending ? _policy.ManualRefreshAt!.Value
            : AutomaticDueLocked()!.Value;
        var delay = due - now;
        _timer.Change(delay < minDelay ? minDelay : delay > MaxTimerDelay ? MaxTimerDelay : delay, Timeout.InfiniteTimeSpan);
    }

    private void Kick(TimeSpan delay)
    {
        lock (_gate)
        {
            // The network may be back: skip the error backoff (the 60 s floor still holds), unless the status line is fresh.
            if (_status == SourceStatus.NoNetwork && _statusLineFreshUntil() <= _time.GetUtcNow())
                _manualPending = true;
            if (!_inFlight)
                _timer?.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnCredentialsChanged()
    {
        lock (_gate)
        {
            if (_policy.WaitingForCredentials && !_inFlight)
                _timer?.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan); // also debounces Claude Code's write
        }
    }

    // Raised only when availability flips, so true here means "the network just came back".
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable && Status == SourceStatus.NoNetwork)
            Kick(TimeSpan.FromSeconds(3));
    }

    private async Task OnTimerAsync()
    {
        try
        {
            await RunAsync(manual: false);
        }
        catch (Exception e)
        {
            if (!_disposing.IsCancellationRequested) // anything thrown while shutting down is expected
                Log.Error("OAuth usage poll failed", e);
        }
    }

    // Under _gate and the state lock (or in the constructor). Always re-read: the file is small, and a time stamp can
    // miss another process's write. The stamp only keeps a corrupt file from being logged on every decision.
    private void LoadPersisted()
    {
        var stamp = LastWriteUtc(_stateFile);
        var s = ReadJson<UsagePollState>(_stateFile, logErrors: stamp != _stateStamp);
        _stateStamp = stamp;
        if (s is { Policy: not null })
            (_status, _lastHttpStatus, _lastRetryAfter, _credentialsAtFailure) = (s.LastStatus, s.LastHttpStatus, s.LastRetryAfter, s.CredentialsAtFailure);
        _policy.Import(s?.Policy ?? _policy.Export(), _time.GetUtcNow()); // importing also clamps times after a clock change
        if (ReadJson<UsageSnapshot>(_cacheFile) is { Source: UsageSource.OAuth, Extra: not null } cached
            && cached.FetchedAtUtc > (_snapshot?.FetchedAtUtc ?? DateTimeOffset.MinValue))
            _snapshot = cached;
    }

    private bool SaveStateLocked() => WriteJson(_stateFile, CurrentState());

    // Null when another process keeps it longer than a moment (each holds it only for a few small file reads and writes)
    // or when it cannot be created; the caller then sends nothing.
    private FileStream? LockStateFile()
    {
        var path = _stateFile + ".lock";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(25);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Cannot lock {path}: {e.Message}");
                return null;
            }
        }
    }

    private static DateTime LastWriteUtc(string path)
    {
        try
        {
            return File.GetLastWriteTimeUtc(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static T? ReadJson<T>(string path, bool logErrors = true) where T : class
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(file, Json);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            if (logErrors)
                Log.Warn($"Ignoring unreadable {path}: {e.Message}");
            return null;
        }
    }

    // Atomic (temp file + rename); the temp name is per process because the app and --print-usage may write at once.
    private static bool WriteJson<T>(string path, T value)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(value, Json));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Cannot write {path}: {e.Message}");
            try { File.Delete(tmp); } catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    // Http 0 = no response; Offline then tells "cannot reach the server" apart from other failures.
    private sealed record Reply(int Http, RetryConditionHeaderValue? RetryAfter = null, string? Body = null, bool Offline = false, string? Failure = null);
}
