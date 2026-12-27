using HwSoundMix.MicSend.Cli;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class CliTests
{
    [TestMethod]
    public void CancelHandlerCanFinishAfterShutdown()
    {
        var stop = new CancellationTokenSource();
        Program.RequestStop(stop);
        Assert.IsTrue(stop.IsCancellationRequested);
        stop.Dispose();
        Program.RequestStop(stop);
    }

    [TestMethod]
    [DataRow("--delay --json", false)]
    [DataRow("--repeat --json", false)]
    [DataRow("--wait --json", false)]
    [DataRow("--delay bad --json", true)]
    [DataRow("--json --wait --json", true)]
    public void OnlyOptionPositionsSelectJson(string args, bool json)
    {
        using var output = new StringWriter();
        Assert.AreEqual(2, Program.Run(args.Split(' '), new FakeMic().Sender, output));
        Assert.StartsWith(json ? "{" : "USAGE:", output.ToString());
    }

    [TestMethod]
    public void JsonSuccessIsOneObjectWithDefaults()
    {
        var mic = new FakeMic();
        using var output = new StringWriter();
        Assert.AreEqual(0, Program.Run(["--json"], mic.Sender, output));
        Assert.AreEqual(3000L, mic.FirstWriteMs);
        Assert.AreEqual("""{"schema":1,"result":"ok","error":null,"sentFrames":144000,"silenceFrames":0,"overrunFrames":0}""" +
            output.NewLine, output.ToString());
    }

    [TestMethod]
    [DataRow("--wait 0")]
    [DataRow("--wait 601")]
    [DataRow("--delay -1")]
    [DataRow("--delay 61")]
    [DataRow("--delay 0.5")]
    [DataRow("--repeat 0")]
    [DataRow("--repeat 101")]
    [DataRow("--repeat 9999999999")]
    [DataRow("--repeat 1 --repeat 1")]
    [DataRow("--unknown 1")]
    [DataRow("--json")]
    [DataRow("--wait")]
    public void UsageErrorsNeverOpenDevice(string options)
    {
        var sender = new MicSender(() => throw new AssertFailedException(), new FakeMic());
        using var output = new StringWriter();
        Assert.AreEqual(2, Program.Run(["--json", .. options.Split(' ')], sender, output));
        Assert.AreEqual("""{"schema":1,"result":"error","error":"USAGE","sentFrames":0,"silenceFrames":0,"overrunFrames":0}""" +
            output.NewLine, output.ToString());
    }

    [TestMethod]
    [DataRow("1", "0", "1")]
    [DataRow("600", "60", "100")]
    public void AcceptsOptionLimitsInAnyOrder(string wait, string delay, string repeat)
    {
        var mic = new FakeMic { Capturing = false };
        using var output = new StringWriter();
        Assert.AreEqual(1, Program.Run(["--repeat", repeat, "--wait", wait, "--delay", delay], mic.Sender, output));
        Assert.AreEqual(long.Parse(wait) * 1000, mic.NowMs);
        Assert.StartsWith("WAIT_TIMEOUT ", output.ToString());
    }
}
