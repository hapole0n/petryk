using System.Text;

namespace ClaudePetryk.Audio;

/// <summary>16 kHz mono PCM16 or float32 WAV, read in blocks (tools/kws-bench/KwsBench/Wav.cs): --kws-file and --mic-file.</summary>
internal sealed class WavFile : IDisposable
{
    private readonly BinaryReader _reader;
    private readonly long _dataStart, _dataEnd;
    private readonly bool _float;

    public WavFile(string path)
    {
        _reader = new BinaryReader(File.OpenRead(path));
        try
        {
            var s = _reader.BaseStream;
            var riff = Id();
            _reader.ReadInt32();
            if (riff != "RIFF" || Id() != "WAVE")
                throw new InvalidDataException($"{path}: not a WAVE file");
            int format = 0, channels = 0, rate = 0, bits = 0;
            while (s.Position + 8 <= s.Length)
            {
                var id = Id();
                long size = _reader.ReadUInt32();
                var next = s.Position + size + (size & 1);
                if (id == "fmt ")
                {
                    format = _reader.ReadUInt16();
                    channels = _reader.ReadUInt16();
                    rate = _reader.ReadInt32();
                    _reader.ReadInt32();
                    _reader.ReadUInt16();
                    bits = _reader.ReadUInt16();
                }
                else if (id == "data")
                {
                    _dataStart = s.Position;
                    _dataEnd = size == 0 || s.Position + size > s.Length ? s.Length : s.Position + size; // streamed writers
                    if (format == 0xFFFE)
                        format = bits == 32 ? 3 : 1; // WAVE_FORMAT_EXTENSIBLE
                    _float = format == 3 && bits == 32;
                    if (!(_float || (format == 1 && bits == 16)) || channels != 1 || rate != MicrophoneCapture.SampleRate)
                        throw new InvalidDataException($"{path}: need 16 kHz mono PCM16 or float32, got format {format}, {channels} ch, {rate} Hz, {bits} bit");
                    Samples = (_dataEnd - s.Position) / (_float ? 4 : 2);
                    return;
                }
                s.Position = next;
            }
            throw new InvalidDataException($"{path}: no data chunk");
        }
        catch
        {
            _reader.Dispose();
            throw;
        }
    }

    public long Samples { get; }

    private string Id() => Encoding.ASCII.GetString(_reader.ReadBytes(4));

    /// <summary>Fills the block with samples in -1..1; returns how many, 0 at the end.</summary>
    public int Read(float[] block)
    {
        var n = (int)Math.Min(block.Length, (_dataEnd - _reader.BaseStream.Position) / (_float ? 4 : 2));
        for (var i = 0; i < n; i++)
            block[i] = _float ? Math.Clamp(_reader.ReadSingle(), -1f, 1f) : _reader.ReadInt16() / 32768f;
        return n;
    }

    /// <summary>Back to the first sample (--mic-file loops).</summary>
    public void Rewind() => _reader.BaseStream.Position = _dataStart;

    public void Dispose() => _reader.Dispose();
}
