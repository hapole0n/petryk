using System.Runtime.InteropServices;
using Petryk.Speech;

namespace Petryk.Audio;

/// <summary>
/// Fallback when the endpoint refuses WASAPI's own conversion: the shared-mode mix format (IEEE float or 16-bit PCM,
/// any channels, any rate) to 16 kHz mono float. Buffers grow only for a packet larger than any before, so a steady
/// stream allocates nothing. Capture thread only.
/// </summary>
internal sealed class SoftwareConverter
{
    private readonly int _channels, _blockAlign;
    private readonly bool _isFloat;
    private readonly SincResampler? _resampler;
    private float[] _mono = [], _out = [];

    /// <param name="sampleRate">Rate of the packets in Hz.</param>
    /// <param name="channels">Interleaved channels.</param>
    /// <param name="bitsPerSample">32 for float, 16 for PCM; everything else is refused.</param>
    /// <param name="isFloat">IEEE float instead of integer PCM.</param>
    public SoftwareConverter(int sampleRate, int channels, int bitsPerSample, bool isFloat)
    {
        if (bitsPerSample != (isFloat ? 32 : 16))
            throw new NotSupportedException($"Unsupported capture format: {bitsPerSample} bit {(isFloat ? "float" : "PCM")}");
        (_isFloat, _channels, _blockAlign) = (isFloat, channels, channels * bitsPerSample / 8);
        if (sampleRate != SpeechPipeline.SampleRate)
            _resampler = new SincResampler(sampleRate, SpeechPipeline.SampleRate);
        Description = $"software downmix and resampler: {sampleRate} Hz {channels} ch {(isFloat ? "float" : "16-bit")} -> 16000 Hz mono float";
    }

    public string Description { get; }

    /// <summary>One packet in; the 16 kHz mono samples it completes out (a view of an internal buffer, valid until the next call).</summary>
    public ReadOnlySpan<float> Convert(ReadOnlySpan<byte> packet)
    {
        var frames = packet.Length / _blockAlign;
        if (_mono.Length < frames)
            _mono = new float[frames];
        var mono = _mono.AsSpan(0, frames);
        if (_isFloat)
            Downmix(MemoryMarshal.Cast<byte, float>(packet[..(frames * _blockAlign)]), _channels, mono);
        else
            Downmix(MemoryMarshal.Cast<byte, short>(packet[..(frames * _blockAlign)]), _channels, mono);
        if (_resampler is null)
            return mono;
        var max = _resampler.MaxOutput(frames);
        if (_out.Length < max)
            _out = new float[max];
        return _out.AsSpan(0, _resampler.Process(mono, _out));
    }

    /// <summary>Mono = the mean of the channels of each interleaved frame.</summary>
    internal static void Downmix(ReadOnlySpan<float> interleaved, int channels, Span<float> mono)
    {
        for (int f = 0, i = 0; f < mono.Length; f++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += interleaved[i++];
            mono[f] = sum / channels;
        }
    }

    /// <summary>16-bit PCM: as above, scaled to [-1, 1).</summary>
    internal static void Downmix(ReadOnlySpan<short> interleaved, int channels, Span<float> mono)
    {
        var scale = 1f / (32768f * channels);
        for (int f = 0, i = 0; f < mono.Length; f++)
        {
            var sum = 0;
            for (var c = 0; c < channels; c++)
                sum += interleaved[i++];
            mono[f] = sum * scale;
        }
    }
}

/// <summary>
/// One-channel windowed-sinc resampler between any two rates. The low-pass sits at 90 % of the lower Nyquist (7.2 kHz for
/// 16 kHz out), Blackman window over 16 zero crossings, kernel from a table with linear interpolation. Allocation-free
/// in steady state (its buffer grows only for a larger block than before).
/// </summary>
internal sealed class SincResampler
{
    private const int Zeros = 16, Steps = 128;
    private const double Cutoff = 0.9;
    private readonly double _step, _scale, _gain;
    private readonly int _half;
    private readonly float[] _kernel = new float[Zeros * Steps + 2];
    private float[] _buf;
    private int _len;
    private double _pos;

    public SincResampler(int inputRate, int outputRate)
    {
        _step = (double)inputRate / outputRate;
        var width = Math.Max(1.0, _step) / Cutoff; // input samples per zero crossing
        _scale = Steps / width;
        _half = (int)Math.Ceiling(Zeros * width);
        double area = 0;
        for (var i = 0; i <= Zeros * Steps; i++)
        {
            var x = (double)i / Steps; // in zero crossings
            var sinc = i == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
            var window = 0.42 + 0.5 * Math.Cos(Math.PI * x / Zeros) + 0.08 * Math.Cos(2 * Math.PI * x / Zeros);
            _kernel[i] = (float)(sinc * window);
            area += (i == 0 ? 1 : 2) * _kernel[i];
        }
        _gain = Steps / (area * width); // unity gain at DC
        _buf = new float[2 * _half + 8192];
        _pos = _len = _half; // a half kernel of silence before the first sample keeps the timing exact
    }

    /// <summary>The most samples <see cref="Process"/> can return for <paramref name="inputCount"/> new input samples.</summary>
    public int MaxOutput(int inputCount) => (int)Math.Ceiling((inputCount + 1) / _step) + 2;

    /// <summary>Appends <paramref name="input"/> and writes every output sample whose kernel window is complete; returns how many.</summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (_len + input.Length > _buf.Length)
            Array.Resize(ref _buf, _len + 2 * input.Length);
        input.CopyTo(_buf.AsSpan(_len));
        _len += input.Length;
        var n = 0;
        while (n < output.Length && (int)_pos + _half < _len)
        {
            var center = (int)_pos;
            var frac = _pos - center;
            double acc = 0;
            for (var k = 1 - _half; k <= _half; k++)
            {
                var u = Math.Abs(k - frac) * _scale;
                var i = (int)u;
                if (i < Zeros * Steps)
                    acc += _buf[center + k] * (_kernel[i] + (_kernel[i + 1] - _kernel[i]) * (float)(u - i));
            }
            output[n++] = (float)(acc * _gain);
            _pos += _step;
        }
        var drop = Math.Min((int)_pos - _half + 1, _len); // the oldest sample the next output still needs
        if (drop > 0)
        {
            _buf.AsSpan(drop, _len - drop).CopyTo(_buf);
            _len -= drop;
            _pos -= drop;
        }
        return n;
    }
}
