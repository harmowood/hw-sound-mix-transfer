using static System.Buffers.Binary.BinaryPrimitives;
using HwSoundMix.TestTone;

namespace HwSoundMix.MicLink;

internal readonly record struct MicStatus(bool Capturing, uint Generation, int Queued, int Accepted,
    ulong Consumed, ulong Silence, ulong Overrun);

internal sealed class MicProtocol(IMicDevice device)
{
    public const int MaxFrames = 4_800;
    private const int Capacity = 9_600;
    private const int HeaderSize = 12;
    private const int StatusSize = 56;
    private readonly byte[] request = new byte[HeaderSize + MaxFrames * sizeof(short)];

    public MicStatus Connect()
    {
        Span<byte> data = request.AsSpan(0, 24);
        WriteUInt32LittleEndian(data, 24);
        WriteUInt32LittleEndian(data[4..], 1);
        WriteUInt32LittleEndian(data[8..], TestToneGenerator.SampleRate);
        WriteUInt32LittleEndian(data[12..], 1);
        WriteUInt32LittleEndian(data[16..], 16);
        WriteUInt32LittleEndian(data[20..], 0);
        MicStatus status = Exchange(0x8A5DA004, data);
        if (status.Consumed != 0 || status.Silence != 0 || status.Overrun != 0)
            throw new InvalidDataException("PROTOCOL");
        return status;
    }

    public MicStatus Status() => Exchange(0x8A5D6008, []);

    public MicStatus Write(uint generation, ReadOnlySpan<short> samples)
    {
        if (samples.Length is < 1 or > MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(samples));

        Span<byte> data = request.AsSpan(0, HeaderSize + samples.Length * sizeof(short));
        WriteUInt32LittleEndian(data, HeaderSize);
        WriteUInt32LittleEndian(data[4..], (uint)samples.Length);
        WriteUInt32LittleEndian(data[8..], generation);
        for (int i = 0; i < samples.Length; i++)
            WriteInt16LittleEndian(data[(HeaderSize + i * sizeof(short))..], samples[i]);
        MicStatus status = Exchange(0x8A5DA00C, data, samples.Length);
        if (status.Capturing && status.Generation == generation && status.Queued < Capacity && status.Accepted == 0)
            throw new InvalidDataException("PROTOCOL");
        return status;
    }

    private MicStatus Exchange(uint command, ReadOnlySpan<byte> input, int offered = 0)
    {
        Span<byte> data = stackalloc byte[StatusSize];
        if (device.Control(command, input, data) != StatusSize)
            throw new InvalidDataException("PROTOCOL");

        uint capturing = ReadUInt32LittleEndian(data[8..]);
        uint generation = ReadUInt32LittleEndian(data[12..]);
        uint queued = ReadUInt32LittleEndian(data[16..]);
        uint accepted = ReadUInt32LittleEndian(data[24..]);
        if (ReadUInt32LittleEndian(data) != StatusSize || ReadUInt32LittleEndian(data[4..]) != 1 ||
            capturing > 1 || (capturing == 1 && generation == 0) ||
            queued > Capacity || ReadUInt32LittleEndian(data[20..]) != Capacity ||
            accepted > offered || ReadUInt32LittleEndian(data[28..]) != 0)
            throw new InvalidDataException("PROTOCOL");

        return new(capturing == 1, generation, (int)queued, (int)accepted,
            ReadUInt64LittleEndian(data[32..]), ReadUInt64LittleEndian(data[40..]),
            ReadUInt64LittleEndian(data[48..]));
    }
}
