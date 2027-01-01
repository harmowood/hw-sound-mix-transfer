using System.Text.Json;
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
        AssertEmptyStatistics(output, null, 144000);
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
        AssertEmptyStatistics(output, "USAGE", 0);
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

    internal static void AssertEmptyStatistics(StringWriter output, string? error, int sent)
    {
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement;
        Assert.AreEqual(1, root.GetProperty("schema").GetInt32());
        Assert.AreEqual(error is null ? "ok" : "error", root.GetProperty("result").GetString());
        Assert.AreEqual(error, root.GetProperty("error").GetString());
        Assert.AreEqual(sent, root.GetProperty("sentFrames").GetInt32());
        Assert.AreEqual(0UL, root.GetProperty("silenceFrames").GetUInt64());
        Assert.AreEqual(0UL, root.GetProperty("overrunFrames").GetUInt64());
        var stats = root.GetProperty("overrun");
        foreach (string key in new[] { "events", "maxEventFrames", "maxBurstFrames" })
            Assert.AreEqual(0UL, stats.GetProperty(key).GetUInt64());
        Assert.IsFalse(stats.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(0, stats.GetProperty("items").GetArrayLength());
        Assert.AreEqual(JsonValueKind.Null, stats.GetProperty("firstMs").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, stats.GetProperty("lastMs").ValueKind);
        var start = stats.GetProperty("startedUtc");
        if (sent == 0) Assert.AreEqual(JsonValueKind.Null, start.ValueKind);
        else Assert.AreEqual(DateTimeKind.Utc, start.GetDateTime().Kind);
    }

    [TestMethod]
    [DataRow(64)]
    [DataRow(65)]
    public void JsonLimitsOnlyTheDetails(int events)
    {
        var mic = new FakeMic();
        mic.Before = cmd =>
        {
            if (cmd == FakeMic.Status && mic.Polls < events)
                mic.Overrun += mic.Polls == 64 ? 960UL : 480UL;
        };
        using var output = new StringWriter();
        Assert.AreEqual(1, CliProgram.Run(["--delay", "0", "--json"], _ => mic.Sender, output));
        using var doc = JsonDocument.Parse(output.ToString());
        var root = doc.RootElement;
        Assert.AreEqual("OVERRUN", root.GetProperty("error").GetString());
        Assert.AreEqual(144000, root.GetProperty("sentFrames").GetInt32());
        Assert.AreEqual(events == 65 ? 31680 : 30720, root.GetProperty("overrunFrames").GetInt32());
        var stats = root.GetProperty("overrun");
        Assert.AreEqual(events, stats.GetProperty("events").GetInt32());
        Assert.AreEqual(events == 65, stats.GetProperty("truncated").GetBoolean());
        Assert.AreEqual(events == 65 ? 960 : 480, stats.GetProperty("maxEventFrames").GetInt32());
        Assert.AreEqual(events == 65 ? 5280 : 4800, stats.GetProperty("maxBurstFrames").GetInt32());
        Assert.AreEqual(10, stats.GetProperty("firstMs").GetInt32());
        Assert.AreEqual(events * 10, stats.GetProperty("lastMs").GetInt32());
        var items = stats.GetProperty("items");
        Assert.AreEqual(64, items.GetArrayLength());
        Assert.AreEqual(640, items[63].GetProperty("atMs").GetInt32());
        Assert.AreEqual(480, items[63].GetProperty("frames").GetInt32());
        Assert.AreEqual(10, items[63].GetProperty("pollGapMs").GetInt32());
        Assert.AreEqual(480, items[63].GetProperty("progressFrames").GetInt32());
        Assert.AreEqual("status", items[63].GetProperty("operation").GetString());
    }
}
