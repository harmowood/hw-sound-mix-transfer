using static System.Buffers.Binary.BinaryPrimitives;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.MicLink.Tests;

// 送信側の定数やシリアライザーを使わず、仕様のバイト列を直接検査する。
internal sealed class FakeMic : IMicDevice, ISendClock
{
    public const uint Connect = 0x8A5DA004, Status = 0x8A5D6008, Write = 0x8A5DA00C;
    public long NowMs { get; private set; }
    public int StepMs = 10;
    public long? FirstWriteMs { get; private set; }
    public bool Closed { get; private set; }
    public bool Capturing = true;
    public uint Generation = 0xFEDCBA98;
    public int Limit = 4800;
    public int Rate = 480;
    public int Queued;
    public ulong Consumed, Silence, Overrun;
    public int Writes, Polls;
    public readonly List<short> Received = [];
    public Action<uint>? Before;
    public delegate int Response(uint command, Span<byte> data);
    public Response? ChangeResponse;

    public MicSender Sender => new(MicPort.Mic1, () => this, this);

    public void Wait(int milliseconds, CancellationToken token)
    {
        Assert.AreEqual(10, milliseconds);
        NowMs += StepMs;
        Assert.IsLessThan(1_000_000L, NowMs);
        if (Capturing && Received.Count > 0)
        {
            int taken = Math.Min(Rate, Queued);
            Queued -= taken;
            Consumed += (ulong)taken;
            Silence += (ulong)(Rate - taken);
        }
    }

    public int Control(uint command, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Assert.IsFalse(Closed);
        Assert.AreEqual(56, output.Length);
        Before?.Invoke(command);
        int accepted = 0;
        switch (command)
        {
            case Connect:
                Assert.IsTrue(input.SequenceEqual(Convert.FromHexString(
                    "18000000 01000000 80BB0000 01000000 10000000 00000000".Replace(" ", ""))));
                break;
            case Status:
                Polls++;
                Assert.IsTrue(input.IsEmpty);
                break;
            case Write:
                Writes++;
                FirstWriteMs ??= NowMs;
                Assert.AreEqual(12u, ReadUInt32LittleEndian(input));
                int count = checked((int)ReadUInt32LittleEndian(input[4..]));
                Assert.IsTrue(count >= 1 && count <= 4800 - Queued);
                Assert.AreEqual(12 + 2 * count, input.Length);
                if (Capturing && ReadUInt32LittleEndian(input[8..]) == Generation)
                {
                    accepted = Math.Min(count, Limit);
                    for (int i = 0; i < accepted; i++)
                        Received.Add(ReadInt16LittleEndian(input[(12 + i * 2)..]));
                    Queued += accepted;
                }
                break;
            default:
                Assert.Fail("Unknown IOCTL");
                break;
        }

        WriteUInt32LittleEndian(output, 56);
        WriteUInt32LittleEndian(output[4..], 1);
        WriteUInt32LittleEndian(output[8..], Capturing ? 1u : 0u);
        WriteUInt32LittleEndian(output[12..], Generation);
        WriteUInt32LittleEndian(output[16..], (uint)Queued);
        WriteUInt32LittleEndian(output[20..], 9600);
        WriteUInt32LittleEndian(output[24..], (uint)accepted);
        WriteUInt32LittleEndian(output[28..], 0);
        WriteUInt64LittleEndian(output[32..], Consumed);
        WriteUInt64LittleEndian(output[40..], Silence);
        WriteUInt64LittleEndian(output[48..], Overrun);
        return ChangeResponse is null ? 56 : ChangeResponse(command, output);
    }

    public void Dispose() => Closed = true;
}
