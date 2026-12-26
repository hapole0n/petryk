using System.Diagnostics;
using Petryk.Infrastructure;
using Petryk.Speech;

namespace Petryk.Audio;

/// <summary>
/// Developer stand-in for the microphone (--mic-file): plays a 16 kHz mono WAV file into <see cref="Samples"/> at real-time
/// speed in 20 ms blocks, looping, on its own thread, so the whole app can be checked without speaking or playing sound.
/// The display state and the device setting do not apply to it.
/// </summary>
public sealed class WavFileSource(string path) : IAudioSource
{
    private const int Block = SpeechPipeline.SampleRate / 50;

    private Thread? _thread;
    private volatile bool _stop;
    private MicState _state = new(null, false, MicProblem.None, null);
    private int _sampleErrors;

    public MicState State => Volatile.Read(ref _state);
    public event Action<MicState>? StateChanged;
    public event SamplesHandler? Samples;

    public void Start()
    {
        if (_thread is not null)
            return;
        _thread = new Thread(Run) { Name = "Mic file", IsBackground = true };
        _thread.Start();
    }

    public void Stop() { } // a developer tool: it keeps playing

    public void SetDisplayOn(bool on) { }

    public void Restart(bool afterResume = false) { }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    private void Run()
    {
        var name = Path.GetFileName(path);
        try
        {
            using var wav = new WavFile(path);
            if (wav.Samples == 0)
                throw new InvalidDataException($"{name}: no audio");
            SetState(new($"WAV file {name}", true, MicProblem.None, null));
            var block = new float[Block];
            var clock = Stopwatch.StartNew();
            long sent = 0;
            while (!_stop)
            {
                var n = wav.Read(block);
                if (n == 0)
                {
                    wav.Rewind();
                    continue;
                }
                Deliver(block.AsSpan(0, n));
                sent += n;
                var wait = sent * 1000 / SpeechPipeline.SampleRate - clock.ElapsedMilliseconds;
                if (wait > 0)
                    Thread.Sleep((int)wait);
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetState(new(name, false, MicProblem.Error, e.Message));
        }
    }

    private void Deliver(ReadOnlySpan<float> samples)
    {
        try
        {
            Samples?.Invoke(samples);
        }
        catch (Exception e)
        {
            if (Log.Sample(ref _sampleErrors)) // an exception escaping this thread would end the process
                Log.Error($"Mic file: a samples handler failed (error {_sampleErrors})", e);
        }
    }

    private void SetState(MicState state)
    {
        Volatile.Write(ref _state, state);
        Log.Info($"Mic file state: {state.Problem}{(state.Listening ? ", playing" : "")}, {state.DeviceName}{(state.Detail is { } d ? $": {d}" : "")}");
        try
        {
            StateChanged?.Invoke(state);
        }
        catch (Exception e)
        {
            Log.Error("Mic file: a StateChanged handler failed", e);
        }
    }
}
