using ClaudePetryk.Infrastructure;
using NAudio.Wave;

namespace ClaudePetryk.Audio;

/// <summary>
/// Debug only, for settings.json "debugSaveLastTrigger" (default off): keeps the last 8 s of 16 kHz audio in memory and,
/// after <see cref="SaveLast"/>, writes the audio around the trigger to <see cref="DefaultPath"/> (16-bit PCM, overwritten).
/// Disabled: no buffer is allocated and no file is ever written. audio is never stored otherwise, so turning
/// the option off stops the recorder and deletes the file (<see cref="Stop"/>, <see cref="DeleteLast"/>).
/// </summary>
public sealed class DebugTriggerRecorder
{
    private const int Rate = MicrophoneCapture.SampleRate;
    private const int RingSeconds = 8;

    public static string DefaultPath { get; } = Path.Combine(AppPaths.LocalDir, "debug", "last_trigger.wav");

    private readonly float[]? _ring;
    private readonly string _path;
    private readonly Lock _gate = new();
    private long _total; // samples pushed so far
    private (long Start, long End)? _pending;
    private bool _stopped;

    public DebugTriggerRecorder(bool enabled, string? path = null)
    {
        _path = path ?? DefaultPath;
        if (enabled)
            _ring = new float[RingSeconds * Rate];
    }

    public bool Enabled => _ring is not null;

    /// <summary>Completes when the last requested file has been written; set under the lock.</summary>
    internal Task Written { get; private set; } = Task.CompletedTask;

    /// <summary>The option was turned off: no file is started from now on. Completes when one already started is written.</summary>
    public Task Stop()
    {
        lock (_gate)
        {
            (_stopped, _pending) = (true, null);
            return Written;
        }
    }

    /// <summary>Deletes the recording and a leftover temporary file; an IO error is logged.</summary>
    public static void DeleteLast(string? path = null)
    {
        path ??= DefaultPath;
        foreach (var file in new[] { path, path + ".tmp" })
        {
            try
            {
                if (File.Exists(file)) // File.Delete throws when the folder is missing too
                    File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Debug: could not delete {file}: {e.Message}");
            }
        }
    }

    /// <summary>Capture thread: appends to the ring. The file is written on the thread pool, never here.</summary>
    public void Push(ReadOnlySpan<float> mono16k)
    {
        if (_ring is null)
            return;
        lock (_gate)
        {
            var skip = Math.Max(0, mono16k.Length - _ring.Length); // only the newest 8 s fit
            _total += skip;
            mono16k = mono16k[skip..];
            var at = (int)(_total % _ring.Length);
            var first = Math.Min(mono16k.Length, _ring.Length - at);
            mono16k[..first].CopyTo(_ring.AsSpan(at));
            mono16k[first..].CopyTo(_ring);
            _total += mono16k.Length;
            if (_pending is { } p && _total >= p.End)
            {
                _pending = null;
                var clip = new float[p.End - Math.Max(p.Start, _total - _ring.Length)];
                for (var i = 0; i < clip.Length; i++)
                    clip[i] = _ring[(int)((p.End - clip.Length + i) % _ring.Length)];
                WriteLater(clip); // under the lock, so Stop sees every write that was started
            }
        }
    }

    // A lambda in Push would allocate its closure on every call (the captured local lives in the method scope).
    private void WriteLater(float[] clip) => Written = Task.Run(() => Write(clip));

    /// <summary>Marks a trigger now: the file gets <paramref name="before"/> of audio before it and <paramref name="after"/> after it, once that has arrived.</summary>
    public void SaveLast(TimeSpan before, TimeSpan after)
    {
        if (_ring is null)
            return;
        lock (_gate)
        {
            if (_stopped)
                return;
            var end = _total + (long)(after.TotalSeconds * Rate);
            _pending = (Math.Max(Math.Max(0, _total - (long)(before.TotalSeconds * Rate)), end - _ring.Length), end);
        }
    }

    private void Write(float[] clip)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            using (var writer = new WaveFileWriter(tmp, new WaveFormat(Rate, 16, 1)))
                foreach (var s in clip)
                    writer.WriteSample(Math.Clamp(s, -1f, 1f));
            File.Move(tmp, _path, overwrite: true);
            Log.Info($"Debug: wrote {clip.Length / (double)Rate:0.0} s around the last trigger to {_path}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Debug: could not write {_path}: {e.Message}");
        }
    }
}
