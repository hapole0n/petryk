namespace Petryk.Audio;

public enum MicProblem { None, NotFound, AccessDenied, DeviceLost, ModelsMissing, PausedDisplayOff, SwitchedOff, Error }

/// <summary>What the microphone does now. Problem None and not listening = not started yet.</summary>
public sealed record MicState(string? DeviceName, bool Listening, MicProblem Problem, string? Detail);

/// <summary>A block of 16 kHz mono float samples in [-1, 1]; the span is valid only during the call.</summary>
public delegate void SamplesHandler(ReadOnlySpan<float> mono16k);

/// <summary>Where the 16 kHz audio comes from: the microphone (MicrophoneCapture in the Windows program), or <see cref="WavFileSource"/>.</summary>
public interface IAudioSource : IDisposable
{
    MicState State { get; }
    event Action<MicState>? StateChanged;
    event SamplesHandler? Samples;
    void Start();

    /// <summary>Stop listening until the next <see cref="Start"/>: nothing would hear the audio (the speech engine failed).</summary>
    void Stop();

    void SetDisplayOn(bool on);

    /// <param name="afterResume">After resume from sleep: skip it when the display-on event has just opened the stream.</param>
    void Restart(bool afterResume = false);
}
