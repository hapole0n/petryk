using System.Text;

namespace KwsBench;

/// <summary>Streams samples from a 16 kHz mono WAV file (16-bit PCM or 32-bit float).</summary>
sealed class WavReader : IDisposable
{
    readonly BinaryReader br;
    readonly long dataEnd;
    readonly bool isFloat;

    public WavReader(string path)
    {
        br = new BinaryReader(File.OpenRead(path));
        try
        {
            if (Id() != "RIFF") throw new InvalidDataException($"{path}: not a RIFF file");
            br.ReadInt32();
            if (Id() != "WAVE") throw new InvalidDataException($"{path}: not a WAVE file");
            int format = 0, channels = 0, rate = 0, bits = 0;
            var s = br.BaseStream;
            while (s.Position + 8 <= s.Length)
            {
                string id = Id();
                long size = br.ReadUInt32();
                if (id == "fmt ")
                {
                    long next = s.Position + size + (size & 1);
                    format = br.ReadUInt16(); channels = br.ReadUInt16(); rate = br.ReadInt32();
                    br.ReadInt32(); br.ReadUInt16(); bits = br.ReadUInt16();
                    s.Position = next;
                }
                else if (id == "data")
                {
                    // 0 / 0xFFFFFFFF sizes come from streamed writers: read to the end of the file then.
                    dataEnd = size == 0 || s.Position + size > s.Length ? s.Length : s.Position + size;
                    if (format == 0xFFFE) format = bits == 32 ? 3 : 1; // WAVE_FORMAT_EXTENSIBLE: trust the bit depth
                    isFloat = format == 3 && bits == 32;
                    if (!(isFloat || (format == 1 && bits == 16)) || channels != 1 || rate != 16000)
                        throw new InvalidDataException($"{path}: need 16 kHz mono PCM16/float32, got format {format}, {channels} ch, {rate} Hz, {bits} bit");
                    return;
                }
                else s.Position += size + (size & 1);
            }
            throw new InvalidDataException($"{path}: no data chunk");
        }
        catch { br.Dispose(); throw; }
    }

    string Id() => Encoding.ASCII.GetString(br.ReadBytes(4));

    /// <summary>Fills both buffers (float in [-1, 1], int16 for Vosk); returns the sample count, 0 at the end.</summary>
    public int Read(float[] f, short[] s)
    {
        int bytesPer = isFloat ? 4 : 2;
        int n = (int)Math.Min(f.Length, (dataEnd - br.BaseStream.Position) / bytesPer);
        for (int i = 0; i < n; i++)
        {
            if (isFloat)
            {
                float v = Math.Clamp(br.ReadSingle(), -1f, 1f);
                f[i] = v; s[i] = (short)Math.Round(v * 32767);
            }
            else
            {
                short v = br.ReadInt16();
                s[i] = v; f[i] = v / 32768f;
            }
        }
        return Math.Max(n, 0);
    }

    public void Dispose() => br.Dispose();
}
