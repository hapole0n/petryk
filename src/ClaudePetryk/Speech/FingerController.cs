namespace ClaudePetryk.Speech;

/// <param name="Hold">FINGER stays this long after the last speech (or the last word, when nobody is speaking).</param>
/// <param name="Max">FINGER never lasts longer than this after the last word (a TV that keeps talking).</param>
/// <param name="Cooldown">After FINGER ends, words are ignored for this long.</param>
public sealed record FingerOptions(TimeSpan Hold, TimeSpan Max, TimeSpan Cooldown);

/// <summary>
/// When the hare raises its finger: a word starts FINGER; it holds while the VAD hears speech and ends
/// <see cref="FingerOptions.Hold"/> after the speech (or the word) stops, at the latest <see cref="FingerOptions.Max"/> after
/// the last word; a repeated word extends both. Then words are ignored for <see cref="FingerOptions.Cooldown"/>. Speech alone
/// never starts FINGER. Options are read on every call. No timers of its own: call <see cref="Tick"/> after the delay it
/// returned. Not thread-safe: use it from one thread.
/// </summary>
public sealed class FingerController(TimeProvider time, Func<FingerOptions> options)
{
    private bool _speaking;
    private DateTimeOffset _lastWord;
    private DateTimeOffset _speechEnd = DateTimeOffset.MinValue;
    private DateTimeOffset? _headSince; // when the last FINGER ended

    public bool IsFinger { get; private set; }

    /// <summary>Raised inside OnWord, OnSpeech and Tick, on the caller's thread.</summary>
    public event Action<bool>? FingerChanged;

    public void OnWord()
    {
        var now = time.GetUtcNow();
        Advance(now);
        if (!IsFinger && _headSince is { } head && now < head + options().Cooldown)
            return;
        _lastWord = now;
        if (!IsFinger)
            Set(true);
    }

    public void OnSpeech(bool speaking)
    {
        var now = time.GetUtcNow();
        Advance(now);
        if (_speaking && !speaking)
            _speechEnd = now;
        _speaking = speaking;
    }

    /// <summary>Advances to now; returns the delay until FINGER may end, or null in HEAD (nothing to wait for).</summary>
    public TimeSpan? Tick()
    {
        var now = time.GetUtcNow();
        Advance(now);
        return IsFinger ? End() - now : null;
    }

    private DateTimeOffset End()
    {
        var o = options();
        var cap = _lastWord + o.Max;
        if (_speaking)
            return cap;
        var hold = (_speechEnd > _lastWord ? _speechEnd : _lastWord) + o.Hold;
        return hold < cap ? hold : cap;
    }

    // A deadline that passed between calls ends FINGER at the deadline, so the cooldown does not depend on when Tick ran.
    private void Advance(DateTimeOffset now)
    {
        if (!IsFinger || now < End())
            return;
        _headSince = End();
        Set(false);
    }

    private void Set(bool finger)
    {
        IsFinger = finger;
        FingerChanged?.Invoke(finger);
    }
}
