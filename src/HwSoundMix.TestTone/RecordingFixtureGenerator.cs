using System.Buffers.Binary;

namespace HwSoundMix.TestTone;

public sealed record RecordingFixtureOptions(
    double FrequencyHz,
    int DurationSeconds = 900,
    double SyncFrequencyHz = 1000,
    int SyncMs = 100);

public static class RecordingFixtureGenerator
{
    public const int SampleRate = 48_000;
    private const double Amplitude = 0.1;
    private const long StartSyncOffset = 4_800; // 0.100 s
    private const long CentralStartOffset = 48_000; // 1.000 s
    private const int ChunkSamples = 8_192; // 16 KB buffer

    public static void Write(Stream stream, RecordingFixtureOptions options)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        Validate(options);

        long totalSamples = (long)options.DurationSeconds * SampleRate;
        int syncSamples = options.SyncMs * (SampleRate / 1000);
        long startSyncEnd = StartSyncOffset + syncSamples;
        long centralEnd = totalSamples - CentralStartOffset;
        long endSyncStart = totalSamples - StartSyncOffset - syncSamples;
        long endSyncEnd = totalSamples - StartSyncOffset;

        uint dataBytes = checked((uint)(totalSamples * 2));
        uint riffSize = checked(dataBytes + 36u);

        WriteHeader(stream, riffSize, dataBytes);

        byte[] buffer = new byte[ChunkSamples * 2];
        for (long offset = 0; offset < totalSamples; offset += ChunkSamples)
        {
            int count = (int)Math.Min(ChunkSamples, totalSamples - offset);
            var span = buffer.AsSpan(0, count * 2);
            for (int i = 0; i < count; i++)
            {
                long pos = offset + i;
                short sample = 0;
                if (pos >= StartSyncOffset && pos < startSyncEnd)
                {
                    sample = ToneSample(pos - StartSyncOffset, options.SyncFrequencyHz);
                }
                else if (pos >= CentralStartOffset && pos < centralEnd)
                {
                    sample = ToneSample(pos - CentralStartOffset, options.FrequencyHz);
                }
                else if (pos >= endSyncStart && pos < endSyncEnd)
                {
                    sample = ToneSample(pos - endSyncStart, options.SyncFrequencyHz);
                }
                BinaryPrimitives.WriteInt16LittleEndian(span[(i * 2)..], sample);
            }
            stream.Write(span);
        }
    }

    public static void Validate(RecordingFixtureOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(options.FrequencyHz) || !(options.FrequencyHz > 0 && options.FrequencyHz < SampleRate / 2.0))
            throw new ArgumentException("Invalid tone frequency.");
        if (options.DurationSeconds is < 5 or > 3600)
            throw new ArgumentException("Duration must be between 5 and 3600 seconds.");
        if (options.SyncMs is < 1 or > 800)
            throw new ArgumentException("Sync duration must be between 1 and 800 ms.");

        double edgeHz = 1000.0 / options.SyncMs;
        if (!double.IsFinite(options.SyncFrequencyHz) || !(options.SyncFrequencyHz > edgeHz && options.SyncFrequencyHz < SampleRate / 2.0 - edgeHz))
            throw new ArgumentException("Invalid sync frequency.");
        if (Math.Abs(options.FrequencyHz - options.SyncFrequencyHz) < 1e-9)
            throw new ArgumentException("Tone frequency must differ from sync frequency.");
    }

    private static short ToneSample(long localIndex, double frequencyHz)
    {
        double cycles = (localIndex * frequencyHz) / SampleRate;
        double phase = cycles - Math.Floor(cycles);
        return (short)Math.Round(32767.0 * Amplitude * Math.Sin(Math.Tau * phase));
    }

    private static void WriteHeader(Stream stream, uint riffSize, uint dataBytes)
    {
        Span<byte> header = stackalloc byte[44];
        "RIFF"u8.CopyTo(header[0..4]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], riffSize);
        "WAVE"u8.CopyTo(header[8..12]);
        "fmt "u8.CopyTo(header[12..16]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1); // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], 1); // Mono
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)(SampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], 2); // Block align
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], 16); // Bits per sample
        "data"u8.CopyTo(header[36..40]);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], dataBytes);
        stream.Write(header);
    }
}
