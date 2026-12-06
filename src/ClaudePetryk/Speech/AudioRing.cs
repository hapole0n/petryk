namespace ClaudePetryk.Speech;

/// <summary>
/// Single-producer single-consumer ring of samples, lock-free. The producer never blocks or waits: when the consumer falls more
/// than the capacity behind, the oldest samples are overwritten; the consumer notices, skips past them (plus a quarter of the
/// capacity of headroom, so it does not keep racing the producer) and counts them in <see cref="Dropped"/>.
/// </summary>
internal sealed class AudioRing(int capacity)
{
    private readonly float[] _buf = new float[capacity];
    private long _written;  // producer: samples published
    private long _writing;  // producer: end of the samples being written, announced before they are copied in
    private long _read;     // consumer

    /// <summary>Consumer: samples skipped because the producer overwrote them.</summary>
    public long Dropped { get; private set; }

    /// <summary>Producer only.</summary>
    public void Write(ReadOnlySpan<float> data)
    {
        var end = _written + data.Length;
        if (data.Length > _buf.Length)
            data = data[^_buf.Length..];
        Interlocked.Exchange(ref _writing, end); // full fence: announced before any sample changes
        var at = (int)((end - data.Length) % _buf.Length);
        var first = Math.Min(data.Length, _buf.Length - at);
        data[..first].CopyTo(_buf.AsSpan(at));
        data[first..].CopyTo(_buf);
        Volatile.Write(ref _written, end);
    }

    /// <summary>Consumer only: fills <paramref name="block"/> with the next samples, or returns false when fewer are waiting.</summary>
    public bool TryRead(Span<float> block)
    {
        while (true)
        {
            var written = Volatile.Read(ref _written);
            if (written - _read > _buf.Length)
                SkipTo(written - _buf.Length + _buf.Length / 4);
            if (written - _read < block.Length)
                return false;
            var at = (int)(_read % _buf.Length);
            var first = Math.Min(block.Length, _buf.Length - at);
            _buf.AsSpan(at, first).CopyTo(block);
            _buf.AsSpan(0, block.Length - first).CopyTo(block[first..]);
            Interlocked.MemoryBarrier(); // the copy is done before we look at what the producer has started to write
            var writing = Volatile.Read(ref _writing);
            if (writing - _read <= _buf.Length)
            {
                _read += block.Length;
                return true;
            }
            SkipTo(writing - _buf.Length + _buf.Length / 4); // part of the block was overwritten while we copied it
        }
    }

    private void SkipTo(long position)
    {
        Dropped += position - _read;
        _read = position;
    }
}
