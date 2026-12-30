using System.ComponentModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class MicLinkClientTests
{
    [TestMethod]
    public void ConnectStatusWriteDisposeFollowProtocolWithoutMicSender()
    {
        var mic = new FakeMic { Generation = 0x12345678 };
        using (var client = new MicLinkClient(MicPort.Mic1, mic))
        {
            MicStatus connectStatus = client.Connect();
            Assert.AreEqual(new MicStatus(true, 0x12345678, 0, 0, 0, 0, 0), connectStatus);

            MicStatus statusReply = client.Status();
            Assert.AreEqual(connectStatus, statusReply);

            short[] samples = [-32768, -1, 0, 1, 32767];
            MicStatus writeReply = client.Write(0x12345678, samples);
            Assert.AreEqual(5, writeReply.Accepted);
            Assert.AreEqual(5, writeReply.Queued);
            CollectionAssert.AreEqual(samples, mic.Received);

            mic.Queued = 2;
            mic.Consumed = 3;
            MicStatus afterConsume = client.Status();
            Assert.AreEqual(3UL, afterConsume.Consumed);
            Assert.AreEqual(2, afterConsume.Queued);
            Assert.AreEqual(MicLinkError.None, client.LastError);
        }

        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(0u)]
    [DataRow(2u)]
    public void ResponseVersionMismatchIsDistinguishedFromInvalidResponse(uint badVersion)
    {
        foreach (uint target in new[] { FakeMic.Connect, FakeMic.Status, FakeMic.Write })
        {
            var mic = new FakeMic();
            mic.ChangeResponse = (cmd, data) =>
            {
                if (cmd == target)
                    WriteUInt32LittleEndian(data[4..], badVersion);
                return 56;
            };

            using var client = new MicLinkClient(MicPort.Mic1, mic);
            MicLinkException ex;
            if (target == FakeMic.Connect)
            {
                ex = Assert.ThrowsExactly<MicLinkException>(() => client.Connect());
                Assert.AreEqual(MicLinkOperation.Connect, ex.Operation);
                Assert.IsTrue(mic.Closed);
            }
            else if (target == FakeMic.Status)
            {
                _ = client.Connect();
                ex = Assert.ThrowsExactly<MicLinkException>(() => client.Status());
                Assert.AreEqual(MicLinkOperation.Status, ex.Operation);
            }
            else
            {
                _ = client.Connect();
                ex = Assert.ThrowsExactly<MicLinkException>(() => client.Write(mic.Generation, [1, 2, 3]));
                Assert.AreEqual(MicLinkOperation.Write, ex.Operation);
            }

            Assert.AreEqual(MicLinkErrorKind.VersionMismatch, ex.Kind);
            Assert.AreEqual("仮想マイクのバージョンが対応していません", ex.UserMessage);
            Assert.IsFalse(ex.Error.IsLost);
            StringAssert.Contains(ex.Detail, ex.Operation.ToString());
            StringAssert.Contains(ex.Detail, "error=0");

            // After a protocol/version failure, subsequent Write must never touch the device.
            int writesBefore = mic.Writes;
            MicLinkException followUp = Assert.ThrowsExactly<MicLinkException>(() => client.Write(mic.Generation, [1]));
            Assert.AreEqual(MicLinkErrorKind.VersionMismatch, followUp.Kind);
            Assert.AreEqual(writesBefore, mic.Writes);
        }
    }

    [TestMethod]
    [DataRow(-1, 55)]
    [DataRow(-1, 57)]
    [DataRow(0, 55)]
    [DataRow(0, 57)]
    [DataRow(8, 2)]
    [DataRow(12, 0)]
    [DataRow(16, 9601)]
    [DataRow(20, 9599)]
    [DataRow(20, 9601)]
    [DataRow(24, 4801)]
    [DataRow(28, 1)]
    public void CorruptedResponseFieldsFailAsInvalidResponseAndStopFurtherWrites(int offset, int value)
    {
        foreach (uint target in new[] { FakeMic.Connect, FakeMic.Status, FakeMic.Write })
        {
            var mic = new FakeMic();
            mic.ChangeResponse = (cmd, data) =>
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

            using var client = new MicLinkClient(MicPort.Mic1, mic);
            MicLinkException ex = target switch
            {
                FakeMic.Connect => Assert.ThrowsExactly<MicLinkException>(() => client.Connect()),
                FakeMic.Status => ConnectAnd(() => client.Status(), client),
                _ => ConnectAnd(() => client.Write(mic.Generation, [10, 20]), client)
            };

            Assert.AreEqual(MicLinkErrorKind.InvalidResponse, ex.Kind);
            Assert.AreEqual("仮想マイクの応答が正しくありません", ex.UserMessage);
            Assert.IsFalse(ex.Error.IsLost);

            int writesBefore = mic.Writes;
            Assert.ThrowsExactly<MicLinkException>(() => client.Write(mic.Generation, [1]));
            Assert.AreEqual(writesBefore, mic.Writes);
        }

        static MicLinkException ConnectAnd(Action act, MicLinkClient c)
        {
            _ = c.Connect();
            return Assert.ThrowsExactly<MicLinkException>(act);
        }
    }

    [TestMethod]
    [DataRow(16)]
    [DataRow(32)]
    [DataRow(40)]
    [DataRow(48)]
    public void ConnectRejectsNonZeroQueuedAndNonZeroCounters(int offset)
    {
        var mic = new FakeMic();
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Connect)
            {
                if (offset == 16)
                    WriteUInt32LittleEndian(data[offset..], 1);
                else
                    WriteUInt64LittleEndian(data[offset..], 1);
            }
            return 56;
        };

        using var client = new MicLinkClient(MicPort.Mic1, mic);
        MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => client.Connect());
        Assert.AreEqual(MicLinkErrorKind.InvalidResponse, ex.Kind);
        Assert.AreEqual(MicLinkOperation.Connect, ex.Operation);
        Assert.IsTrue(mic.Closed);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public void WriteRejectsNonZeroAcceptanceWhenNotCapturingOrGenerationDiffers(bool capturing, bool differentGen)
    {
        var mic = new FakeMic { Generation = 7 };
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write)
            {
                WriteUInt32LittleEndian(data[8..], capturing ? 1u : 0u);
                WriteUInt32LittleEndian(data[12..], differentGen ? 8u : 7u);
                WriteUInt32LittleEndian(data[24..], 1u);
            }
            return 56;
        };

        using var client = new MicLinkClient(MicPort.Mic1, mic);
        _ = client.Connect();
        MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => client.Write(7, [1, 2]));
        Assert.AreEqual(MicLinkErrorKind.InvalidResponse, ex.Kind);
        Assert.AreEqual(MicLinkOperation.Write, ex.Operation);
    }

    [TestMethod]
    public void WriteRejectsZeroAcceptanceWhenSameCaptureHasSpaceAndAllowsFullQueue()
    {
        var mic = new FakeMic { Limit = 0 };
        mic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write)
                WriteUInt32LittleEndian(data[16..], 9599);
            return 56;
        };

        using (var client = new MicLinkClient(MicPort.Mic1, mic))
        {
            _ = client.Connect();
            MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => client.Write(mic.Generation, [1]));
            Assert.AreEqual(MicLinkErrorKind.InvalidResponse, ex.Kind);
        }

        var fullMic = new FakeMic { Limit = 0 };
        fullMic.ChangeResponse = (cmd, data) =>
        {
            if (cmd == FakeMic.Write)
                WriteUInt32LittleEndian(data[16..], 9600);
            return 56;
        };

        using var fullClient = new MicLinkClient(MicPort.Mic1, fullMic);
        _ = fullClient.Connect();
        MicStatus status = fullClient.Write(fullMic.Generation, [1]);
        Assert.AreEqual(0, status.Accepted);
        Assert.AreEqual(9600, status.Queued);
    }

    [TestMethod]
    [DataRow("consumed_back")]
    [DataRow("silence_back")]
    [DataRow("overrun_back")]
    [DataRow("consumed_exceeds_accepted")]
    [DataRow("accepted_overflow_64bit")]
    public void CumulativeCounterValidationAnd64BitOverflowAreEnforced(string mode)
    {
        var mic = new FakeMic();
        using var client = new MicLinkClient(MicPort.Mic1, mic);
        _ = client.Connect();

        if (mode == "accepted_overflow_64bit")
        {
            client.SetTrackerStateForTest(ulong.MaxValue - 5, 0, 0, 0);
            MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => client.Write(mic.Generation, new short[10]));
            Assert.AreEqual(MicLinkErrorKind.InvalidResponse, ex.Kind);
            Assert.AreEqual(MicLinkOperation.Write, ex.Operation);
            return;
        }

        _ = client.Write(mic.Generation, [1, 2, 3, 4]);
        mic.Consumed = 2;
        mic.Silence = 10;
        mic.Overrun = 20;
        _ = client.Status();

        switch (mode)
        {
            case "consumed_back": mic.Consumed = 1; break;
            case "silence_back": mic.Silence = 9; break;
            case "overrun_back": mic.Overrun = 19; break;
            case "consumed_exceeds_accepted": mic.Consumed = 5; break;
        }

        MicLinkException err = Assert.ThrowsExactly<MicLinkException>(() => client.Status());
        Assert.AreEqual(MicLinkErrorKind.InvalidResponse, err.Kind);
        Assert.AreEqual(MicLinkOperation.Status, err.Operation);
    }

    [TestMethod]
    [DataRow(1306, MicLinkErrorKind.VersionMismatch, false, "仮想マイクのバージョンが対応していません")]
    [DataRow(50, MicLinkErrorKind.UnsupportedFormat, false, "仮想マイクの形式が対応していません")]
    [DataRow(32, MicLinkErrorKind.InUse, false, "仮想マイクは他のアプリが使用中です")]
    [DataRow(5, MicLinkErrorKind.AccessDenied, false, "仮想マイクへのアクセスが拒否されました")]
    [DataRow(2, MicLinkErrorKind.NoDevice, true, "仮想マイクが見つかりません")]
    [DataRow(1617, MicLinkErrorKind.DeviceRemoved, true, "仮想マイクが取り外されました")]
    [DataRow(87, MicLinkErrorKind.IoError, false, "仮想マイクとの通信に失敗しました")]
    public void Win32ErrorsDistinguishReasonLostFlagMessageAndDetail(
        int win32Code, MicLinkErrorKind expectedKind, bool expectedLost, string expectedMessage)
    {
        using (var openFail = new MicLinkClient(MicPort.Mic1, () => throw new Win32Exception(win32Code)))
        {
            MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => openFail.Connect());
            Assert.AreEqual(expectedKind, ex.Kind);
            Assert.AreEqual(MicLinkOperation.Open, ex.Operation);
            Assert.AreEqual(win32Code, ex.NativeErrorCode);
            Assert.AreEqual(expectedLost, ex.Error.IsLost);
            Assert.AreEqual(expectedMessage, ex.UserMessage);
            StringAssert.Contains(ex.Detail, "Open");
            StringAssert.Contains(ex.Detail, win32Code.ToString());
        }

        var mic = new FakeMic
        {
            Before = cmd =>
            {
                if (cmd == FakeMic.Connect)
                    throw new Win32Exception(win32Code);
            }
        };
        using (var connectFail = new MicLinkClient(MicPort.Mic1, mic))
        {
            MicLinkException ex = Assert.ThrowsExactly<MicLinkException>(() => connectFail.Connect());
            Assert.AreEqual(expectedKind, ex.Kind);
            Assert.AreEqual(MicLinkOperation.Connect, ex.Operation);
            Assert.AreEqual(win32Code, ex.NativeErrorCode);
            Assert.IsTrue(mic.Closed);
        }
    }

    [TestMethod]
    public void TryConnectCancelledBetweenOpenAndConnectClosesHandleWithoutIoctl()
    {
        var mic = new FakeMic();
        int checks = 0;
        using var client = new MicLinkClient(MicPort.Mic1, () => mic);
        bool connected = client.TryConnect(() => ++checks == 1, out _);

        Assert.IsFalse(connected);
        Assert.IsTrue(mic.Closed);
        Assert.AreEqual(0, mic.Polls);
        Assert.AreEqual(0, mic.Writes);
    }

    [TestMethod]
    public void MicLinkExceptionDefersStringFormattingUntilAccessed()
    {
        var err = new MicLinkError(MicLinkErrorKind.VersionMismatch, MicLinkOperation.Connect, 1306);
        var ex = new MicLinkException(err);

        Assert.AreEqual(err, ex.Error);
        Assert.AreEqual(MicLinkErrorKind.VersionMismatch, ex.Kind);
        Assert.AreEqual(MicLinkOperation.Connect, ex.Operation);
        Assert.AreEqual(1306, ex.NativeErrorCode);
        Assert.AreEqual(err.HResult, ex.HResult);

        // Lazy formatting outside audio processing produces consistent Detail / Message / UserMessage.
        Assert.AreEqual("Connect failed (VersionMismatch, error=1306)", ex.Detail);
        Assert.AreEqual(ex.Detail, ex.Message);
        Assert.AreEqual("仮想マイクのバージョンが対応していません", ex.UserMessage);
    }
}
