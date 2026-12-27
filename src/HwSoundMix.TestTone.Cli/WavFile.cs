using System.Buffers.Binary;
using System.Text;

namespace HwSoundMix.TestTone.Cli;

public static class WavErrorCodes
{
    public const string NotFound = "NOT_FOUND";
    public const string BadWav = "BAD_WAV";
    public const string UnsupportedFormat = "UNSUPPORTED_FORMAT";
    public const string TooLong = "TOO_LONG";
}

public sealed class WavReadException : Exception
{
    public string ErrorCode { get; }

    public WavReadException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}

public sealed record WavAudioData(int SampleRate, double[][] Channels);

public static class WavFile
{
    private const ushort FormatPcm = 1;
    private const ushort FormatIeeeFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    private static readonly byte[] SubTypePcm =
    [
        0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    ];

    private static readonly byte[] SubTypeIeeeFloat =
    [
        0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 0x00,
        0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71
    ];

    public static void WritePcm16Mono(Stream stream, ReadOnlySpan<short> samples, int sampleRate)
    {
        ArgumentNullException.ThrowIfNull(stream);

        int dataSize = checked(samples.Length * sizeof(short));
        int riffSize = checked(36 + dataSize);
        int byteRate = checked(sampleRate * sizeof(short));

        Span<byte> header = stackalloc byte[44];
        Encoding.ASCII.GetBytes("RIFF", header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], (uint)riffSize);
        Encoding.ASCII.GetBytes("WAVE", header[8..12]);
        Encoding.ASCII.GetBytes("fmt ", header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], FormatPcm);
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16);
        Encoding.ASCII.GetBytes("data", header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], (uint)dataSize);

        stream.Write(header);

        const int chunkSamples = 4096;
        byte[] buffer = new byte[chunkSamples * sizeof(short)];
        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(chunkSamples, samples.Length - offset);
            for (int i = 0; i < count; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i * 2, 2), samples[offset + i]);
            }

            stream.Write(buffer, 0, count * sizeof(short));
            offset += count;
        }
    }

    public static WavAudioData ReadFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new WavReadException(WavErrorCodes.NotFound, "Input file not found.");
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Read(stream);
        }
        catch (WavReadException)
        {
            throw;
        }
        catch (FileNotFoundException)
        {
            throw new WavReadException(WavErrorCodes.NotFound, "Input file not found.");
        }
        catch (DirectoryNotFoundException)
        {
            throw new WavReadException(WavErrorCodes.NotFound, "Input file not found.");
        }
    }

    public static WavAudioData Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "Stream must be seekable.");
        }

        long fileLength = stream.Length;
        if (fileLength < 12)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "File is too short to be a WAV file.");
        }

        stream.Position = 0;
        Span<byte> riffHeader = stackalloc byte[12];
        ReadExactOrBadWav(stream, riffHeader);

        if (!riffHeader[0..4].SequenceEqual("RIFF"u8) || !riffHeader[8..12].SequenceEqual("WAVE"u8))
        {
            throw new WavReadException(WavErrorCodes.BadWav, "Missing RIFF/WAVE header.");
        }

        uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(riffHeader[4..8]);
        if (riffSize < 4)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "Invalid RIFF chunk size.");
        }

        long riffEnd = 8L + riffSize;
        if (riffEnd > fileLength)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "RIFF declared size exceeds file length.");
        }

        bool hasFmt = false;
        ushort effectiveFormat = 0;
        bool subFormatSupported = true;
        ushort channelCount = 0;
        uint sampleRate = 0;
        ushort blockAlign = 0;
        ushort bitsPerSample = 0;
        ushort validBitsPerSample = 0;

        bool hasData = false;
        long dataOffset = 0;
        long dataSize = 0;

        Span<byte> chunkHeader = stackalloc byte[8];
        Span<byte> fmtBase = stackalloc byte[16];
        Span<byte> ext = stackalloc byte[24];
        long pos = 12;

        while (pos < riffEnd)
        {
            if (riffEnd - pos < 8)
            {
                throw new WavReadException(WavErrorCodes.BadWav, "Truncated chunk header.");
            }

            stream.Position = pos;
            ReadExactOrBadWav(stream, chunkHeader);

            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..8]);
            long chunkDataStart = pos + 8;
            long chunkDataEnd = chunkDataStart + chunkSize;

            if (chunkDataEnd > riffEnd || chunkDataEnd > fileLength)
            {
                throw new WavReadException(WavErrorCodes.BadWav, "Chunk declared size exceeds file bounds.");
            }

            if (chunkHeader[0..4].SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                {
                    throw new WavReadException(WavErrorCodes.BadWav, "fmt chunk is too small.");
                }

                ReadExactOrBadWav(stream, fmtBase);

                ushort formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmtBase[0..2]);
                channelCount = BinaryPrimitives.ReadUInt16LittleEndian(fmtBase[2..4]);
                sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmtBase[4..8]);
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmtBase[12..14]);
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmtBase[14..16]);
                validBitsPerSample = bitsPerSample;

                if (formatTag == FormatExtensible)
                {
                    if (chunkSize < 40)
                    {
                        throw new WavReadException(WavErrorCodes.BadWav, "WAVE_FORMAT_EXTENSIBLE fmt chunk is too small.");
                    }

                    ReadExactOrBadWav(stream, ext);

                    ushort cbSize = BinaryPrimitives.ReadUInt16LittleEndian(ext[0..2]);
                    if (cbSize < 22)
                    {
                        throw new WavReadException(WavErrorCodes.BadWav, "WAVE_FORMAT_EXTENSIBLE cbSize is invalid.");
                    }

                    validBitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(ext[2..4]);
                    if (validBitsPerSample > bitsPerSample)
                    {
                        throw new WavReadException(WavErrorCodes.BadWav, "validBitsPerSample exceeds bitsPerSample.");
                    }

                    ReadOnlySpan<byte> subFormat = ext[8..24];
                    if (subFormat.SequenceEqual(SubTypePcm))
                    {
                        effectiveFormat = FormatPcm;
                        subFormatSupported = true;
                    }
                    else if (subFormat.SequenceEqual(SubTypeIeeeFloat))
                    {
                        effectiveFormat = FormatIeeeFloat;
                        subFormatSupported = true;
                    }
                    else
                    {
                        effectiveFormat = 0;
                        subFormatSupported = false;
                    }
                }
                else
                {
                    effectiveFormat = formatTag;
                    subFormatSupported = true;
                }

                hasFmt = true;
            }
            else if (chunkHeader[0..4].SequenceEqual("data"u8))
            {
                if (!hasData)
                {
                    hasData = true;
                    dataOffset = chunkDataStart;
                    dataSize = chunkSize;
                }
            }

            long nextPos = chunkDataEnd;
            if ((chunkSize & 1) != 0 && nextPos < riffEnd)
            {
                nextPos++;
            }

            pos = nextPos;
        }

        if (!hasFmt || !hasData)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "Missing required fmt or data chunk.");
        }

        if (channelCount == 0 || sampleRate == 0 || bitsPerSample == 0 || blockAlign == 0)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "Invalid audio format parameters.");
        }

        bool formatOk = subFormatSupported &&
            ((effectiveFormat == FormatPcm && bitsPerSample is 16 or 24 or 32) ||
             (effectiveFormat == FormatIeeeFloat && bitsPerSample == 32));

        if (!formatOk ||
            (validBitsPerSample != 0 && validBitsPerSample != bitsPerSample) ||
            sampleRate is not (44_100 or 48_000) ||
            channelCount is not (1 or 2))
        {
            throw new WavReadException(WavErrorCodes.UnsupportedFormat, "Unsupported WAV format.");
        }

        int bytesPerSample = bitsPerSample / 8;
        int expectedBlockAlign = channelCount * bytesPerSample;
        if (blockAlign != expectedBlockAlign)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "blockAlign does not match channel count and bit depth.");
        }

        if (dataSize % blockAlign != 0)
        {
            throw new WavReadException(WavErrorCodes.BadWav, "data chunk size is not aligned to frame size.");
        }

        long frameCountLong = dataSize / blockAlign;
        long maxFrames = (long)sampleRate * TestToneConstants.MaxDurationSeconds;
        if (frameCountLong > maxFrames)
        {
            throw new WavReadException(WavErrorCodes.TooLong, "Audio duration exceeds 120 seconds.");
        }

        int frameCount = (int)frameCountLong;
        var channels = new double[channelCount][];
        for (int ch = 0; ch < channelCount; ch++)
        {
            channels[ch] = new double[frameCount];
        }

        stream.Position = dataOffset;
        int bufferFrames = Math.Max(1, 65_536 / blockAlign);
        byte[] buffer = new byte[bufferFrames * blockAlign];
        int framesRead = 0;

        while (framesRead < frameCount)
        {
            int toReadFrames = Math.Min(bufferFrames, frameCount - framesRead);
            int toReadBytes = toReadFrames * blockAlign;
            ReadExactOrBadWav(stream, buffer.AsSpan(0, toReadBytes));

            int byteIndex = 0;
            for (int f = 0; f < toReadFrames; f++)
            {
                int frameIndex = framesRead + f;
                for (int ch = 0; ch < channelCount; ch++)
                {
                    ReadOnlySpan<byte> sampleBytes = buffer.AsSpan(byteIndex, bytesPerSample);
                    channels[ch][frameIndex] = DecodeSample(sampleBytes, effectiveFormat, bitsPerSample);
                    byteIndex += bytesPerSample;
                }
            }

            framesRead += toReadFrames;
        }

        return new WavAudioData((int)sampleRate, channels);
    }

    private static double DecodeSample(ReadOnlySpan<byte> bytes, ushort format, ushort bitsPerSample)
    {
        if (format == FormatIeeeFloat)
        {
            float f = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                throw new WavReadException(WavErrorCodes.BadWav, "Non-finite float sample encountered.");
            }

            return f;
        }

        return bitsPerSample switch
        {
            16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768.0,
            24 => DecodeInt24(bytes) / 8388608.0,
            32 => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648.0,
            _ => throw new WavReadException(WavErrorCodes.UnsupportedFormat, "Unsupported bit depth.")
        };
    }

    private static int DecodeInt24(ReadOnlySpan<byte> bytes)
    {
        int value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    private static void ReadExactOrBadWav(Stream stream, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read == 0)
            {
                throw new WavReadException(WavErrorCodes.BadWav, "Unexpected end of WAV file.");
            }

            totalRead += read;
        }
    }
}
