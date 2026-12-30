using CliProgram = HwSoundMix.MicSend.Cli.Program;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace HwSoundMix.MicLink.Tests;

[TestClass]
public sealed class CliTests
{
    [TestMethod]
    public void CancelHandlerCanFinishAfterShutdown()
    {
        var stop = new CancellationTokenSource();
        CliProgram.RequestStop(stop);
        Assert.IsTrue(stop.IsCancellationRequested);
        stop.Dispose();
        CliProgram.RequestStop(stop);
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
        Assert.AreEqual(2, CliProgram.Run(args.Split(' '), _ => throw new AssertFailedException(), output));
        Assert.StartsWith(json ? "{" : "USAGE:", output.ToString());
    }

    [TestMethod]
    [DataRow("--json", MicPort.Mic1)]
    [DataRow("--mic 1 --json", MicPort.Mic1)]
    [DataRow("--json --mic 2", MicPort.Mic2)]
    public void JsonSuccessUsesSelectedPortAndDefaultTiming(string options, MicPort expected)
    {
        var mic = new FakeMic();
        using var output = new StringWriter();
        Assert.AreEqual(0, CliProgram.Run(options.Split(' '), port =>
        {
            Assert.AreEqual(expected, port);
            return new MicSender(port, () => mic, mic);
        }, output));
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
    [DataRow("--mic")]
    [DataRow("--mic 0")]
    [DataRow("--mic 3")]
    [DataRow("--mic -1")]
    [DataRow("--mic 01")]
    [DataRow("--mic other")]
    [DataRow("--mic 1 --mic 2")]
    [DataRow("--mic 2 --repeat 101")]
    public void UsageErrorsNeverCreateSender(string options)
    {
        using var output = new StringWriter();
        Assert.AreEqual(2, CliProgram.Run(["--json", .. options.Split(' ')], _ => throw new AssertFailedException(), output));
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
        Assert.AreEqual(1, CliProgram.Run(["--repeat", repeat, "--wait", wait, "--delay", delay], _ => mic.Sender, output));
        Assert.AreEqual(long.Parse(wait) * 1000, mic.NowMs);
        Assert.StartsWith("WAIT_TIMEOUT ", output.ToString());
    }
}
