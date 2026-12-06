using ClaudePetryk.Usage;

namespace ClaudePetryk.UI;

/// <summary>
/// Fake data for --demo: steps through every display state (<see cref="States"/>) every 6 s and raises the finger for 5 s
/// every 15 s. Events come on a timer thread, like <see cref="UsageService.ViewChanged"/>: marshal them to the UI.
/// </summary>
public sealed class DemoDriver(TimeProvider time) : IDisposable
{
    public static readonly TimeSpan StepPeriod = TimeSpan.FromSeconds(6), FingerUp = TimeSpan.FromSeconds(5), FingerDown = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private ITimer? _steps, _finger;
    private int _next;
    private bool _fingerUp;

    public event Action<UsageView>? ViewChanged;
    public event Action<bool>? FingerChanged;

    /// <summary>Starts from the first state (at once) with the finger down.</summary>
    public void Start()
    {
        Stop();
        lock (_gate)
        {
            _next = 0;
            _steps = time.CreateTimer(_ => Step(), null, TimeSpan.Zero, StepPeriod);
            _finger = time.CreateTimer(_ => FlipFinger(), null, FingerDown, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Stops both timers; lowers the finger if it is up.</summary>
    public void Stop()
    {
        bool lower;
        lock (_gate)
        {
            _steps?.Dispose();
            _finger?.Dispose();
            _steps = _finger = null;
            (lower, _fingerUp) = (_fingerUp, false);
        }
        if (lower)
            FingerChanged?.Invoke(false);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// The demo states at <paramref name="nowUtc"/>, in order, built like real data (snapshot → <see cref="UsageAggregator"/>):
    /// normal 42 %/69 % left, amber, red, stale with a reason, assumed resets (≈100 %), no 5h window, per-model extras.
    /// </summary>
    public static IReadOnlyList<(string Name, UsageView View)> States(DateTimeOffset nowUtc, TimeZoneInfo timeZone)
    {
        var five = nowUtc + new TimeSpan(2, 13, 0); // resets in 2 h 13 min
        var week = nowUtc + new TimeSpan(3, 4, 12, 0);
        var fresh = nowUtc - TimeSpan.FromMinutes(1);

        UsageView View(UsageWindow? fiveHour, UsageWindow? sevenDay, DateTimeOffset fetchedAt, SourceStatus statusB = SourceStatus.Ok,
            params NamedUsageWindow[] extra) =>
            UsageAggregator.Compose(new UsageSnapshot(fiveHour, sevenDay, extra, fetchedAt, UsageSource.Demo), null,
                SourceStatus.Ok, statusB, nowUtc, timeZone);

        NamedUsageWindow Model(string name, double used) => new("model:" + name, name, new UsageWindow(used, week));

        return
        [
            ("normal", View(new(58, five), new(31, week), fresh)),
            ("amber", View(new(82, five), new(64, week), fresh)),
            ("red", View(new(96, five), new(81, week), fresh)),
            ("stale", View(new(58, five), new(31, week), nowUtc - TimeSpan.FromMinutes(42), SourceStatus.NoNetwork)),
            // Both resets passed after the last data: ≈100 %; the weekly one repeats, so its next reset is still known.
            ("assumed", View(new(97, nowUtc - TimeSpan.FromMinutes(3)), new(88, nowUtc - TimeSpan.FromMinutes(2)), nowUtc - TimeSpan.FromMinutes(4))),
            ("no-5h", View(null, new(31, week), fresh)),
            ("extras", View(new(58, five), new(31, week), fresh, SourceStatus.Ok, Model("Fable", 12), Model("Opus", 47))),
        ];
    }

    private void Step()
    {
        UsageView view;
        lock (_gate)
        {
            if (_steps is null)
                return;
            var states = States(time.GetUtcNow(), TimeZoneInfo.Local);
            view = states[_next % states.Count].View;
            _next++;
        }
        ViewChanged?.Invoke(view);
    }

    private void FlipFinger()
    {
        bool up;
        lock (_gate)
        {
            if (_finger is null)
                return;
            up = _fingerUp = !_fingerUp;
            _finger.Change(up ? FingerUp : FingerDown, Timeout.InfiniteTimeSpan);
        }
        FingerChanged?.Invoke(up);
    }
}
