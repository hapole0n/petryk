using ClaudePetryk.Infrastructure;

namespace ClaudePetryk.Usage;

/// <summary>
/// Source A at run time: watches statusline_rate_limits.json (the tap replaces it atomically) and parses it with
/// <see cref="StatusLineCacheParser"/>. A watcher event is debounced; a cheap time+size check every 15 s catches missed events.
/// The last good snapshot survives an unreadable file, and each new one is merged into it (see <see cref="Merge"/>).
/// </summary>
public sealed class StatusLineCacheSource(string path, TimeSpan freshFor) : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250), FallbackCheck = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private UsageSnapshot? _snapshot;
    private SourceStatus _readStatus = SourceStatus.ClaudeCodeNotSeen;
    private (DateTime Time, long Size) _stamp;
    private FileSystemWatcher? _watcher;
    private Timer? _debounce, _fallback;

    public string FilePath { get; } = path;

    /// <summary>Snapshot or read status changed (thread-pool thread).</summary>
    public event Action? Changed;

    public UsageSnapshot? Snapshot { get { lock (_gate) return _snapshot; } }

    /// <summary>Until when the data is fresh enough to skip source B; MinValue when there is none.</summary>
    public DateTimeOffset FreshUntil => Snapshot is { } s ? s.FetchedAtUtc + freshFor : DateTimeOffset.MinValue;

    /// <summary>Ok while the data is younger than freshFor, Error while the file is unreadable, else ClaudeCodeNotSeen.</summary>
    public SourceStatus StatusAt(DateTimeOffset nowUtc)
    {
        lock (_gate)
            return _readStatus == SourceStatus.Error ? SourceStatus.Error
                : _snapshot is { } s && nowUtc - s.FetchedAtUtc <= freshFor ? SourceStatus.Ok
                : SourceStatus.ClaudeCodeNotSeen;
    }

    /// <summary>Reads the file now, then watches it.</summary>
    public void Start()
    {
        Reload();
        lock (_gate)
        {
            if (_fallback is not null)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!); // our own folder; the tap may not have run yet
            _debounce = new Timer(_ => ReloadWithRetry());
            _fallback = new Timer(_ => CheckForChanges(), null, FallbackCheck, FallbackCheck);
            _watcher = FileWatch.Start(FilePath, () => _debounce?.Change(Debounce, Timeout.InfiniteTimeSpan));
        }
    }

    /// <summary>Re-reads the file only if its time or size changed.</summary>
    public void CheckForChanges()
    {
        bool changed;
        lock (_gate)
            changed = Stamp() != _stamp;
        if (changed)
            ReloadWithRetry();
    }

    /// <summary>Reads and parses the file now; returns the read status (Error = unreadable or invalid).</summary>
    public SourceStatus Reload()
    {
        bool changed;
        SourceStatus status;
        lock (_gate)
        {
            _stamp = Stamp();
            (var snapshot, status) = StatusLineCacheParser.ReadFile(FilePath, DateTimeOffset.UtcNow, freshFor);
            changed = status != _readStatus || (snapshot is not null && snapshot.FetchedAtUtc != _snapshot?.FetchedAtUtc);
            _readStatus = status;
            _snapshot = snapshot is null ? _snapshot : Merge(_snapshot, snapshot);
        }
        if (changed)
            Changed?.Invoke();
        return status;
    }

    /// <summary>
    /// Claude Code drops a window once its resets_at passes, and every session (idle ones too) writes the numbers of its
    /// own last API response. So: a window dropped after its reset is kept (the view shows it as ≈100 %), within one
    /// window the higher usage wins (it never goes down before the reset), and an older window never replaces a newer one.
    /// </summary>
    private static UsageSnapshot Merge(UsageSnapshot? previous, UsageSnapshot next)
    {
        UsageWindow? Pick(UsageWindow? old, UsageWindow? fresh) => (old, fresh) switch
        {
            (null, _) => fresh,
            ({ } o, null) => o.ResetsAtUtc <= next.FetchedAtUtc ? o : null,
            ({ ResetsAtUtc: { } oldReset } o, { ResetsAtUtc: { } newReset } f) =>
                oldReset == newReset ? (o.UsedPct > f.UsedPct ? o : f) : oldReset > newReset ? o : f,
            _ => fresh, // no reset time: the two windows cannot be told apart
        };
        // shortcut: extras (spend_limit) are taken as written, not merged; merge them too if A ever reports more windows.
        return previous is null ? next
            : next with { FiveHour = Pick(previous.FiveHour, next.FiveHour), SevenDay = Pick(previous.SevenDay, next.SevenDay) };
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _watcher?.Dispose();
            _debounce?.Dispose();
            _fallback?.Dispose();
            (_watcher, _debounce, _fallback) = (null, null, null);
        }
    }

    // A writer without an atomic replace can be caught mid-write: give it a moment, then try again.
    private void ReloadWithRetry()
    {
        for (var attempt = 1; Reload() == SourceStatus.Error && attempt < 3 && File.Exists(FilePath); attempt++)
            Thread.Sleep(200);
    }

    private (DateTime, long) Stamp()
    {
        var file = new FileInfo(FilePath);
        return file.Exists ? (file.LastWriteTimeUtc, file.Length) : default;
    }
}
