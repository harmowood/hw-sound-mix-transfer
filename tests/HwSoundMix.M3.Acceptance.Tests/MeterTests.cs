namespace HwSoundMix.M3.Acceptance.Tests;

[TestClass]
public sealed class MeterTests
{
    [TestMethod]
    [DataRow(.00099f, "無音")]
    [DataRow(.001f, "−60 dB")]
    [DataRow(.9549926f, "0 dB")]
    [DataRow(1f, "0 dB")]
    [DataRow(2f, "0 dB")]
    [DataRow(float.NaN, "無音")]
    [DataRow(float.PositiveInfinity, "無音")]
    [DataRow(float.NegativeInfinity, "無音")]
    public void FirstReading(float level, string text)
    {
        using var b = new Bench();
        b.Table();
        Assert.IsTrue(b.S.AutoReduce);
        b.Start();
        for (int i = 0; i < 4; i++) b.Tick(level);
        b.Ui.Poll();
        Assert.AreEqual(text, b.S.Sources[0].Meter.DisplayDb);
        Assert.AreEqual("無音", b.S.Destinations[0].Meter.DisplayDb);
        b.Ui.StopAll();
        b.Idle();
        Assert.IsTrue(b.S.Sources.All(s => s.Meter.DisplayDb == ""));
        Assert.IsTrue(b.S.Destinations.All(s => s.Meter.DisplayDb == ""));
    }

    [TestMethod]
    public void SlidingPeak()
    {
        var meter = new MeterTracker();
        void Check(long ms, float peak, float bar, string text)
        {
            meter.UpdateSource(peak, ms, 1000);
            Assert.AreEqual(bar, meter.Snapshot.BarDb, .002f);
            Assert.AreEqual(text, meter.Snapshot.DisplayDb);
        }
        Check(0, .1f, -20, "−20 dB");
        Check(100, 1, 0, "−20 dB");
        Check(499, 0, -7.98f, "−20 dB");
        Check(500, 0, -8, "0 dB");
        Check(1100, 0, -20, "0 dB");
        Check(1600, 0, -30, "無音");
        Check(2100, .1f, -20, "−20 dB");
        Check(3200, .001f, -42, "−60 dB");
        meter.Reset();
        Check(3201, 0, -60, "無音");
    }

    [TestMethod]
    public void ClippingWindow()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Ui.SetAutoReduce(false);
        b.Start();
        for (int i = 0; i < 5; i++) b.Tick(2);
        b.Ui.Poll();
        var m = b.S.Destinations[0].Meter;
        Assert.IsFalse(m.IsAutoReducing);
        Assert.IsTrue(m.IsClipping);
        Assert.AreEqual("0 dB", m.DisplayDb);
        b.Now = 900;
        b.Tick(2);
        b.Ui.Poll();
        b.Now = 2899;
        b.Ui.Poll();
        Assert.IsTrue(b.S.Destinations[0].Meter.IsClipping);
        b.Now = 2900;
        b.Ui.Poll();
        Assert.IsFalse(b.S.Destinations[0].Meter.IsClipping);
        Assert.AreEqual("無音", b.S.Destinations[0].Meter.DisplayDb);
        b.Ui.StopSend();
        b.Idle();
        b.Ui.Poll();
        Assert.AreEqual("", b.S.Destinations[0].Meter.DisplayDb);
        b.Ui.StartSend();
        b.Idle();
        b.Ui.Poll();
        Assert.AreEqual("無音", b.S.Destinations[0].Meter.DisplayDb);
    }

    [TestMethod]
    public void PeakReadAndReregister()
    {
        var clock = new BlockTimer();
        using var engine = new MixEngine(() => clock);
        var input = new Port("signal", true, null);
        input.Start();
        var source = engine.AddSource(input.Queue);
        var output = engine.AddOutput(new AudioQueue());
        engine.SetRoute(source, output, new(true, .5f, false));
        engine.Start();
        clock.Ready();
        for (int i = 0; i < 5; i++)
        {
            input.Feed(-.5f);
            clock.Tick();
        }
        Assert.AreEqual(.5f, engine.TakeSourcePeak(source));
        Assert.AreEqual(.25f, engine.TakeOutputPeak(output));
        Assert.AreEqual(0f, engine.TakeSourcePeak(source));
        Assert.AreEqual(0f, engine.TakeOutputPeak(output));
        input.Feed(-.5f);
        clock.Tick();
        engine.RemoveSource(source);
        engine.RemoveOutput(output);
        var newSource = engine.AddSource(new AudioQueue());
        var newOutput = engine.AddOutput(new AudioQueue());
        Assert.AreEqual(0f, engine.TakeSourcePeak(newSource));
        Assert.AreEqual(0f, engine.TakeOutputPeak(newOutput));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeSourcePeak(source));
        Assert.ThrowsExactly<ArgumentException>(() => engine.TakeOutputPeak(output));
    }

    [TestMethod]
    public async Task RemoveDuringPoll()
    {
        using var b = new Bench();
        b.Table();
        b.Ui.ToggleCellMute(b.A, b.V);
        b.Start();
        b.Expect("v1", .25f);
        var gate = b["m1"].Reading;
        gate.Arm();
        var poll = Task.Run(b.Ui.Poll);
        gate.Wait();
        b.Ui.RemoveSource(b.A);
        b.Ui.RemoveDestination(b.V);
        b.Idle();
        gate.Release();
        await poll.WaitAsync(Watchdog);
        Assert.HasCount(1, b.S.Sources);
        Assert.HasCount(1, b.S.Destinations);
        Assert.AreEqual("−18 dB", b.S.Sources[0].Meter.DisplayDb);
        Assert.AreEqual("無音", b.S.Destinations[0].Meter.DisplayDb);
    }
}
