namespace Petryk.Tests;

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
