namespace ClaudePetryk.Rendering;

/// <summary>
/// Decides which hare frame to show. It has no timers: call <see cref="Tick"/> when the delay it returned has passed and
/// right after <see cref="SetFinger"/>; it advances to TimeProvider.GetUtcNow() and returns the delay to the next change.
/// HEAD: head_idle, head_blink after 3-8 s of idle; now and then head_ear (~every 20-40 s) or head_nose (~every 15-30 s)
/// instead of a blink. FINGER: to_finger, then finger_idle until SetFinger(false), then to_head. A transition that has
/// started plays to its end, then follows the latest request. No frame is shown for less than 84 ms (12 fps), interruptions
/// included. Not thread-safe: use it from one thread.
/// </summary>
public sealed class HareAnimator
{
    public static readonly TimeSpan MinFrame = TimeSpan.FromMilliseconds(84);
    private static readonly string[] Required = ["head_idle", "head_blink", "head_ear", "head_nose", "to_finger", "finger_idle", "to_head"];

    private enum Mode { Head, HeadAction, ToFinger, Finger, ToHead }

    private readonly SpriteAtlas _atlas;
    private readonly TimeProvider _time;
    private readonly Random _random;

    private Mode _mode;
    private SpriteAnimation _anim = null!;
    private int _index;
    private DateTimeOffset _frameStart;  // when the current frame appeared
    private DateTimeOffset _frameEnd;    // when it is due to end; MaxValue for a one-frame loop
    private DateTimeOffset _actionAt;    // Head: when the next blink, ear twitch or nose wiggle starts
    private DateTimeOffset _earAt, _noseAt;
    private DateTimeOffset _requestAt;   // when the last SetFinger change came in
    private bool _wantFinger;

    public HareAnimator(SpriteAtlas atlas, TimeProvider time, Random random)
    {
        if (Required.FirstOrDefault(n => !atlas.Animations.ContainsKey(n)) is { } missing)
            throw new ArgumentException($"The sprite atlas has no '{missing}' animation.", nameof(atlas));
        (_atlas, _time, _random) = (atlas, time, random);
        var now = time.GetUtcNow();
        _requestAt = now;
        _earAt = now + Seconds(20, 40);
        _noseAt = now + Seconds(15, 30);
        StartIdle(now);
    }

    /// <summary>The last SetFinger value: true from SetFinger(true) to SetFinger(false), transitions included.</summary>
    public bool IsFinger => _wantFinger;

    public string CurrentFrame => _anim.Frames[_index].Frame;

    public string CurrentAnimation { get; private set; } = "";

    /// <summary>Word heard (true) or the hold ended (false). Repeating the current value changes nothing. Call Tick() next.</summary>
    public void SetFinger(bool on)
    {
        var now = _time.GetUtcNow();
        Advance(now);
        if (on == _wantFinger)
            return;
        _wantFinger = on;
        _requestAt = now;
    }

    /// <summary>Advances to now; returns the delay until the next frame change, or null when nothing is scheduled.</summary>
    public TimeSpan? Tick()
    {
        var now = _time.GetUtcNow();
        Advance(now);
        var next = NextChange();
        return next == DateTimeOffset.MaxValue ? null : next - now;
    }

    private void Advance(DateTimeOffset now)
    {
        if (now < _frameStart)
            Shift(now - _frameStart); // the wall clock went back: keep the schedule relative to the current frame
        // A step starts the new frame at now (not at the time it was due), so a late Tick never shortens the next frame.
        for (var i = 0; i < 4 && NextChange() <= now; i++)
            Step(now);
    }

    private DateTimeOffset NextChange() => _mode switch
    {
        Mode.Head => Min(Min(_frameEnd, _actionAt), _wantFinger ? Pending() : DateTimeOffset.MaxValue),
        Mode.HeadAction => _wantFinger ? Min(_frameEnd, Pending()) : _frameEnd,
        Mode.Finger => _wantFinger ? _frameEnd : Min(_frameEnd, Pending()),
        _ => _frameEnd, // to_finger and to_head play to their end
    };

    private DateTimeOffset Pending() => Max(_requestAt, _frameStart + MinFrame);

    private void Step(DateTimeOffset now)
    {
        if (_wantFinger && _mode is Mode.Head or Mode.HeadAction)
            Start(Mode.ToFinger, "to_finger", now);
        else if (!_wantFinger && _mode == Mode.Finger)
            Start(Mode.ToHead, "to_head", now);
        else if (_mode == Mode.Head && now >= _actionAt)
            StartAction(now);
        else if (_index + 1 < _anim.Frames.Count || _anim.Loop)
            ShowFrame((_index + 1) % _anim.Frames.Count, now);
        else if (_mode == Mode.ToFinger)
            Start(_wantFinger ? Mode.Finger : Mode.ToHead, _wantFinger ? "finger_idle" : "to_head", now);
        else if (_mode == Mode.ToHead && _wantFinger)
            Start(Mode.ToFinger, "to_finger", now);
        else
            StartIdle(now); // head_blink, head_ear, head_nose or to_head finished
    }

    private void StartIdle(DateTimeOffset now)
    {
        Start(Mode.Head, "head_idle", now);
        _actionAt = now + Seconds(3, 8);
    }

    // Ear and nose run on their own clocks and take the place of the next blink once due.
    private void StartAction(DateTimeOffset now)
    {
        if (now >= _earAt)
        {
            _earAt = now + Seconds(20, 40);
            Start(Mode.HeadAction, "head_ear", now);
        }
        else if (now >= _noseAt)
        {
            _noseAt = now + Seconds(15, 30);
            Start(Mode.HeadAction, "head_nose", now);
        }
        else
            Start(Mode.HeadAction, "head_blink", now);
    }

    private void Start(Mode mode, string name, DateTimeOffset now)
    {
        _mode = mode;
        CurrentAnimation = name;
        _anim = _atlas.Animations[name];
        ShowFrame(0, now);
    }

    private void ShowFrame(int index, DateTimeOffset now)
    {
        _index = index;
        _frameStart = now;
        _frameEnd = _anim.Loop && _anim.Frames.Count == 1
            ? DateTimeOffset.MaxValue
            : now + TimeSpan.FromMilliseconds(Math.Max(_anim.Frames[index].Ms, MinFrame.TotalMilliseconds));
    }

    private void Shift(TimeSpan by)
    {
        _frameStart += by;
        if (_frameEnd != DateTimeOffset.MaxValue)
            _frameEnd += by;
        _actionAt += by;
        _earAt += by;
        _noseAt += by;
        _requestAt += by;
    }

    private TimeSpan Seconds(double min, double max) => TimeSpan.FromSeconds(min + _random.NextDouble() * (max - min));

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
