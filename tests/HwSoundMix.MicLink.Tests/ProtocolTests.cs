using System.ComponentModel;
using CliProgram = HwSoundMix.MicSend.Cli.Program;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class ProtocolTests
{
    private readonly FakeMic mic = new();

    [TestMethod]
    public void LayoutAndCommandsMatchVersionOne()
    {
        var link = new MicProtocol(mic);
        Assert.AreEqual(new MicStatus(true, 0xFEDCBA98, 0, 0, 0, 0, 0), link.Connect());
        mic.Consumed = 0x0102030405060708;
        mic.Silence = 0x1112131415161718;
        mic.Overrun = 0x2122232425262728;
        var expected = new MicStatus(true, 0xFEDCBA98, 0, 0, mic.Consumed, mic.Silence, mic.Overrun);
        Assert.AreEqual(expected, link.Status());
        Assert.AreEqual(expected with { Queued = 3, Accepted = 3 }, link.Write(0xFEDCBA98, [-32768, 1, 32767]));
        CollectionAssert.AreEqual(new short[] { -32768, 1, 32767 }, mic.Received);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => link.Write(1, []));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => link.Write(1, new short[4801]));
        Assert.AreEqual(1, mic.Writes);
    }

    [TestMethod]
    [DataRow(-1, 55)]
    [DataRow(-1, 57)]
    [DataRow(0, 55)]
    [DataRow(0, 57)]
    [DataRow(4, 0)]
    [DataRow(4, 2)]
    [DataRow(8, 2)]
    [DataRow(12, 0)]
    [DataRow(16, 9601)]
    [DataRow(20, 9599)]
    [DataRow(20, 9601)]
    [DataRow(24, 4801)]
    [DataRow(28, 1)]
    public void BadRepliesFailBeforeCaptureChecks(int offset, int value)
    {
        foreach (uint target in new[] { FakeMic.Connect, FakeMic.Status, FakeMic.Write })
        {
            var fake = new FakeMic();
            fake.ChangeResponse = (cmd, data) =>
            {
                if (cmd != target)
                    return 56;
                if (offset < 0)
                    return value;
                WriteUInt32LittleEndian(data[offset..], (uint)value);
                if (offset != 8 && offset != 12)
                    WriteUInt32LittleEndian(data[8..], 0);
                return 56;
            };
            Assert.AreEqual(new SendResult(target == FakeMic.Connect ? 3 : 1, "PROTOCOL"),
                fake.Sender.Send(delay: target == FakeMic.Status ? 1 : 0));
            Assert.IsTrue(fake.Closed);
        }
    }

    [TestMethod]
    [DataRow(32)]
    [DataRow(40)]
    [DataRow(48)]
    public void ConnectRequiresZeroCounters(int offset)
    {
        mic.ChangeResponse = (_, data) =>
        {
            WriteUInt64LittleEndian(data[offset..], 1UL << 32);
            return 56;
        };
        Assert.AreEqual(new SendResult(3, "PROTOCOL"), mic.Sender.Send());
        Assert.AreEqual(0, mic.Polls);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OnlyWriteCanAcceptEvenOneFrame(bool connect)
    {
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == (connect ? FakeMic.Connect : FakeMic.Status))
                WriteUInt32LittleEndian(data[24..], 1);
            return 56;
        };
        Assert.AreEqual(new SendResult(connect ? 3 : 1, "PROTOCOL"), mic.Sender.Send());
        Assert.AreEqual(0, mic.Writes);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(9599)]
    public void ZeroAcceptanceWithSpaceFailsOnFirstWrite(int queued)
    {
        mic.Limit = 0;
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write)
                WriteUInt32LittleEndian(data[16..], (uint)queued);
            return 56;
        };
        Assert.AreEqual(new SendResult(1, "PROTOCOL"), mic.Sender.Send(0));
        Assert.AreEqual(1, mic.Writes);
        Assert.AreEqual(0, mic.Polls);
    }

    [TestMethod]
    public void ZeroAcceptanceIsValidForFullQueue()
    {
        mic.Limit = 0;
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write)
                WriteUInt32LittleEndian(data[16..], 9600);
            return 56;
        };
        Assert.AreEqual(0, new MicProtocol(mic).Write(mic.Generation, [1]).Accepted);
    }

    [TestMethod]
    public void AcceptanceCannotExceedThisWriteEvenBelowMaximum()
    {
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write && mic.Writes == 2)
                WriteUInt32LittleEndian(data[24..], 481);
            return 56;
        };
        Assert.AreEqual(new SendResult(1, "PROTOCOL", 4800), mic.Sender.Send(0));
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(2, "NO_DEVICE")]
    [DataRow(1617, "NO_DEVICE")]
    [DataRow(5, "ACCESS_DENIED")]
    [DataRow(32, "IN_USE")]
    [DataRow(50, "VERSION")]
    [DataRow(1306, "VERSION")]
    [DataRow(87, "IO_ERROR")]
    public void OpenAndConnectFailures(int number, string error)
    {
        var expected = new SendResult(3, error);
        var sender = new MicSender(MicPort.Mic1, () => throw new Win32Exception(number), mic);
        Assert.AreEqual(expected, sender.Send());
        mic.Before = _ => throw new Win32Exception(number);
        Assert.AreEqual(expected, mic.Sender.Send());
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(1617, "DEVICE_LOST")]
    [DataRow(2, "IO_ERROR")]
    [DataRow(5, "IO_ERROR")]
    public void InvalidatedHandleIsClosedWithoutRetry(int number, string error)
    {
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Status)
                throw new Win32Exception(number, "private-path");
        };
        using var output = new StringWriter();
        Assert.AreEqual(1, CliProgram.Run(["--json", "--delay", "0"], _ => mic.Sender, output));
        Assert.AreEqual($$"""{"schema":1,"result":"error","error":"{{error}}","sentFrames":4800,"silenceFrames":0,"overrunFrames":0}""" +
            output.NewLine, output.ToString());
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(1, mic.Writes);
    }
}
