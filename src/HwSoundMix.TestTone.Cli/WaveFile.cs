using System.Buffers.Binary;
using System.Text;

namespace HwSoundMix.TestTone.Cli;

internal sealed record WaveInput(int SampleRate, float[][] Channels);

internal sealed class WaveInputException(string code) : Exception
{
    public string Code { get; } = code;
}

internal static class WaveFile
{
    private const int MaxDurationSeconds = 120;
    private static readonly Guid PcmSubformat = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid FloatSubformat = new("00000003-0000-0010-8000-00aa00389b71");

    public static void Write(Stream stream, ReadOnlySpan<short> samples)
    {
        int dataSize = samples.Length * sizeof(short);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataSize);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(TestToneGenerator.SampleRate);
        writer.Write(TestToneGenerator.SampleRate * sizeof(short));
        writer.Write((ushort)sizeof(short));
        writer.Write((ushort)16);
        writer.Write("data"u8);
        writer.Write(dataSize);
        foreach (short sample in samples)
            writer.Write(sample);
    }

    public static WaveInput Read(Stream stream)
    {
        Span<byte> riff = stackalloc byte[12];
        stream.ReadExactly(riff);
        long riffEnd = 8L + BinaryPrimitives.ReadUInt32LittleEndian(riff[4..]);
        if (!riff[..4].SequenceEqual("RIFF"u8) || !riff[8..].SequenceEqual("WAVE"u8) ||
            riffEnd < 12 || riffEnd > stream.Length)
            throw new WaveInputException("BAD_WAV");

        Span<byte> chunk = stackalloc byte[8];
        Span<byte> format = stackalloc byte[40];
        uint formatSize = 0;
        long dataStart = -1;
        uint dataSize = 0;

        while (stream.Position < riffEnd)
        {
            if (riffEnd - stream.Position < chunk.Length)
                throw new WaveInputException("BAD_WAV");
            stream.ReadExactly(chunk);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            long end = stream.Position + size + (size & 1);
            if (end > riffEnd)
                throw new WaveInputException("BAD_WAV");

            if (chunk[..4].SequenceEqual("fmt "u8))
            {
                if (formatSize != 0 || size < 16)
                    throw new WaveInputException("BAD_WAV");
                formatSize = size;
                stream.ReadExactly(format[..(int)Math.Min(size, (uint)format.Length)]);
            }
            else if (chunk[..4].SequenceEqual("data"u8))
            {
                if (dataStart >= 0)
                    throw new WaveInputException("BAD_WAV");
                dataStart = stream.Position;
                dataSize = size;
            }
            stream.Position = end;
        }
        if (formatSize == 0 || dataStart < 0)
            throw new WaveInputException("BAD_WAV");

        int encoding = BinaryPrimitives.ReadUInt16LittleEndian(format);
        int channelCount = BinaryPrimitives.ReadUInt16LittleEndian(format[2..]);
        uint rate = BinaryPrimitives.ReadUInt32LittleEndian(format[4..]);
        uint byteRate = BinaryPrimitives.ReadUInt32LittleEndian(format[8..]);
        int align = BinaryPrimitives.ReadUInt16LittleEndian(format[12..]);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(format[14..]);

        if (encoding == 0xfffe)
        {
            if (formatSize < 40)
                throw new WaveInputException("BAD_WAV");
            int extensionSize = BinaryPrimitives.ReadUInt16LittleEndian(format[16..]);
            int validBits = BinaryPrimitives.ReadUInt16LittleEndian(format[18..]);
            if (extensionSize < 22 || formatSize < 18 + extensionSize)
                throw new WaveInputException("BAD_WAV");
            var subtype = new Guid(format[24..40]);
            encoding = subtype == PcmSubformat ? 1 : subtype == FloatSubformat ? 3 : 0;
            if (validBits < 1 || validBits > bits || (encoding == 3 && validBits != 32))
                throw new WaveInputException("UNSUPPORTED_FORMAT");
        }

        bool supportedEncoding = encoding switch
        {
            1 => bits is 16 or 24 or 32,
            3 => bits == 32,
            _ => false
        };
        if (!supportedEncoding || rate is not (44_100 or 48_000) || channelCount is not (1 or 2))
            throw new WaveInputException("UNSUPPORTED_FORMAT");
        int bytesPerSample = bits / 8;
        if (align != channelCount * bytesPerSample || byteRate != rate * align || dataSize % align != 0)
            throw new WaveInputException("BAD_WAV");

        uint frames = dataSize / (uint)align;
        if (frames > rate * MaxDurationSeconds)
            throw new WaveInputException("TOO_LONG");

        var channels = new float[channelCount][];
        for (int i = 0; i < channelCount; i++)
            channels[i] = new float[frames];

        stream.Position = dataStart;
        Span<byte> buffer = stackalloc byte[8192];
        int framesPerRead = buffer.Length / align;
        for (int first = 0; first < frames; first += framesPerRead)
        {
            int count = Math.Min((int)frames - first, framesPerRead);
            stream.ReadExactly(buffer[..(count * align)]);
            int offset = 0;
            for (int frame = first; frame < first + count; frame++)
            {
                foreach (float[] channel in channels)
                {
                    channel[frame] = ReadSample(buffer.Slice(offset, bytesPerSample), encoding == 3);
                    offset += bytesPerSample;
                }
            }
        }
        return new((int)rate, channels);
    }

    private static float ReadSample(ReadOnlySpan<byte> bytes, bool floatingPoint)
    {
        if (floatingPoint)
        {
            float sample = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            if (!float.IsFinite(sample))
                throw new WaveInputException("BAD_WAV");
            return Math.Clamp(sample, -1, 1);
        }

        return bytes.Length switch
        {
            2 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32_768f,
            3 => ((bytes[2] << 24) | (bytes[1] << 16) | (bytes[0] << 8)) / 2_147_483_648f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2_147_483_648f
        };
    }
}
