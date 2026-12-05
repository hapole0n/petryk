using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Usage;

/// <summary>
/// Owns both sources and merges them into <see cref="Current"/>. Recomposes when a source changes (at most once per
/// second) and every 30 s, because staleness and assumed resets depend on the clock alone.
/// </summary>
public sealed class UsageService : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30), MinComposeGap = TimeSpan.FromSeconds(1);

    private readonly Lock _gate = new();
    private readonly TimeSpan _staleAfter;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo? _timeZone;
    private readonly ITimer _compose, _tick;
    private DateTimeOffset _lastCompose = DateTimeOffset.MinValue;
    private bool _composePending, _started;
    private UsageView _current;

    /// <param name="timeZone">Null = the local time zone, looked up on every compose (see <see cref="OnTimeChanged"/>).</param>
    public UsageService(StatusLineCacheSource statusLine, OAuthUsageSource oauth, TimeSpan staleAfter,
        TimeProvider? time = null, TimeZoneInfo? timeZone = null)
    {
        StatusLine = statusLine;
        OAuth = oauth;
        _staleAfter = staleAfter;
        _time = time ?? TimeProvider.System;
        _timeZone = timeZone;
        _compose = _time.CreateTimer(_ => Compose(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _tick = _time.CreateTimer(_ => RequestCompose(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _current = Build(_time.GetUtcNow());
    }

    /// <summary>Production wiring: the tap's cache file, Claude Code's credentials, poll state and cache under %LOCALAPPDATA%.</summary>
    public static UsageService Create(AppSettings settings)
    {
        var statusLine = new StatusLineCacheSource(AppPaths.StatusLineCacheFile, TimeSpan.FromSeconds(settings.StatuslineFreshSeconds));
        var oauth = new OAuthUsageSource(new CredentialsReader(AppPaths.CredentialsFile), AppPaths.UsagePollStateFile,
            AppPaths.OAuthUsageCacheFile, TimeSpan.FromSeconds(settings.UsagePollSeconds), () => statusLine.FreshUntil);
        return new UsageService(statusLine, oauth, TimeSpan.FromMinutes(settings.StaleAfterMinutes));
    }

    public StatusLineCacheSource StatusLine { get; }
    public OAuthUsageSource OAuth { get; }

    /// <summary>The newest view. Always read it here: <see cref="ViewChanged"/> deliberately carries no view.</summary>
    public UsageView Current { get { lock (_gate) return _current; } }

    /// <summary>
    /// <see cref="Current"/> changed. Raised on a thread-pool thread, but on the caller's during <see cref="Start"/> and
    /// <see cref="Compose"/>. Rule for the UI: render <see cref="Current"/>, never a view captured earlier; with two
    /// threads composing, the events can arrive in either order.
    /// </summary>
    public event Action? ViewChanged;

    /// <summary>Starts watching, polling and the 30 s tick. Without it the service only composes on demand (--print-usage).</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_started)
                return;
            _started = true;
        }
        foreach (var file in new[] { StatusLine.FilePath, OAuth.StateFile, OAuth.CacheFile })
            DeleteStaleTempFiles(file);
        StatusLine.Changed += RequestCompose;
        OAuth.Changed += RequestCompose;
        StatusLine.Start();
        OAuth.Start();
        _tick.Change(Tick, Tick);
        Compose(); // Current is up to date when Start returns
    }

    /// <summary>Manual refresh (see <see cref="OAuthUsageSource.RefreshNowAsync"/>); its file reads run off the caller's thread.</summary>
    public Task<PollResult> RefreshNowAsync() => Task.Run(OAuth.RefreshNowAsync);

    /// <summary>The UI calls this after resume from sleep. Returns at once; the work runs on the thread pool.</summary>
    public void OnResumedFromSleep()
    {
        OAuth.OnResumedFromSleep();
        Task.Run(() =>
        {
            StatusLine.CheckForChanges();
            RequestCompose();
        });
    }

    /// <summary>The UI calls this on WM_TIMECHANGE (also sent for a new time zone): reset times then show in the new zone.</summary>
    public void OnTimeChanged()
    {
        TimeZoneInfo.ClearCachedData(); // TimeZoneInfo.Local is cached until this
        RequestCompose();
    }

    /// <summary>Builds the view for the current time, stores it in <see cref="Current"/> and raises <see cref="ViewChanged"/>.</summary>
    public UsageView Compose()
    {
        UsageView view;
        lock (_gate)
        {
            _composePending = false;
            var now = _time.GetUtcNow();
            _lastCompose = now;
            view = _current = Build(now);
        }
        ViewChanged?.Invoke();
        return view;
    }

    public void Dispose()
    {
        StatusLine.Changed -= RequestCompose;
        OAuth.Changed -= RequestCompose;
        _tick.Dispose();
        _compose.Dispose();
        StatusLine.Dispose();
        OAuth.Dispose();
    }

    // Coalesces bursts of source events into one compose, at most one per second.
    private void RequestCompose()
    {
        lock (_gate)
        {
            if (_composePending)
                return;
            _composePending = true;
            var wait = _lastCompose + MinComposeGap - _time.GetUtcNow();
            _compose.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    private UsageView Build(DateTimeOffset now) => UsageAggregator.Compose(StatusLine.Snapshot, OAuth.Snapshot, StatusLine.StatusAt(now),
        OAuth.Status, now, _timeZone ?? TimeZoneInfo.Local, _staleAfter);

    // A tap or this app killed between writing <file>.<pid>.tmp and renaming it (Claude Code cancels overlapping status
    // line runs) leaves the temp file behind for good. Only those older than a minute go: a write may be in progress.
    private static void DeleteStaleTempFiles(string file)
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-1); // file times are real time, whatever clock the service runs on
            foreach (var tmp in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(file))!, Path.GetFileName(file) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(tmp) < cutoff)
                    File.Delete(tmp);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort; the folder may not exist yet.
        }
    }
}
