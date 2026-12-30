using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class MicPortTests
{
    [TestMethod]
    [DataRow(MicPort.Mic1, @"\\.\HwSoundMixMic1")]
    [DataRow(MicPort.Mic2, @"\\.\HwSoundMixMic2")]
    public void DevicePathIsFixed(MicPort port, string expected) =>
        Assert.AreEqual(expected, MicDevice.DevicePath(port));

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(3)]
    public void InvalidPortFailsBeforeOpen(int value)
    {
        var port = (MicPort)value;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MicDevice(port));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MicLinkClient(port));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MicSender(port));
    }

    [TestMethod]
    [DataRow("idle 1", @"\\.\HwSoundMixMic1", false, 1)]
    [DataRow("capture 60 1", @"\\.\HwSoundMixMic1", true, 60)]
    [DataRow("idle 10 2", @"\\.\HwSoundMixMic2", false, 10)]
    public void ProbeUsesSelectedPath(string args, string expected, bool capture, int seconds)
    {
        Assert.AreEqual(3, ProbeCommand.Run(args.Split(' '), (path, actualCapture, actualSeconds) =>
        {
            Assert.AreEqual(expected, path);
            Assert.AreEqual(capture, actualCapture);
            Assert.AreEqual(seconds, actualSeconds);
            return 3;
        }, TextWriter.Null));
    }

    [TestMethod]
    [DataRow("idle")]
    [DataRow("idle 1 0")]
    [DataRow("idle 1 3")]
    [DataRow("idle 1 01")]
    [DataRow("capture 1 bad")]
    [DataRow("capture 1 2 extra")]
    [DataRow("unknown 1 1")]
    [DataRow("idle 61 2")]
    public void ProbeRejectsInvalidArgumentsBeforeOpen(string args)
    {
        Assert.AreEqual(2, ProbeCommand.Run(args.Split(' '),
            (_, _, _) => throw new AssertFailedException(), TextWriter.Null));
    }
}
