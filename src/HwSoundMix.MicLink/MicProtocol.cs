using static System.Buffers.Binary.BinaryPrimitives;
using HwSoundMix.TestTone;

namespace HwSoundMix.MicLink;

public readonly record struct MicStatus(bool Capturing, uint Generation, int Queued, int Accepted,
    ulong Consumed, ulong Silence, ulong Overrun);

internal sealed class MicProtocol(IMicDevice device)
{
    public const int MaxFrames = 4_800;
    public const int CapacityFrames = 9_600;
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
        MicStatus status = Exchange(0x8A5DA004, data, MicLinkOperation.Connect);
        if (status.Queued != 0 || status.Consumed != 0 || status.Silence != 0 || status.Overrun != 0)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, MicLinkOperation.Connect, 0));
        return status;
    }

    public MicStatus Status() => Exchange(0x8A5D6008, [], MicLinkOperation.Status);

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
        MicStatus status = Exchange(0x8A5DA00C, data, MicLinkOperation.Write, samples.Length);
        if ((!status.Capturing || status.Generation != generation) && status.Accepted != 0)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, MicLinkOperation.Write, 0));
        if (status.Capturing && status.Generation == generation && status.Queued < CapacityFrames && status.Accepted == 0)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, MicLinkOperation.Write, 0));
        return status;
    }

    private MicStatus Exchange(uint command, ReadOnlySpan<byte> input, MicLinkOperation operation, int offered = 0)
    {
        Span<byte> data = stackalloc byte[StatusSize];
        if (device.Control(command, input, data) != StatusSize)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));

        if (ReadUInt32LittleEndian(data) != StatusSize)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));

        if (ReadUInt32LittleEndian(data[4..]) != 1)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.VersionMismatch, operation, 0));

        uint capturing = ReadUInt32LittleEndian(data[8..]);
        uint generation = ReadUInt32LittleEndian(data[12..]);
        uint queued = ReadUInt32LittleEndian(data[16..]);
        uint capacity = ReadUInt32LittleEndian(data[20..]);
        uint accepted = ReadUInt32LittleEndian(data[24..]);
        uint reserved = ReadUInt32LittleEndian(data[28..]);
        if (capturing > 1 || (capturing == 1 && generation == 0) ||
            queued > CapacityFrames || capacity != CapacityFrames ||
            accepted > (uint)offered || reserved != 0)
            throw new MicLinkException(new MicLinkError(MicLinkErrorKind.InvalidResponse, operation, 0));

        return new(capturing == 1, generation, (int)queued, (int)accepted,
            ReadUInt64LittleEndian(data[32..]), ReadUInt64LittleEndian(data[40..]),
            ReadUInt64LittleEndian(data[48..]));
    }
}
