using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.Mixing;

public enum SampleFormat { Int16, Float32 }

public static class SampleConverter
{
    public static int ToMono(ReadOnlySpan<byte> source, SampleFormat format,
        int sampleRate, int channels, Span<float> destination)
    {
        if (sampleRate != MixFormat.SampleRate)
            throw new NotSupportedException($"Unsupported sample rate: {sampleRate}.");
        if (channels is not (1 or 2))
            throw new NotSupportedException($"Unsupported channel count: {channels}.");

        int sampleBytes = format switch
        {
            SampleFormat.Int16 => sizeof(short),
            SampleFormat.Float32 => sizeof(float),
            _ => throw new NotSupportedException($"Unsupported sample format: {format}.")
        };

        int frameBytes = sampleBytes * channels;
        if (source.Length % frameBytes != 0)
            throw new ArgumentException("Source byte length must align to complete frames.", nameof(source));

        int frames = source.Length / frameBytes;
        if (destination.Length < frames)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        if (format == SampleFormat.Int16)
        {
            if (channels == 1)
            {
                for (int i = 0; i < frames; i++)
                    destination[i] = ReadInt16LittleEndian(source.Slice(i * 2, 2)) / 32_768f;
            }
            else
            {
                for (int i = 0; i < frames; i++)
                {
                    int offset = i * 4;
                    int left = ReadInt16LittleEndian(source.Slice(offset, 2));
                    int right = ReadInt16LittleEndian(source.Slice(offset + 2, 2));
                    destination[i] = (left + right) / 65_536f;
                }
            }
        }
        else if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
                destination[i] = ReadSingleLittleEndian(source.Slice(i * 4, 4));
        }
        else
        {
            for (int i = 0; i < frames; i++)
            {
                int offset = i * 8;
                float left = ReadSingleLittleEndian(source.Slice(offset, 4));
                float right = ReadSingleLittleEndian(source.Slice(offset + 4, 4));
                destination[i] = left * 0.5f + right * 0.5f;
            }
        }

        return frames;
    }

    public static void ToInt16(ReadOnlySpan<float> source, Span<short> destination)
    {
        if (destination.Length < source.Length)
            throw new ArgumentException("Destination span is too short.", nameof(destination));

        for (int i = 0; i < source.Length; i++)
        {
            float value = source[i];
            if (!float.IsFinite(value))
            {
                destination[i] = 0;
                continue;
            }

            float clamped = Math.Clamp(value, -1f, 1f);
            destination[i] = (short)MathF.Round(clamped * 32_767f, MidpointRounding.AwayFromZero);
        }
    }
}
